#!/usr/bin/env node
// CLI bridge: lets Mazda (running in Docker) use the Claude Code CLI and/or
// the Codex CLI installed and logged in on this computer. At least one of
// them must be installed; Settings in Mazda chooses which one it uses.
//
//   node tools/claude-bridge/bridge.mjs
//
// Mazda sends a prompt over HTTP; the bridge runs `claude -p` or `codex exec`
// with it and returns the answer. Your logins never leave this computer.
//
// Settings come from the repository's .env (the same file docker compose reads):
//   CLAUDE_BRIDGE_TOKEN   required; shared secret Mazda sends as a Bearer token
//   CLAUDE_BRIDGE_PORT    default 8787
//   CLAUDE_BRIDGE_HOST    default: the docker0 address (what host.docker.internal
//                         resolves to on Linux), else 127.0.0.1
//   CLAUDE_BRIDGE_MAX_PARALLEL  default 2
//   CLAUDE_BIN            default "claude"
//   CODEX_BIN             default "codex"
//   MAZDA_API_URL         default http://127.0.0.1:5080; where the agent route
//                         reaches Mazda's browser tools
//
// Every call is isolated from your own Claude Code setup: no tools, no MCP
// servers, no settings files (so none of your hooks), no CLAUDE.md (it runs in
// an empty temporary folder) and no saved session.
//
// Claude Code routes (Codex has the same two under /v1/codex/, see codex.mjs):
//   POST /v1/complete  one answer, no tools at all.
//   POST /v1/agent     "learn automatically": one turn of Claude Code exploring the
//                      browser tab Mazda attached. Its ONLY tools are Mazda's
//                      own browser tools for that run (MCP over HTTP at
//                      MAZDA_API_URL/api/autolearn/<run id>/mcp, with the
//                      turn's one-time token). The bridge builds that address
//                      itself, so a caller can never point Claude elsewhere.
//                      Streams what the agent does as NDJSON, including
//                      Claude Code's 5-hour usage after each model call.
//                      Takes an optional `effort` (claude --effort).

import http from 'node:http';
import { spawn, execFileSync } from 'node:child_process';
import { mkdtempSync, writeFileSync, rmSync, readFileSync, existsSync } from 'node:fs';
import { networkInterfaces, tmpdir } from 'node:os';
import { join, dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { createCodex, CODEX_EFFORTS } from './codex.mjs';
import { timingSafeEqual } from 'node:crypto';

const here = dirname(fileURLToPath(import.meta.url));
const envFile = resolve(here, '..', '..', '.env');

function readDotEnv(file) {
  const out = {};
  if (!existsSync(file)) return out;
  for (const line of readFileSync(file, 'utf8').split(/\r?\n/)) {
    const m = line.match(/^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.*)\s*$/);
    if (!m) continue;
    let v = m[2];
    if ((v.startsWith('"') && v.endsWith('"')) || (v.startsWith("'") && v.endsWith("'"))) v = v.slice(1, -1);
    out[m[1]] = v;
  }
  return out;
}

const fileEnv = readDotEnv(envFile);
const env = (k, d) => process.env[k] ?? fileEnv[k] ?? d;

const TOKEN = env('CLAUDE_BRIDGE_TOKEN', '');
const PORT = Number(env('CLAUDE_BRIDGE_PORT', '8787'));
const MAX_PARALLEL = Math.max(1, Number(env('CLAUDE_BRIDGE_MAX_PARALLEL', '2')));
const CLAUDE = env('CLAUDE_BIN', 'claude');
const CODEX = env('CODEX_BIN', 'codex');
const MAX_BODY = 50 * 1024 * 1024;
const MAZDA_API_URL = String(env('MAZDA_API_URL', 'http://127.0.0.1:5080')).replace(/\/+$/, '');
const GUID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const EFFORTS = new Set(['low', 'medium', 'high', 'xhigh', 'max']);

if (!TOKEN) {
  console.error(`CLAUDE_BRIDGE_TOKEN is not set (looked in the environment and ${envFile}).`);
  console.error('Create one, then restart the Mazda API so it picks it up too:');
  console.error(`  echo "CLAUDE_BRIDGE_TOKEN=$(node -e "console.log(require('crypto').randomBytes(32).toString('hex'))")" >> ${envFile}`);
  console.error('  docker compose up -d api');
  process.exit(1);
}

