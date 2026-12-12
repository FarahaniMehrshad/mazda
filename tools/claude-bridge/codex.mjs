// Codex for the bridge: the same two jobs as Claude Code, through `codex exec`.
//
//   complete(body)       one answer. Same request and response as /v1/complete.
//   agent(res, body)     one "learn automatically" turn whose only real tools are
//                        Mazda's browser tools for the run. Streams the same
//                        NDJSON lines as the Claude agent route.
//
// Every call is isolated from your own Codex setup: no config.toml
// (--ignore-user-config) and no .rules files, an empty temporary folder, a
// read-only sandbox, no approvals (anything that would need one is refused),
// no saved session (--ephemeral), and Codex's own tools switched off: shell,
// web search, apps, plugins, browser and computer use, image tools, hooks.
// Your login (CODEX_HOME) is still used.
//
// The 5-hour usage comes from Codex's app server (`codex app-server`,
// account/rateLimits/read): one long-lived process, asked at most every 15 s.

import { spawn, execFileSync } from 'node:child_process';
import { mkdtempSync, writeFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

export const CODEX_EFFORTS = new Set(['minimal', 'low', 'medium', 'high', 'xhigh']);

/** Codex tools Mazda never wants. Only the ones this Codex version knows are passed: an unknown name is fatal. */
const UNWANTED_FEATURES = [
  'shell_tool', 'unified_exec', 'shell_snapshot', 'view_image', 'image_generation',
  'apps', 'plugins', 'remote_plugin', 'skill_mcp_dependency_install', 'tool_suggest',
  'browser_use', 'browser_use_external', 'in_app_browser', 'computer_use',
  'multi_agent', 'hooks', 'goals', 'sleep_tool', 'memories',
];

/** A TOML literal string (no escapes, so Windows paths are safe). */
const lit = (s) => `'${String(s).replace(/'/g, '')}'`;

export function createCodex({ bin, mazdaApiUrl, log = console.log }) {
  let version = null;
  let known = new Set();
  try {
    version = execFileSync(bin, ['--version'], { encoding: 'utf8', timeout: 20000 }).trim();
    const list = execFileSync(bin, ['features', 'list'], { encoding: 'utf8', timeout: 20000 });
    for (const line of list.split(/\r?\n/)) {
      const [name, ...rest] = line.trim().split(/\s+/);
      if (name && !rest.includes('removed')) known.add(name);
    }
  } catch {
    version = version ?? null;
  }
  const disabled = UNWANTED_FEATURES.filter((f) => known.has(f));

  /** The flags every call shares. */
  function baseArgs({ model, effort, sysFile }) {
    const args = [
      'exec', '--json', '--ephemeral', '--skip-git-repo-check', '--ignore-user-config', '--ignore-rules',
      '-s', 'read-only',
      '-c', 'approval_policy="never"',
      '-c', 'web_search="disabled"',
      '-c', `model_instructions_file=${lit(sysFile)}`,
      '-c', 'include_environment_context=false',
      '-c', 'include_permissions_instructions=false',
      '-c', 'include_apps_instructions=false',
      '-c', 'include_collaboration_mode_instructions=false',
    ];
    for (const f of disabled) args.push('--disable', f);
    if (model) args.push('-m', model);
    if (effort) args.push('-c', `model_reasoning_effort="${effort}"`);
    return args;
  }

  /** Mazda's usage shape from Codex's turn.completed usage (input includes the cached part, as in OpenAI's API). */
  function usageOf(u, model) {
    const n = (v) => (Number.isFinite(Number(v)) ? Number(v) : 0);
    const input = n(u?.input_tokens);
    const cacheRead = n(u?.cached_input_tokens);
    const cacheWrite = n(u?.cache_write_input_tokens);
    const usage = {
      inputTokens: Math.max(0, input - cacheRead - cacheWrite),
      cacheReadTokens: cacheRead,
      cacheWriteTokens: cacheWrite,
      outputTokens: n(u?.output_tokens),
      thinkingTokens: n(u?.reasoning_output_tokens),
      // Codex does not report a cost; Mazda prices it by model when it can.
      models: model ? [{ id: model, outputTokens: n(u?.output_tokens) }] : [],
    };
    return usage;
  }

  // ── The 5-hour window, from the app server ─────────────────────────
  let app = null;
  let rlCache = null;

  function appServer() {
    if (app && !app.dead) return app;
    const child = spawn(bin, ['app-server'], { cwd: tmpdir(), stdio: ['pipe', 'pipe', 'pipe'] });
    const s = { child, pending: new Map(), nextId: 1, dead: false };
    let buf = '';
    child.stdout.on('data', (c) => {
      buf += c;
      let i;
      while ((i = buf.indexOf('\n')) >= 0) {
        const line = buf.slice(0, i);
        buf = buf.slice(i + 1);
        let m;
        try { m = JSON.parse(line); } catch { continue; }
        const p = m.id != null ? s.pending.get(m.id) : null;
        if (!p) continue;
        s.pending.delete(m.id);
        if (m.error) p.reject(new Error(m.error.message || 'app server error')); else p.resolve(m.result);
      }
    });
    const die = () => {
      s.dead = true;
      for (const p of s.pending.values()) p.reject(new Error('the Codex app server exited'));
      s.pending.clear();
    };
    child.on('exit', die);
    child.on('error', die);
    child.stderr.on('data', () => {});
    child.stdin.on('error', () => {});
    s.request = (method, params) => new Promise((resolve, reject) => {
      if (s.dead) { reject(new Error('the Codex app server exited')); return; }
      const id = s.nextId++;
      s.pending.set(id, { resolve, reject });
      child.stdin.write(JSON.stringify(params === undefined ? { id, method } : { id, method, params }) + '\n');
    });
    s.ready = s.request('initialize', { clientInfo: { name: 'mazda-bridge', version: '1' } })
      .then(() => child.stdin.write(JSON.stringify({ method: 'initialized' }) + '\n'));
    s.ready.catch(() => {});
    app = s;
    return s;
  }

  /** { fiveHour: { utilization 0–1, resetsAt Unix seconds } }, or null when unknown. Never throws. */
  async function rateLimit(maxAgeMs = 15000) {
    if (rlCache && Date.now() - rlCache.at < maxAgeMs) return rlCache.value;
    const s = appServer();
    let timer;
    try {
      const read = (async () => { await s.ready; return s.request('account/rateLimits/read'); })();
      const r = await Promise.race([read, new Promise((_, rej) => { timer = setTimeout(() => rej(new Error('timeout')), 10000); })]);
      const snap = r?.rateLimits ?? r?.rateLimitsByLimitId?.codex;
      const w = [snap?.primary, snap?.secondary].find((x) => x && Number(x.windowDurationMins) === 300);
      const used = Number(w?.usedPercent);
      const value = w && Number.isFinite(used)
        ? { fiveHour: { utilization: used / 100, resetsAt: Number.isFinite(Number(w.resetsAt)) ? Number(w.resetsAt) : null } }
        : null;
      rlCache = { at: Date.now(), value };
      return value;
    } catch {
      // A stuck or broken app server is replaced on the next ask.
      try { s.child.kill(); } catch {}
      s.dead = true;
      return rlCache?.value ?? null;
    } finally {
      clearTimeout(timer);
    }
  }

  function close() { try { app?.child.kill(); } catch {} }

  // ── One answer ─────────────────────────────────────────────────────
  function complete({ model, system, content, timeoutSec, signal }) {
    return new Promise((done) => {
      const dir = mkdtempSync(join(tmpdir(), 'mazda-codex-'));
      const sysFile = join(dir, '.system-prompt.txt');
      writeFileSync(sysFile, system?.trim() ? system : 'Answer the request.');
      const args = baseArgs({ model, sysFile });
      let text = '';
      let n = 0;
      for (const p of content ?? []) {
        if (p.type === 'image' && p.data) {
          const ext = /png/.test(p.mediaType ?? '') ? 'png' : /webp/.test(p.mediaType ?? '') ? 'webp' : 'jpg';
          const file = join(dir, `picture-${++n}.${ext}`);
          writeFileSync(file, Buffer.from(p.data, 'base64'));
          args.push('--image', file);
        } else {
          text += String(p.text ?? '');
        }
      }

      const started = Date.now();
      const child = spawn(bin, args, { cwd: dir, stdio: ['pipe', 'pipe', 'pipe'] });
      let out = '';
      let err = '';
      let finished = false;
      const finish = (status, body) => {
        if (finished) return;
        finished = true;
        clearTimeout(timer);
        try { rmSync(dir, { recursive: true, force: true }); } catch {}
        done({ status, body });
      };
      const limit = Math.max(10, Number(timeoutSec) || 600) * 1000;
      const timer = setTimeout(() => {
        child.kill('SIGKILL');
        finish(504, { error: `Codex did not answer within ${Math.round(limit / 1000)} s.` });
      }, limit);
      // Mazda hung up (the author pressed Stop): end the CLI too, so it spends nothing more.
      signal?.addEventListener('abort', () => {
        child.kill('SIGKILL');
        finish(499, { error: 'Mazda stopped waiting for the answer.' });
      }, { once: true });
      if (signal?.aborted) { child.kill('SIGKILL'); finish(499, { error: 'Mazda stopped waiting for the answer.' }); }

      child.stdout.on('data', (c) => { out += c; });
      child.stderr.on('data', (c) => { err += c; if (err.length > 20000) err = err.slice(-20000); });
      child.on('error', (e) => finish(500, { error: `Could not start Codex: ${e.message}` }));
      child.on('close', async (code) => {
        let answer = null;
        let usage = null;
        let failure = null;
        for (const line of out.split('\n')) {
          if (!line.trim()) continue;
          let d;
          try { d = JSON.parse(line); } catch { continue; }
          if (d.type === 'item.completed' && d.item?.type === 'agent_message') answer = d.item.text ?? '';
          else if (d.type === 'turn.completed') usage = usageOf(d.usage, model);
          else if (d.type === 'turn.failed') failure = d.error?.message ?? 'the turn failed';
          else if (d.type === 'error') failure = failure ?? d.message;
        }
        const ms = Date.now() - started;
        const rl = await rateLimit();
        if (failure || answer === null) {
          const why = failure ?? `Codex exited (code ${code}) without an answer. ${err.trim().slice(-600)}`.trim();
          finish(502, { error: `Codex failed: ${why}`, usage, rateLimit: rl });
          return;
        }
        usage = usage ?? usageOf({}, model);
        log(`${new Date().toISOString()}  codex ${model || 'default'}  ${ms} ms  `
          + `${usage.inputTokens} in + ${usage.cacheReadTokens} cache read / ${usage.outputTokens} out`
          + (rl ? `  5h ${Math.round(rl.fiveHour.utilization * 100)}%` : ''));
        finish(200, {
          text: answer,
          model: model || '',
          inputTokens: usage.inputTokens + usage.cacheReadTokens + usage.cacheWriteTokens,
          outputTokens: usage.outputTokens,
          durationMs: ms,
          usage,
          rateLimit: rl,
        });
      });
      child.stdin.on('error', () => {});
      child.stdin.end(text.trim() ? text : '(empty request)');
    });
  }

  // ── One agent turn ─────────────────────────────────────────────────
  function agent(res, { model, effort, system, prompt, runId, mcpToken, timeoutSec }) {
    return new Promise((done) => {
      const dir = mkdtempSync(join(tmpdir(), 'mazda-codex-agent-'));
      const sysFile = join(dir, '.system-prompt.txt');
      writeFileSync(sysFile, system?.trim() ? system : 'Use the mazda tools.');
      const args = [
        ...baseArgs({ model, effort, sysFile }),
        '-c', `mcp_servers.mazda.url=${lit(`${mazdaApiUrl}/api/autolearn/${runId}/mcp`)}`,
        '-c', 'mcp_servers.mazda.bearer_token_env_var="MAZDA_MCP_TOKEN"',
        '-c', 'mcp_servers.mazda.default_tools_approval_mode="approve"',
        '-c', 'mcp_servers.mazda.tool_timeout_sec=180',
      ];

      res.writeHead(200, { 'content-type': 'application/x-ndjson', 'cache-control': 'no-cache' });
      const line = (o) => { if (!res.writableEnded && !res.destroyed) res.write(JSON.stringify(o) + '\n'); };
      const clip = (t, n) => (t.length > n ? t.slice(0, n) + '…' : t);
      const sendRate = (rl) => { if (rl) line({ type: 'rate_limit', ...rl }); };

      const started = Date.now();
      const child = spawn(bin, args, {
        cwd: dir,
        stdio: ['pipe', 'pipe', 'pipe'],
        env: { ...process.env, MAZDA_MCP_TOKEN: String(mcpToken) },
      });
      let buf = '';
      let err = '';
      let turns = 0;
      let lastText = '';
      let lastRate = 0;
      let ended = null;      // the turn.completed / turn.failed event
      let finished = false;
      const finish = () => {
        if (finished) return;
        finished = true;
        clearTimeout(timer);
        try { rmSync(dir, { recursive: true, force: true }); } catch {}
        if (!res.writableEnded) res.end();
        done();
      };
      const limit = Math.max(30, Number(timeoutSec) || 600) * 1000;
      const timer = setTimeout(() => {
        line({ type: 'error', error: `The agent did not finish within ${Math.round(limit / 1000)} s.` });
        child.kill('SIGKILL');
      }, limit);
      // Mazda ended the turn (section closed, run stopped, out of time): stop the agent too.
      res.on('close', () => { if (!finished) child.kill('SIGKILL'); });

      // The window as the turn starts, so Mazda can stop before it spends more.
      rateLimit().then((rl) => { lastRate = Date.now(); sendRate(rl); });

      const onEvent = (d) => {
        const item = d.item;
        if (d.type === 'item.started' && item?.type === 'mcp_tool_call') {
          line({ type: 'tool_use', name: item.tool, input: item.arguments ?? {} });
        } else if (d.type === 'item.completed' && item?.type === 'mcp_tool_call') {
          turns++;
          const text = item.error?.message
            ?? (item.result?.content ?? []).filter((x) => x.type === 'text').map((x) => x.text).join('\n');
          line({ type: 'tool_result', text: clip(String(text ?? ''), 1500), isError: item.status === 'failed' || !!item.error });
          if (Date.now() - lastRate > 20000) { lastRate = Date.now(); rateLimit().then(sendRate); }
        } else if (d.type === 'item.completed' && item?.type === 'agent_message') {
          if (item.text?.trim()) { lastText = item.text.trim(); line({ type: 'text', text: clip(lastText, 4000) }); }
        } else if (d.type === 'item.completed' && item?.type === 'error') {
          // Warnings (e.g. a setting this Codex version ignores); the turn goes on.
          if (item.message) line({ type: 'text', text: clip(`Codex: ${item.message}`, 1000) });
        } else if (d.type === 'turn.completed' || d.type === 'turn.failed') {
          ended = d;
        } else if (d.type === 'error') {
          line({ type: 'error', error: clip(String(d.message ?? 'Codex reported an error.'), 2000) });
        }
      };

      child.stdout.on('data', (c) => {
        buf += c;
        let i;
        while ((i = buf.indexOf('\n')) >= 0) {
          const l = buf.slice(0, i).trim();
          buf = buf.slice(i + 1);
          if (!l) continue;
          try { onEvent(JSON.parse(l)); } catch {}
        }
      });
      child.stderr.on('data', (c) => { err += c; if (err.length > 20000) err = err.slice(-20000); });
      child.on('error', (e) => { line({ type: 'error', error: `Could not start Codex: ${e.message}` }); finish(); });
      child.on('close', async (code) => {
        if (buf.trim()) { try { onEvent(JSON.parse(buf.trim())); } catch {} }
        if (!finished && !res.writableEnded) {
          sendRate(await rateLimit(0));
          if (ended) {
            const ok = ended.type === 'turn.completed';
            const usage = ended.usage ? usageOf(ended.usage, model) : undefined;
            log(`${new Date().toISOString()}  codex agent ${String(runId).slice(0, 8)}  ${model || 'default'}  ${Date.now() - started} ms  `
              + `${turns} tool calls${ok ? '' : '  ' + (ended.error?.message ?? 'failed')}`);
            line({
              type: 'result', ok, isError: !ok, subtype: ok ? 'success' : 'error',
              text: clip(lastText, 4000),
              error: ok ? undefined : String(ended.error?.message ?? 'The Codex turn failed.'),
              turns, durationMs: Date.now() - started, usage,
            });
          } else {
            line({ type: 'error', error: `Codex exited (code ${code}) without a result. ${err.trim().slice(-600)}`.trim() });
          }
        }
        finish();
      });
      child.stdin.on('error', () => {});
      child.stdin.end(String(prompt ?? ''));
    });
  }

  return { version, available: !!version, disabled, complete, agent, rateLimit, close };
}
