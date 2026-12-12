using System.Reflection;
using System.Text;
using System.Text.Json;
using Mazda.Application.Common.Abstractions;

namespace Mazda.Infrastructure.Runner;

/// <summary>
/// Builds the long-lived Playwright spec behind "learn automatically": the
/// hands the agent drives the attached tab with.
///
/// It attaches exactly like every other harness (shared
/// <see cref="FunctionHarnessBuilder.AppendPreamble"/>), then polls
/// <c>MZ_CMD_DIR</c> for <c>cmd-&lt;n&gt;.json</c> (n = 1, 2, …; the host
/// writes each atomically), runs it, waits for the page to settle, and
/// answers with one stdout line: <c>__MZ_DRV__ {n, ok, snapshot | error, note}</c>
/// (a screenshot answers <c>{n, ok, shot}</c>: the JPEG file it wrote in the command folder;
/// an action that redrew a chart adds <c>drawn</c> and, when it helps, a <c>shot</c> of just that chart).
/// Every action is real CDP input, so the recorder watching the same tab
/// records it like a person's. Refs name the last snapshot's element handles,
/// kept here in Node (nothing is written into the page), and are stable: a
/// control keeps its ref from one snapshot to the next while it stays.
/// Exits when the runner drops the STOP file or the tab closes.
/// </summary>
internal static class DriverScriptBuilder
{
    public const string LinePrefix = "__MZ_DRV__ ";
    public const string CmdDirEnv = "MZ_CMD_DIR";
    /// <summary>Controls a snapshot lists at most; the agent sees fewer (<c>SnapshotText</c>).</summary>
    public const int MaxElements = 300;
    public const int MaxWaitMs = 5_000;
    /// <summary>How long Playwright waits for a control to be clickable before the action fails (it said why).</summary>
    public const int ActionMs = 5_000;

    public static string PageSource => PageScript.Value;
    public static string WatchSource => WatchScript.Value;

    private static readonly Lazy<string> PageScript = new(() => Embedded("driver-page.js"));
    /// <summary>Did an action redraw a chart (canvas or large SVG)? See driver-watch.js.</summary>
    private static readonly Lazy<string> WatchScript = new(() => Embedded("driver-watch.js"));