function defaultHost() {
  // On Linux, host.docker.internal:host-gateway is the docker0 address.
  const d0 = networkInterfaces().docker0?.find((a) => a.family === 'IPv4');
  if (d0) return d0.address;
  // docker0 is "down" while no container uses the default network, and Node
  // then leaves it out, but its address still works and containers resolve
  // host.docker.internal to it.
  try {
    const m = execFileSync('ip', ['-4', '-o', 'addr', 'show', 'docker0'], { encoding: 'utf8', timeout: 5000 })
      .match(/inet (\d+\.\d+\.\d+\.\d+)/);
    if (m) return m[1];
  } catch {}
  return '127.0.0.1';
}
const HOST = env('CLAUDE_BRIDGE_HOST', defaultHost());

let version = null;
try {
  version = execFileSync(CLAUDE, ['--version'], { encoding: 'utf8', timeout: 20000 }).trim();
} catch {}
const codex = createCodex({ bin: CODEX, mazdaApiUrl: MAZDA_API_URL });
if (!version && !codex.available) {
  console.error(`Neither "${CLAUDE} --version" nor "${CODEX} --version" could run.`);
  console.error('Install Claude Code or Codex and make sure it is on PATH, or set CLAUDE_BIN / CODEX_BIN to its full path.');
  process.exit(1);
}
const claudeAvailable = !!version;
process.on('exit', () => codex.close());
for (const sig of ['SIGINT', 'SIGTERM']) process.on(sig, () => process.exit(0));

// ── A small queue: at most MAX_PARALLEL claude processes at once ──
let running = 0;
const waiting = [];
const acquire = () => new Promise((r) => { if (running < MAX_PARALLEL) { running++; r(); } else waiting.push(r); });
const release = () => { const next = waiting.shift(); if (next) next(); else running--; };

const authorized = (req) => {
  const got = Buffer.from(String(req.headers.authorization ?? ''));
  const want = Buffer.from(`Bearer ${TOKEN}`);
  return got.length === want.length && timingSafeEqual(got, want);
};

const send = (res, status, body) => {
  const json = JSON.stringify(body);
  res.writeHead(status, { 'content-type': 'application/json', 'content-length': Buffer.byteLength(json) });
  res.end(json);
};

const readBody = (req) => new Promise((resolveBody, reject) => {
  const chunks = [];
  let size = 0;
  req.on('data', (c) => {
    size += c.length;
    if (size > MAX_BODY) { reject(new Error('request too large')); req.destroy(); return; }
    chunks.push(c);
  });
  req.on('end', () => resolveBody(Buffer.concat(chunks).toString('utf8')));
  req.on('error', reject);
});

/**
 * Exact usage from Claude Code's result line. `inputTokens` is uncached input
 * only (Anthropic's convention): cache reads and cache writes are separate and
 * priced differently. `models` lists every model the call used (Claude Code
 * reports them per model), each with its own list-price cost.
 */
function usageOf(result) {
  const u = result.usage ?? {};
  const n = (v) => (Number.isFinite(Number(v)) ? Number(v) : 0);
  const models = Object.entries(result.modelUsage ?? {}).map(([id, m]) => ({
    id,
    inputTokens: n(m.inputTokens),
    cacheReadTokens: n(m.cacheReadInputTokens),
    cacheWriteTokens: n(m.cacheCreationInputTokens),
    outputTokens: n(m.outputTokens),
    thinkingTokens: n(m.thinkingTokens),
    costUsd: n(m.costUSD),
  }));
  const sum = (k) => models.reduce((s, m) => s + m[k], 0);
  const has = models.length > 0;
  return {
    inputTokens: has ? sum('inputTokens') : n(u.input_tokens),
    cacheReadTokens: has ? sum('cacheReadTokens') : n(u.cache_read_input_tokens),
    cacheWriteTokens: has ? sum('cacheWriteTokens') : n(u.cache_creation_input_tokens),
    outputTokens: has ? sum('outputTokens') : n(u.output_tokens),
    thinkingTokens: has ? sum('thinkingTokens') : n(u.output_tokens_details?.thinking_tokens),
    costUsd: n(result.total_cost_usd),
    models,
  };
}

/**
 * The subscription's 5-hour window from Claude Code's `rate_limit_event`:
 * { fiveHour: { utilization 0–1, resetsAt Unix seconds } }, or null when the
 * event does not carry it (API-key logins have no such window).
 */
function rateLimitOf(event) {
  const info = event?.rate_limit_info ?? {};
  const w = info.unifiedWindows?.five_hour
    ?? (info.rateLimitType === 'five_hour' ? { utilization: info.utilization, resetsAt: info.resetsAt } : null);
  const utilization = Number(w?.utilization);
  if (!w || w.utilization == null || !Number.isFinite(utilization)) return null;
  const resetsAt = Number(w.resetsAt);
  return { fiveHour: { utilization, resetsAt: Number.isFinite(resetsAt) ? resetsAt : null } };
}

/** Runs one isolated `claude -p` call. Resolves to { status, body }. */
function complete({ model, system, content, timeoutSec, signal }) {
  return new Promise((done) => {
    const dir = mkdtempSync(join(tmpdir(), 'mazda-claude-'));
    const sysFile = join(dir, '.system-prompt.txt');
    writeFileSync(sysFile, system ?? '');
    const args = [
      '-p', '--input-format', 'stream-json', '--output-format', 'stream-json', '--verbose',
      '--system-prompt-file', sysFile,
      '--tools', '',
      '--strict-mcp-config',
      '--setting-sources', '',
      '--no-session-persistence',
    ];
    if (model) args.push('--model', model);

    const blocks = (content ?? []).map((p) => p.type === 'image'
      ? { type: 'image', source: { type: 'base64', media_type: p.mediaType || 'image/jpeg', data: p.data } }
      : { type: 'text', text: String(p.text ?? '') });
    const message = JSON.stringify({ type: 'user', message: { role: 'user', content: blocks } }) + '\n';

    const started = Date.now();
    const child = spawn(CLAUDE, args, { cwd: dir, stdio: ['pipe', 'pipe', 'pipe'] });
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
      finish(504, { error: `Claude Code did not answer within ${Math.round(limit / 1000)} s.` });
    }, limit);
    // Mazda hung up (the author pressed Stop): end the CLI too, so it spends nothing more.
    signal?.addEventListener('abort', () => {
      child.kill('SIGKILL');
      finish(499, { error: 'Mazda stopped waiting for the answer.' });
    }, { once: true });
    if (signal?.aborted) { child.kill('SIGKILL'); finish(499, { error: 'Mazda stopped waiting for the answer.' }); }

    child.stdout.on('data', (c) => { out += c; });
    child.stderr.on('data', (c) => { err += c; if (err.length > 20000) err = err.slice(-20000); });
    child.on('error', (e) => finish(500, { error: `Could not start Claude Code: ${e.message}` }));
    child.on('close', (code) => {
      let result = null;
      let rateLimit = null;
      for (const line of out.split('\n')) {
        if (!line.trim()) continue;
        try {
          const d = JSON.parse(line);
          if (d.type === 'result') result = d;
          else if (d.type === 'rate_limit_event') rateLimit = rateLimitOf(d) ?? rateLimit;
        } catch {}
      }
      const ms = Date.now() - started;
      if (!result) {
        finish(502, { error: `Claude Code exited (code ${code}) without an answer. ${err.trim().slice(-600)}`.trim() });
        return;
      }
      const usage = usageOf(result);
      // Kept for older Mazda versions: all input (uncached + cache read + cache write) in one number.
      const inputTokens = usage.inputTokens + usage.cacheReadTokens + usage.cacheWriteTokens;
      const outputTokens = usage.outputTokens;
      if (result.is_error || result.subtype !== 'success') {
        const why = typeof result.result === 'string' && result.result.trim()
          ? result.result.trim()
          : (result.errors?.join?.('; ') || result.subtype || 'unknown error');
        // A failed call can still have used tokens: report them.
        finish(502, { error: `Claude Code failed: ${why}`, usage, rateLimit });
        return;
      }
      console.log(`${new Date().toISOString()}  ${model || 'default'}  ${ms} ms  `
        + `${usage.inputTokens} in + ${usage.cacheReadTokens} cache read + ${usage.cacheWriteTokens} cache write / `
        + `${usage.outputTokens} out  $${usage.costUsd.toFixed(6)}`);
      finish(200, {
        text: result.result ?? '',
        model: model || '',
        inputTokens,
        outputTokens,
        costUsd: usage.costUsd,
        durationMs: ms,
        usage,
        rateLimit,
      });
    });
    child.stdin.on('error', () => {});
    child.stdin.end(message);
  });
}

/**
 * Runs one agent turn: `claude -p` whose only tools are Mazda's browser tools
 * for the run. Writes NDJSON lines to `res` as the agent works:
 *   {type:"text",text} {type:"tool_use",name,input} {type:"tool_result",text,isError}
 *   {type:"rate_limit",fiveHour:{utilization,resetsAt}} {type:"error",error},
 *   and last {type:"result",ok,isError,subtype,text,turns,durationMs,usage}
 * Kills the agent when the caller goes away or the time is up.
 */