    private static string Embedded(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Mazda.Driver." + name)
            ?? throw new InvalidOperationException($"Embedded {name} not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim().TrimEnd(';');
    }

    public static string Build(CdpTarget target, IReadOnlyList<string>? allowedOrigins = null)
    {
        if (target.TargetId is null)
            throw new InvalidOperationException("The driver requires an attached tab (CDP targetId).");

        var sb = new StringBuilder();
        sb.AppendLine("import * as __mzFs from 'node:fs';");
        sb.AppendLine("import * as __mzPath from 'node:path';");
        sb.AppendLine("import * as __mzModule from 'node:module';");
        // The PNG and JPEG codecs bundled with Playwright, to crop screenshots in
        // Node (see shootRect). Null when they cannot be found: then screenshots
        // are whole-screen only.
        sb.AppendLine("""
            const __mzImg: any = (() => {
              try {
                const req = __mzModule.createRequire(__mzPath.join(process.cwd(), 'mazda.spec.ts'));
                let core = 'playwright-core';
                // @playwright/test's own copy (its package root holds index.js).
                try { core = __mzPath.join(__mzPath.dirname(req.resolve('@playwright/test')), 'node_modules', 'playwright-core'); req.resolve(core + '/lib/utilsBundle'); }
                catch { core = 'playwright-core'; }
                const u = req(core + '/lib/utilsBundle');
                return u && u.PNG && u.PNG.sync && u.jpegjs ? u : null;
              } catch { return null; }
            })();
            """);
        FunctionHarnessBuilder.AppendPreamble(sb, "mazda-driver", target);
        FunctionHarnessBuilder.AppendSettleHelper(sb);
        // The page function, compiled here so it can be called with arguments (the previous snapshot's element handles).
        // The source starts with comments: "return (\n…\n)" keeps "return //…" from returning undefined.
        sb.AppendLine($"  const OBSERVE_FN: any = new Function('return (\\n' + {JsonSerializer.Serialize(PageScript.Value)} + '\\n)')();");
        sb.AppendLine($"  const WATCH: any = new Function('return (\\n' + {JsonSerializer.Serialize(WatchScript.Value)} + '\\n)')();");
        sb.AppendLine($"  const MAX_ELEMENTS = {MaxElements};");
        sb.AppendLine($"  const MAX_WAIT_MS = {MaxWaitMs};");
        sb.AppendLine($"  const ACTION_MS = {ActionMs};");
        var origins = (allowedOrigins ?? Array.Empty<string>()).Select(o => o.TrimEnd('/').ToLowerInvariant()).ToArray();
        sb.AppendLine($"  const ALLOWED: string[] = {JsonSerializer.Serialize(origins)};");
        sb.Append(Body);
        sb.AppendLine("});");
        return sb.ToString();
    }

    // Plain string (not interpolated) so braces need no escaping.
    private const string Body = """
          test.setTimeout(0);
          const CMD_DIR = process.env.MZ_CMD_DIR || '';
          const STOP_FILE = process.env.MAZDA_STOP_FILE || '';
          if (!CMD_DIR) throw new Error('MZ_CMD_DIR is not set.');
          const out = (o: any) => console.log('__MZ_DRV__ ' + JSON.stringify(o));
          const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));
          // Chrome draws no frames for a tab behind another tab in its window:
          // a screenshot of it never answers, and Playwright's checks that wait
          // for animation frames crawl. So the tab is brought to the front
          // whenever it is hidden (the author was told not to use it meanwhile).
          // A page whose main thread is stuck (a script or a layout that does not
          // end) answers nothing: the check gives up after a few seconds, and says so.
          const UNRESPONSIVE = 'The app\'s page does not respond: its main thread is busy and does not end (Chrome may show "Page unresponsive"). Nothing can run on it until the tab is reloaded.';
          const front = async () => {
            const state: any = await Promise.race([
              page.evaluate(() => document.visibilityState).catch(() => 'gone'),
              sleep(PAGE_ANSWER_MS).then(() => 'no-answer'),
            ]);
            if (state === 'no-answer') throw new Error(UNRESPONSIVE);
            if (state !== 'hidden') return false;
            await page.bringToFront().catch(() => {});
            await sleep(150);
            return true;
          };
          const PAGE_ANSWER_MS = 5_000;
          const msg = (e: any) => String(e && e.message ? e.message : e).split('\n')[0].slice(0, 400);

          let closed = false;
          page.on('close', () => { closed = true; });
          browser.on('disconnected', () => { closed = true; });

          // The app's own sites. The tab is brought back when an action leaves them.
          const originOf = (u: string) => { try { return new URL(u).origin.toLowerCase(); } catch { return null; } };
          const onApp = (u: string) => {
            const o = originOf(u);
            if (!o || o === 'null') return u === 'about:blank' || u === '';
            return ALLOWED.length === 0 || ALLOWED.includes(o);
          };
          let lastOnApp: string | null = onApp(page.url()) ? page.url() : null;

          // Native alert / confirm / prompt: accepted (a prompt with its default
          // value), so deletes and submits really happen, and reported to the agent.
          let dialogNote: string | null = null;
          page.on('dialog', (d: any) => {
            const kind = d.type();
            dialogNote = 'The page showed a ' + kind + ' dialog' + (d.message() ? ': "' + String(d.message()).slice(0, 200) + '"' : '') +
              (kind === 'beforeunload' ? '; Mazda left the page.' : '; Mazda accepted it.');
            (kind === 'prompt' ? d.accept(d.defaultValue()) : d.accept()).catch(() => {});
          });
          // A new tab to another site is closed; one on the app is left alone (the agent stays on this tab).
          page.on('popup', async (p: any) => {
            try { await p.waitForLoadState('domcontentloaded', { timeout: 5_000 }); } catch { }
            const u = p.url();
            if (u && u !== 'about:blank' && !onApp(u)) {
              dialogNote = 'A new tab to ' + (originOf(u) || u) + ' opened, outside the app; Mazda closed it.';
              p.close().catch(() => {});
            } else dialogNote = 'A new tab opened (' + u + '); Mazda stays on this tab.';
          });

          // Ref number → element handle, for the controls of the latest snapshot.
          // A control keeps its number across snapshots while it stays on the page.
          let refs = new Map<number, any>();
          let nextRef = 1;
          let dlgHandle: any = null;

          const observe = async () => {
            const prevRefs = [...refs.keys()];
            const prev = prevRefs.map((k) => refs.get(k));
            let res: any = null;
            for (let attempt = 0; attempt < 3; attempt++) {
              // After a navigation the old handles belong to a page that is gone:
              // a retry reads without them (new controls then simply get new numbers).
              const withPrev = attempt === 0;
              try {
                res = await page.evaluateHandle(OBSERVE_FN, {
                  max: MAX_ELEMENTS, prev: withPrev ? prev : [], prevRefs: withPrev ? prevRefs : [], next: nextRef,
                });
                break;
              } catch (e) {
                if (attempt === 2) throw e;
                // A navigation destroyed the context mid-read: wait for the new page and read again.
                await page.waitForLoadState('domcontentloaded', { timeout: 10_000 }).catch(() => {});
              }
            }
            const data = await (await res.getProperty('data')).jsonValue();
            const nums: number[] = await (await res.getProperty('refs')).jsonValue();
            const fresh = new Map<number, any>();
            const els = await res.getProperty('els');
            for (const [k, v] of await els.getProperties()) {
              const el = v.asElement();
              const num = /^\d+$/.test(k) ? nums[Number(k)] : undefined;
              if (el && num) fresh.set(num, el); else v.dispose().catch(() => {});
            }
            els.dispose().catch(() => {});
            // The old handles are separate objects from the new ones: safe to let go now.
            for (const h of refs.values()) h.dispose().catch(() => {});
            if (dlgHandle) dlgHandle.dispose().catch(() => {});
            refs = fresh;
            if (Number(data.next) > nextRef) nextRef = Number(data.next);
            const d = (await res.getProperty('dlg')).asElement();
            dlgHandle = d || null;
            res.dispose().catch(() => {});
            return data;
          };

          const handleOf = (ref: any) => {
            const m = /^e(\d+)$/.exec(String(ref || ''));
            const h = m ? refs.get(Number(m[1])) : null;
            if (!h) throw new Error('Unknown ref "' + ref + '". Use a ref from the latest snapshot.');
            return h;
          };

          // Why Playwright gave up: the last actionability line of its call log
          // ("<div class=backdrop> intercepts pointer events", "element is not
          // visible", …). Without it the agent can only guess what to do next.
          const reasonOf = (e: any) => {
            const lines = String(e && e.message ? e.message : e).replace(/\x1b\[[0-9;]*m/g, '').split('\n');
            const hints = lines.filter((l) => /intercepts pointer events|not visible|not stable|not enabled|not editable|detached|outside of the viewport/i.test(l));
            return hints.length ? hints[hints.length - 1].replace(/^\s*-\s*/, '').trim().slice(0, 240) : '';
          };

          // A ref from before the page changed points at an element that is gone.
          const act = async (fn: () => Promise<any>) => {
            try { return await fn(); }
            catch (e) {
              const m = msg(e);
              if (/not attached|detached|Execution context was destroyed|Target closed|Cannot find context|has been closed/i.test(m))
                throw new Error('That element is no longer on the page (it changed). Call snapshot and use the new refs.');
              if (/Timeout/i.test(m)) {
                const why = reasonOf(e);
                throw new Error('The element did not respond within ' + ACTION_MS / 1000 + ' s' +
                  (why ? ': ' + why + '.' : ' (covered, hidden or not clickable).'));
              }
              throw e;
            }
          };

          // A key on a control: straight to the keyboard when it already has the
          // focus (as after typing into it); focusing it again can hang on editors.
          const pressOn = async (h: any, key: string) => {
            const focused = await h.evaluate((e: any) => {
              const a = document.activeElement;
              return !!a && (a === e || e.contains(a));
            }).catch(() => false);
            if (focused) await page.keyboard.press(key);
            else await act(() => h.press(key, { timeout: ACTION_MS }));
          };

          // Why the last action's settle ran out (requests still open, or the page kept changing); null when it settled.
          let settled: string | null = null;
          const run = async (c: any): Promise<string | null> => {
            switch (c.op) {
              case 'observe': return null;
              case 'click': await act(() => handleOf(c.ref).click({ timeout: ACTION_MS })); break;
              case 'hover': await act(() => handleOf(c.ref).hover({ timeout: ACTION_MS })); break;
              case 'type': {
                const h = handleOf(c.ref);
                await act(() => h.fill(String(c.text ?? ''), { timeout: ACTION_MS }));
                if (c.submit) await pressOn(h, 'Enter');
                break;
              }
              case 'press':
                if (c.ref) await pressOn(handleOf(c.ref), String(c.key));
                else await page.keyboard.press(String(c.key));
                break;
              case 'select': {
                const h = handleOf(c.ref);
                const tag = String(await h.evaluate((e: any) => e.tagName)).toLowerCase();
                if (tag !== 'select') throw new Error('That is not a native select. Click it, then click the option in the list it opens.');
                const opt = String(c.option ?? '');
                let done: string[] = [];
                try { done = await h.selectOption({ label: opt }, { timeout: 5_000 }); } catch { }
                if (!done.length) {
                  try { done = await h.selectOption(opt, { timeout: 5_000 }); }
                  catch { throw new Error('No option "' + opt + '" in that list.'); }
                }
                break;
              }
              case 'drag': {
                // Real pointer input with small steps, so both pointer-driven drag
                // libraries (CDK, which waits for a few px of movement) and HTML5
                // drag and drop (Playwright intercepts it in Chromium) see a drag.
                const src = handleOf(c.ref);
                let dst: any = null;
                if (c.to) dst = handleOf(c.to);
                else if (c.toText) {
                  dst = await page.getByText(String(c.toText)).first().elementHandle({ timeout: 5_000 }).catch(() => null);
                  if (!dst) throw new Error('No visible text "' + c.toText + '" to drop on.');
                } else throw new Error('drag needs where to drop: to or to_text.');
                await act(() => src.scrollIntoViewIfNeeded({ timeout: 5_000 }));
                const a = await src.boundingBox();
                if (!a) throw new Error('The item to drag is not on screen.');
                const ax = a.x + a.width / 2, ay = a.y + a.height / 2;
                await page.mouse.move(ax, ay);
                await page.mouse.down();
                try {
                  await page.mouse.move(ax + 6, ay + 6, { steps: 4 });
                  await dst.scrollIntoViewIfNeeded({ timeout: 5_000 }).catch(() => {});
                  const b = await dst.boundingBox();
                  if (!b) throw new Error('The place to drop on is not on screen.');
                  const bx = b.x + b.width / 2, by = b.y + b.height / 2;
                  await page.mouse.move(bx, by, { steps: 15 });
                  await page.mouse.move(bx + 2, by + 2, { steps: 2 });
                  await sleep(150);
                } finally {
                  await page.mouse.up().catch(() => {});
                  if (!c.to && dst) dst.dispose().catch(() => {});
                }
                break;
              }
              case 'scroll':
                if (c.ref) await act(() => handleOf(c.ref).scrollIntoViewIfNeeded({ timeout: 5_000 }));
                else {
                  const dy = await page.evaluate(() => Math.round(window.innerHeight * 0.8));
                  await page.mouse.wheel(0, c.direction === 'up' ? -dy : dy);
                  await sleep(300);
                }
                break;
              case 'navigate':
                await page.goto(String(c.url), { waitUntil: 'domcontentloaded', timeout: 30_000 });
                break;
              case 'back': {
                const r = await page.goBack({ waitUntil: 'domcontentloaded', timeout: 15_000 });
                if (!r) return 'There was no page to go back to.';
                break;
              }
              case 'wait':
                await sleep(Math.max(0, Math.min(MAX_WAIT_MS, Number(c.ms) || 1000)));
                return null;
              default:
                throw new Error('Unknown command ' + c.op + '.');
            }
            settled = await __mzSettle(page);
            return null;
          };

          // A JPEG of the viewport, or of one control with some room around it,
          // at most SHOT_MAX_W pixels wide: an image stays in the agent's context
          // for the rest of its turn, and its cost grows with its size.
          // Taken with CDP's Page.captureScreenshot on a short-lived session: it
          // writes nothing into the page (Playwright's screenshot may inject a
          // caret-hiding style, which the recorder would see). Only looks: no
          // snapshot afterwards, so the agent's refs stay valid.
          const SHOT_MAX_W = 1024;
          const SHOT_TIMEOUT_MS = 8_000;
          const viewport = (): Promise<any> => page.evaluate(() => ({ w: innerWidth, h: innerHeight, sx: scrollX, sy: scrollY, dpr: devicePixelRatio || 1 }));
          // A rect of the viewport (CSS pixels) as a JPEG file, at most
          // SHOT_MAX_W pixels wide.
          //
          // Chrome is asked only for a plain copy of what is on screen: no clip,
          // no scale. Given a clip or a scale, Page.captureScreenshot re-renders
          // the page under an emulated viewport for a moment, and the user sees
          // the whole page shrink or jump. The crop and the shrinking happen
          // here, in Node, with the PNG and JPEG codecs Playwright ships.
          const shootRect = async (rect: any, n: number): Promise<string> => {
            const file = __mzPath.join(CMD_DIR, 'shot-' + n + '.jpg');
            const vp: any = await viewport();
            const x0 = Math.max(0, rect.x), y0 = Math.max(0, rect.y);
            const width = Math.min(rect.w, vp.w - x0), height = Math.min(rect.h, vp.h - y0);
            if (width < 2 || height < 2) throw new Error('That part of the page is not on screen.');
            const whole = x0 === 0 && y0 === 0 && width >= vp.w && height >= vp.h;
            await front();
            // Chrome answers only once it draws the tab. A window covered by other
            // windows may not be drawn though the tab says it is visible: the second
            // try brings it forward anyway. A minimized window is never drawn.
            const capture = async (): Promise<Buffer | null> => {
              const cdp = await page.context().newCDPSession(page);
              try {
                const r: any = await Promise.race([
                  cdp.send('Page.captureScreenshot', __mzImg
                    ? { format: 'png', captureBeyondViewport: false }
                    : { format: 'jpeg', quality: 60, captureBeyondViewport: false }),
                  sleep(SHOT_TIMEOUT_MS).then(() => null),
                ]);
                return r ? Buffer.from(r.data, 'base64') : null;
              } finally { await cdp.detach().catch(() => {}); }
            };
            let raw = await capture();
            if (!raw) {
              await page.bringToFront().catch(() => {});
              await sleep(300);
              raw = await capture();
            }
            if (!raw) throw new Error('Chrome did not draw the tab (is its window minimized?). No picture; use snapshot, which works without one.');
            if (!__mzImg) {
              // No codecs: only the whole screen, as Chrome gave it.
              if (!whole) throw new Error('Cropping is not available here.');
              __mzFs.writeFileSync(file, raw);
              return file;
            }
            const png = __mzImg.PNG.sync.read(raw);
            const k = png.width / vp.w;   // device pixels per CSS pixel
            const sx = Math.round(x0 * k), sy = Math.round(y0 * k);
            const sw = Math.max(1, Math.min(png.width - sx, Math.round(width * k)));
            const sh = Math.max(1, Math.min(png.height - sy, Math.round(height * k)));
            const tw = Math.min(sw, SHOT_MAX_W), th = Math.max(1, Math.round(sh * tw / sw));
            __mzFs.writeFileSync(file, __mzImg.jpegjs.encode({ data: shrink(png.data, png.width, sx, sy, sw, sh, tw, th), width: tw, height: th }, 60).data);
            return file;
          };
          // The sw × sh block at (sx, sy) of an RGBA image `stride` pixels wide,
          // averaged down to tw × th (each output pixel is the mean of its source block).
          const shrink = (src: Buffer, stride: number, sx: number, sy: number, sw: number, sh: number, tw: number, th: number): Buffer => {
            const out = Buffer.alloc(tw * th * 4);
            const fx = sw / tw, fy = sh / th;
            for (let ty = 0; ty < th; ty++) {
              const ya = sy + Math.floor(ty * fy), yb = Math.max(ya + 1, sy + Math.floor((ty + 1) * fy));
              for (let tx = 0; tx < tw; tx++) {
                const xa = sx + Math.floor(tx * fx), xb = Math.max(xa + 1, sx + Math.floor((tx + 1) * fx));
                let r = 0, g = 0, b = 0, cnt = 0;
                for (let y = ya; y < yb; y++) {
                  let i = (y * stride + xa) * 4;
                  for (let x = xa; x < xb; x++, i += 4) { r += src[i]; g += src[i + 1]; b += src[i + 2]; cnt++; }
                }
                const o = (ty * tw + tx) * 4;
                out[o] = r / cnt; out[o + 1] = g / cnt; out[o + 2] = b / cnt; out[o + 3] = 255;
              }
            }
            return out;
          };
          const shoot = async (c: any, n: number): Promise<string> => {
            const vp: any = await viewport();
            if (!c.ref) return shootRect({ x: 0, y: 0, w: vp.w, h: vp.h }, n);
            const h = handleOf(c.ref);
            await act(() => h.scrollIntoViewIfNeeded({ timeout: 5_000 }));
            const box = await h.boundingBox();
            if (!box) throw new Error('That control is not on screen.');
            const pad = 32;
            const x = Math.max(0, box.x - pad), y = Math.max(0, box.y - pad);
            return shootRect({ x, y, w: box.width + 2 * pad, h: box.height + 2 * pad }, n);
          };

          // Actions watched for a drawn change (a chart redrawn on a canvas or
          // in a large SVG). Not scroll (everything moves) and not navigation
          // (the page is replaced).
          const WATCHED = ['click', 'hover', 'type', 'press', 'select', 'drag'];

          try { await front(); } catch { }
          out({ ready: true, url: page.url() });

          let next = 1;
          while (!closed) {
            if (STOP_FILE && __mzFs.existsSync(STOP_FILE)) break;
            const file = __mzPath.join(CMD_DIR, 'cmd-' + next + '.json');
            if (!__mzFs.existsSync(file)) { await sleep(80); continue; }
            const n = next++;
            let cmd: any;
            try { cmd = JSON.parse(__mzFs.readFileSync(file, 'utf8')); }
            catch (e) { out({ n, ok: false, error: 'Unreadable command: ' + msg(e) }); continue; }
            finally { try { __mzFs.unlinkSync(file); } catch { } }

            dialogNote = null;
            let frontError: string | null = null;
            try { await front(); } catch (e) { frontError = msg(e); }
            if (cmd.op === 'front') { out(frontError ? { n, ok: false, error: frontError } : { n, ok: true }); continue; }
            // navigate still goes: loading a new document is how a stuck page recovers.
            if (frontError && cmd.op !== 'navigate') { out({ n, ok: false, error: frontError }); continue; }
            if (cmd.op === 'screenshot') {
              try { out({ n, ok: true, shot: await shoot(cmd, n) }); }
              catch (e) { out({ n, ok: false, error: msg(e) }); }
              continue;
            }
            const t0 = Date.now();
            let t1 = t0;
            settled = null;
            const watch: any = WATCHED.includes(cmd.op) ? await page.evaluateHandle(WATCH.arm).catch(() => null) : null;
            try {
              const note = await run(cmd);
              // A chart the action redrew: which, and a picture of just it when that is small enough to help.
              let drawn: any = null, shot: string | null = null;
              if (watch) {
                let target: any = null;
                try { target = cmd.ref ? handleOf(cmd.ref) : null; } catch { }
                drawn = await watch.evaluate(WATCH.collect, { target, hover: cmd.op === 'hover' }).catch(() => null);
                if (drawn && drawn.shot) { try { shot = await shootRect(drawn.shot, n); } catch { } }
              }
              t1 = Date.now();
              // Off the app's sites (a link, a redirect, back): return to the last page on the app.
              let returned: string | null = null;
              if (!closed && !onApp(page.url()) && lastOnApp) {
                const away = originOf(page.url()) || page.url();
                try { await page.goto(lastOnApp, { waitUntil: 'domcontentloaded', timeout: 30_000 }); await __mzSettle(page); } catch { }
                returned = 'That led to ' + away + ', outside the app; Mazda brought the tab back.';
              }
              if (onApp(page.url())) lastOnApp = page.url();
              const snapshot = await observe();
              out({ n, ok: true, snapshot, note: [note, returned, dialogNote].filter(Boolean).join(' ') || null,
                    ms: { act: t1 - t0, look: Date.now() - t1, settle: settled },
                    drawn: drawn ? { areas: drawn.areas, why: drawn.why } : null, shot });
            } catch (e) {
              let snapshot: any = null;
              // After a failed action the page may still have changed: show it.
              if (cmd.op !== 'observe' && !closed) { try { snapshot = await observe(); } catch { } }
              out({ n, ok: false, error: msg(e), snapshot, note: dialogNote, ms: { act: (t1 > t0 ? t1 : Date.now()) - t0, look: 0, settle: settled } });
            } finally {
              if (watch) await watch.dispose().catch(() => {});
            }
          }
          out({ end: true, reason: closed ? 'tab-closed' : 'stopped' });
          // connectOverCDP: close() only disconnects; the user's Chrome stays open.
          try { await browser.close(); } catch { }

        """;
}