function agent(res, { model, effort, system, prompt, runId, mcpToken, maxTurns, timeoutSec }) {
  return new Promise((done) => {
    const dir = mkdtempSync(join(tmpdir(), 'mazda-agent-'));
    const sysFile = join(dir, '.system-prompt.txt');
    const mcpFile = join(dir, '.mcp.json');
    writeFileSync(sysFile, system ?? '');
    writeFileSync(mcpFile, JSON.stringify({
      mcpServers: {
        mazda: {
          type: 'http',
          url: `${MAZDA_API_URL}/api/autolearn/${runId}/mcp`,
          headers: { Authorization: `Bearer ${mcpToken}` },
        },
      },
    }));
    const args = [
      '-p', '--output-format', 'stream-json', '--verbose',
      '--system-prompt-file', sysFile,
      '--mcp-config', mcpFile,
      '--strict-mcp-config',
      '--tools', '',
      '--allowedTools', 'mcp__mazda__*',
      '--setting-sources', '',
      '--no-session-persistence',
      '--max-turns', String(Math.max(1, Math.min(300, Number(maxTurns) || 60))),
    ];
    if (model) args.push('--model', model);
    if (effort) args.push('--effort', effort);

    res.writeHead(200, { 'content-type': 'application/x-ndjson', 'cache-control': 'no-cache' });
    const line = (o) => { if (!res.writableEnded) res.write(JSON.stringify(o) + '\n'); };
    const clip = (t, n) => (t.length > n ? t.slice(0, n) + '…' : t);

    const started = Date.now();
    const child = spawn(CLAUDE, args, { cwd: dir, stdio: ['pipe', 'pipe', 'pipe'] });
    let buf = '';
    let err = '';
    let gotResult = false;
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

    const onEvent = (d) => {
      if (d.type === 'assistant') {
        for (const c of d.message?.content ?? []) {
          if (c.type === 'text' && c.text?.trim()) line({ type: 'text', text: clip(c.text.trim(), 4000) });
          else if (c.type === 'tool_use') line({ type: 'tool_use', name: c.name, input: c.input ?? {} });
        }
      } else if (d.type === 'user') {
        for (const c of d.message?.content ?? []) {
          if (c.type !== 'tool_result') continue;
          const text = typeof c.content === 'string' ? c.content
            : (c.content ?? []).filter((x) => x.type === 'text').map((x) => x.text).join('\n');
          line({ type: 'tool_result', text: clip(text, 1500), isError: !!c.is_error });
        }
      } else if (d.type === 'rate_limit_event') {
        const rl = rateLimitOf(d);
        if (rl) line({ type: 'rate_limit', ...rl });
      } else if (d.type === 'system' && d.subtype === 'init') {
        const mazda = (d.mcp_servers ?? []).find((m) => m.name === 'mazda');
        if (mazda && mazda.status !== 'connected')
          line({ type: 'error', error: `Claude Code could not reach Mazda's browser tools at ${MAZDA_API_URL} (${mazda.status}). Set MAZDA_API_URL for the bridge.` });
      } else if (d.type === 'result') {
        gotResult = true;
        const usage = usageOf(d);
        const ok = !d.is_error && d.subtype === 'success';
        console.log(`${new Date().toISOString()}  agent ${String(runId).slice(0, 8)}  ${model || 'default'}  ${Date.now() - started} ms  `
          + `${d.num_turns ?? 0} turns  $${usage.costUsd.toFixed(6)}${ok ? '' : '  ' + (d.subtype || 'error')}`);
        line({
          type: 'result', ok, isError: !ok, subtype: d.subtype ?? '',
          text: typeof d.result === 'string' ? clip(d.result, 4000) : '',
          error: ok ? undefined : (d.errors?.join?.('; ') || undefined),
          turns: d.num_turns ?? 0, durationMs: Date.now() - started, usage,
        });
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
    child.on('error', (e) => { line({ type: 'error', error: `Could not start Claude Code: ${e.message}` }); finish(); });
    child.on('close', (code) => {
      if (buf.trim()) { try { onEvent(JSON.parse(buf.trim())); } catch {} }
      if (!gotResult) line({ type: 'error', error: `Claude Code exited (code ${code}) without a result. ${err.trim().slice(-600)}`.trim() });
      finish();
    });
    child.stdin.on('error', () => {});
    child.stdin.end(String(prompt ?? ''));
  });
}

const server = http.createServer(async (req, res) => {
  try {
    if (!authorized(req)) return send(res, 401, { error: 'Missing or wrong bridge token.' });
    const path = (req.url ?? '').split('?')[0];
    if (req.method === 'GET' && path === '/health') {
      const clis = [...(claudeAvailable ? ['claude'] : []), ...(codex.available ? ['codex'] : [])];
      const capabilities = [...(claudeAvailable ? ['complete', 'agent', 'agent-usage'] : []), ...(codex.available ? ['codex'] : [])];
      return send(res, 200, {
        ok: true, version: version ?? codex.version, claudeVersion: version, codexVersion: codex.version,
        clis, running, waiting: waiting.length, maxParallel: MAX_PARALLEL, capabilities,
      });
    }
    const isCodex = path.startsWith('/v1/codex/');
    if (req.method === 'POST' && (path === '/v1/agent' || path === '/v1/codex/agent')) {
      if (isCodex ? !codex.available : !claudeAvailable)
        return send(res, 503, { error: isCodex
          ? `Codex is not installed on the bridge's computer (could not run "${CODEX}"). Set CODEX_BIN and restart the bridge.`
          : `Claude Code is not installed on the bridge's computer (could not run "${CLAUDE}"). Set CLAUDE_BIN and restart the bridge.` });
      let body;
      try { body = JSON.parse(await readBody(req)); } catch (e) { return send(res, 400, { error: `Bad request: ${e.message}` }); }
      if (!GUID_RE.test(String(body?.runId ?? ''))) return send(res, 400, { error: 'runId must be a GUID.' });
      if (!/^[A-Za-z0-9_-]{20,200}$/.test(String(body?.mcpToken ?? ''))) return send(res, 400, { error: 'mcpToken is missing or malformed.' });
      if (!String(body?.prompt ?? '').trim()) return send(res, 400, { error: 'prompt is required.' });
      const efforts = isCodex ? CODEX_EFFORTS : EFFORTS;
      if (body?.effort != null && !efforts.has(String(body.effort)))
        return send(res, 400, { error: `effort must be one of ${[...efforts].join(', ')}.` });
      await acquire();
      try {
        if (isCodex) await codex.agent(res, body); else await agent(res, body);
        return;
      } finally {
        release();
      }
    }
    if (req.method === 'POST' && (path === '/v1/complete' || path === '/v1/codex/complete')) {
      if (isCodex ? !codex.available : !claudeAvailable)
        return send(res, 503, { error: isCodex
          ? `Codex is not installed on the bridge's computer (could not run "${CODEX}"). Set CODEX_BIN and restart the bridge.`
          : `Claude Code is not installed on the bridge's computer (could not run "${CLAUDE}"). Set CLAUDE_BIN and restart the bridge.` });
      let body;
      try { body = JSON.parse(await readBody(req)); } catch (e) { return send(res, 400, { error: `Bad request: ${e.message}` }); }
      if (!Array.isArray(body?.content) || body.content.length === 0) return send(res, 400, { error: 'content must be a non-empty array.' });
      // Closed before the answer was sent: Mazda gave up on this call.
      const hungUp = new AbortController();
      res.on('close', () => { if (!res.writableEnded) hungUp.abort(); });
      await acquire();
      try {
        if (hungUp.signal.aborted) return;
        const call = { ...body, signal: hungUp.signal };
        const r = isCodex ? await codex.complete(call) : await complete(call);
        if (hungUp.signal.aborted) return;
        return send(res, r.status, r.body);
      } finally {
        release();
      }
    }
    return send(res, 404, { error: 'Not found.' });
  } catch (e) {
    if (res.headersSent) { try { res.end(); } catch {} return; }
    return send(res, 500, { error: String(e?.message ?? e) });
  }
});
server.requestTimeout = 0;   // calls can take minutes; each one has its own timeout
server.headersTimeout = 60_000;

server.on('error', (e) => {
  console.error(`Could not listen on ${HOST}:${PORT}: ${e.message}`);
  if (e.code === 'EADDRNOTAVAIL') console.error('Set CLAUDE_BRIDGE_HOST to an address of this computer (e.g. 127.0.0.1).');
  process.exit(1);
});
server.listen(PORT, HOST, () => {
  console.log(`CLI bridge listening on http://${HOST}:${PORT}`);
  console.log(`  Claude Code: ${version ?? `not found (${CLAUDE})`}`);
  console.log(`  Codex:       ${codex.version ?? `not found (${CODEX})`}`);
  console.log(`Mazda reaches it at http://host.docker.internal:${PORT} — choose "Claude Code on this computer" or "Codex on this computer" in Settings.`);
  console.log(`At most ${MAX_PARALLEL} call(s) at once. Ctrl+C to stop.`);
});
