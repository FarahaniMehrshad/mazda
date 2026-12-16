import { useEffect, useMemo, useRef, useState, type CSSProperties, type ReactNode } from "react";
import { useNavigate, useParams } from "react-router-dom";
import { ScreenShell, BtnPrimary, BtnGhost, Pill } from "@/shared/components/Primitives";
import { TopBar } from "@/shared/components/TopBar";
import { ApiError } from "@/shared/api/client";
import type { ProposedElementDto, RecordingDto, RecordingProposalDto } from "@/shared/api/types";
import { ProgressSteps, type PlannedStep } from "@/shared/components/ProgressSteps";
import { formatElapsed, useShowsOwnProgress } from "@/shared/components/LlmActivityBar";
import { isAutoPilot, useSignature } from "@/features/signatures/api";
import { buildRunning, useBuildProgress, useGenerateFunctions, useSignatureFunctions } from "@/features/signatures/functionsApi";
import { ModeSwitch, WizardBar } from "@/features/signatures/WizardBar";
import { useCdpStatus } from "@/features/cdp/cdpApi";
import {
  useAnalyzeAllRecordings,
  useAnalyzeRecording,
  useApplyRecording,
  useDeleteRecording,
  useRecordingEpisodes,
  useRecordings,
  useStartRecording,
  useStopRecording,
  useUpdateRecording,
  useRetryLearn,
  learnState,
} from "./api";
import { AutoLearnPanel } from "./AutoLearnPanel";

/**
 * "Learn by watching".
 *
 * For components whose source MAZDA can't analyze (third-party libraries,
 * closed bundles), the user demonstrates the UI in their attached Chrome tab
 * while MAZDA records input, DOM mutations, network and navigation. A
 * completed recording is analyzed into proposed elements + flows, reviewed
 * here, and merged into the signature. Its episodes also ground the
 * function-catalogue generator.
 */
export function LearnPage() {
  const { id } = useParams<{ id: string }>();
  const navigate = useNavigate();
  const sig = useSignature(id);
  const auto = isAutoPilot(sig.data);
  const cdp = useCdpStatus();
  const recordings = useRecordings(id, { pollWhileLearning: auto });
  const start = useStartRecording(id);
  const stop = useStopRecording(id);

  const [intent, setIntent] = useState("");
  const [originsText, setOriginsText] = useState("");
  const [captureBodies, setCaptureBodies] = useState(true);
  const [maskAll, setMaskAll] = useState(false);
  const [err, setErr] = useState<string | null>(null);
  const [reviewing, setReviewing] = useState<{ label: string; proposal: RecordingProposalDto; fresh: boolean } | null>(null);
  const [applied, setApplied] = useState<string | null>(null);
  const [mode, setMode] = useState<"watch" | "auto">("watch");

  const list = recordings.data ?? [];
  const active = list.find((r) => r.status === "Recording" || r.status === "Stopping") ?? null;
  const build = useFunctionBuild(id ?? "", list, setErr);
  // AutoPilot shows learning and building step by step on this page.
  useShowsOwnProgress(auto ? ["analyze recording", "generate catalogue", "repair catalogue"] : []);

  // Pre-fill the origin allowlist from the attached tab.
  const attachedOrigin = useMemo(() => {
    try {
      return cdp.data?.attachedUrl ? new URL(cdp.data.attachedUrl).origin : "";
    } catch {
      return "";
    }
  }, [cdp.data?.attachedUrl]);
  useEffect(() => {
    if (!originsText && attachedOrigin.startsWith("http")) setOriginsText(attachedOrigin);
  }, [attachedOrigin]); // eslint-disable-line react-hooks/exhaustive-deps

  const attached = !!cdp.data?.attachedTargetId && !cdp.data?.attachedTabMissing;

  const onStart = async () => {
    setErr(null);
    setApplied(null);
    try {
      await start.mutateAsync({
        intent: intent.trim() || undefined,
        // AutoPilot does not ask: it records the attached tab's own site.
        allowedOrigins: (auto && attachedOrigin.startsWith("http") ? attachedOrigin : originsText)
          .split(/[\s,]+/)
          .map((s) => s.trim())
          .filter(Boolean),
        captureBodies,
        maskAllInputs: maskAll,
      });
      setIntent("");
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : String(e));
    }
  };

  const onStop = async () => {
    if (!active) return;
    setErr(null);
    try {
      await stop.mutateAsync(active.id);
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : String(e));
    }
  };

  return (
    <ScreenShell>
      <TopBar crumb={`${sig.data?.name ?? "…"} · learn`} />
      <div className="mz-scroll" style={{ flex: 1, overflow: "auto" }}>
        <div style={{ padding: "32px 40px 80px", maxWidth: 1280, margin: "0 auto" }}>
          {auto ? (
            <div style={{ marginBottom: 28 }}>
              <WizardBar sig={sig.data} step={0} />
            </div>
          ) : (
            sig.data && (
              <div style={{ display: "flex", justifyContent: "flex-end", marginBottom: 16 }}>
                <ModeSwitch sig={sig.data} step={0} />
              </div>
            )
          )}
          <div style={{ display: "flex", justifyContent: "space-between", alignItems: "flex-end", gap: 24 }}>
            <div>
              <div className="mz-eyebrow">{mode === "watch" ? "LEARN BY WATCHING" : "LEARN AUTOMATICALLY"}</div>
              <div style={{ fontSize: 22, fontWeight: 500, marginTop: 6 }}>
                {sig.data?.name ?? "…"} — {mode === "watch" ? "show MAZDA how it works" : "let MAZDA try it out"}
              </div>
              <div style={{ fontSize: 13, color: "var(--text-3)", marginTop: 6, maxWidth: 760, lineHeight: 1.5 }}>
                {auto
                  ? mode === "watch"
                    ? "Open your app in Chrome, start a recording, and do a task the way you normally would. Mazda " +
                      "learns from each recording as soon as it ends. Record a few tasks, then build the functions."
                    : "Mazda tries your app by itself for the minutes you choose and learns from what it does. " +
                      "When it is done, build the functions."
                  : mode === "watch"
                  ? "Start a recording, then use the component in your attached Chrome tab the way a user would: open " +
                    "dropdowns, fill fields, submit, drag. MAZDA records what you did and how the page reacted, then " +
                    "proposes elements and flows from what it saw. Use this for third-party components whose source " +
                    "MAZDA can't read."
                  : "Claude Code or Codex explores your attached tab for the minutes you pick, one section of the app at a " +
                    "time. MAZDA records each section on its own, just as it would record you, and analyzes it as " +
                    "it goes."}
              </div>
            </div>
            {auto ? (
              <BuildFunctionsButtons build={build} />
            ) : (
              <div style={{ display: "flex", gap: 10 }}>
                <BtnGhost onClick={() => navigate(`/signatures/${id}`)}>Elements</BtnGhost>
                <BtnGhost onClick={() => navigate(`/signatures/${id}/functions`)}>Functions →</BtnGhost>
              </div>
            )}
          </div>
          {auto && <BuildFunctionsPanel build={build} />}

          <div style={{ display: "flex", gap: 4, marginTop: 20, borderBottom: "1px solid var(--glass-stroke-2)" }}>
            {(
              [
                ["watch", "Watch me"],
                ["auto", "Learn automatically"],
              ] as const
            ).map(([m, label]) => (
              <button
                key={m}
                type="button"
                onClick={() => setMode(m)}
                style={{
                  background: "none",
                  border: "none",
                  borderBottom: `2px solid ${mode === m ? "var(--orange-100)" : "transparent"}`,
                  color: mode === m ? "var(--text-1)" : "var(--text-3)",
                  padding: "8px 14px",
                  fontSize: 13,
                  cursor: "pointer",
                  marginBottom: -1,
                }}
              >
                {label}
              </button>
            ))}
          </div>

          {err && (
            <div style={{ marginTop: 16 }}>
              <Pill tone="err">{err}</Pill>
            </div>
          )}
          {applied && !auto && (
            <div className="mz-glass" style={{ marginTop: 16, padding: 14, fontSize: 13, display: "flex", gap: 12, alignItems: "center" }}>
              <Pill tone="ok">applied</Pill>
              <span style={{ flex: 1 }}>{applied}</span>
              <BtnPrimary onClick={() => navigate(`/signatures/${id}/functions`)}>Go to functions</BtnPrimary>
            </div>
          )}

          {mode === "auto" && (
            <div style={{ marginTop: 24 }}>
              <AutoLearnPanel
                sigId={id!}
                attached={attached && !active}
                attachedOrigin={attachedOrigin.startsWith("http") ? attachedOrigin : ""}
                plain={auto}
                onApplied={(msg) => {
                  setApplied(msg);
                  recordings.refetch();
                }}
              />
            </div>
          )}

          {mode === "watch" && (
          <div style={{ display: "grid", gridTemplateColumns: "340px 1fr", gap: 24, marginTop: 24, alignItems: "start" }}>
            {/* ── Control ── */}
            <div className="mz-glass" style={{ padding: 18, display: "flex", flexDirection: "column", gap: 14 }}>
              <div className="mz-eyebrow">BROWSER</div>
              {cdp.data?.available === false ? (
                <Pill tone="err">Chrome not reachable: {cdp.data.reason}</Pill>
              ) : attached ? (
                <div style={{ fontSize: 12, lineHeight: 1.5 }}>
                  <div style={{ color: "var(--text-2)" }}>{cdp.data?.attachedTitle || "Attached tab"}</div>
                  {!auto && (
                    <div style={{ fontFamily: "var(--f-mono)", fontSize: 11, color: "var(--text-4)", wordBreak: "break-all" }}>
                      {cdp.data?.attachedUrl}
                    </div>
                  )}
                </div>
              ) : (
                <Pill tone="warn">Attach a tab from the browser chip in the top bar first.</Pill>
              )}

              {!active ? (
                <>
                  <Field
                    label="What are you demonstrating? (optional)"
                    hint="Your goal in your own words. MAZDA names the recording itself after analyzing it and tells you what it understood."
                  >
                    <textarea
                      value={intent}
                      onChange={(e) => setIntent(e.target.value)}
                      placeholder={'e.g. "archive a task — not delete it"'}
                      rows={3}
                      style={{ ...inputStyle, fontFamily: "var(--f-sans)", resize: "vertical" }}
                    />
                  </Field>
                  {!auto && (
                    <>
                      <Field label="Allowed origins" hint="Only these origins are recorded (space or comma separated).">
                        <input value={originsText} onChange={(e) => setOriginsText(e.target.value)} style={inputStyle} />
                      </Field>
                      <Toggle checked={captureBodies} onChange={setCaptureBodies}>
                        Capture request/response bodies (truncated, secrets redacted)
                      </Toggle>
                    </>
                  )}
                  <Toggle checked={maskAll} onChange={setMaskAll}>
                    {auto
                      ? "Hide everything I type from Mazda (passwords are always hidden)"
                      : "Mask every typed value, including rich-text editors and request bodies (passwords are always masked)"}
                  </Toggle>
                  <BtnPrimary onClick={onStart} disabled={!attached || start.isPending}>
                    {start.isPending ? "Attaching…" : "● Start recording"}
                  </BtnPrimary>
                  {!auto && (
                    <div style={{ fontSize: 11, color: "var(--text-4)", lineHeight: 1.5 }}>
                      Don't run tests or functions against this tab while recording — their clicks would be recorded too.
                    </div>
                  )}
                  <div style={{ fontSize: 11, color: "var(--text-3)", lineHeight: 1.5, borderTop: "1px solid var(--glass-stroke-2)", paddingTop: 10 }}>
                    <b style={{ color: "var(--text-2)" }}>Tip:</b> when you choose from a menu, hover over a few other
                    options first. It helps Mazda learn which choice you made.
                  </div>
                </>
              ) : (
                <ActiveControl rec={active} onStop={onStop} stopping={stop.isPending || active.status === "Stopping"} />
              )}
            </div>

            {/* ── Live feed / episodes ── */}
            <div style={{ display: "flex", flexDirection: "column", gap: 24, minWidth: 0 }}>
              {active && (
                <RecordingFeed
                  key={active.id}
                  recordingId={active.id}
                  plain={auto}
                  onEnd={() => {
                    // Give the host a beat to persist the terminal state.
                    setTimeout(() => recordings.refetch(), 300);
                  }}
                />
              )}

              {auto ? (
                <PlainRecordingList sigId={id!} list={list} loading={recordings.isLoading} onError={setErr} />
              ) : (
                <RecordingList
                  sigId={id!}
                  list={list}
                  loading={recordings.isLoading}
                  onReview={(label, proposal, fresh) => setReviewing({ label, proposal, fresh })}
                  onError={setErr}
                />
              )}
            </div>
          </div>
          )}
        </div>
      </div>

      {reviewing && (
        <ProposalReview
          sigId={id!}
          label={reviewing.label}
          fresh={reviewing.fresh}
          proposal={reviewing.proposal}
          onClose={() => setReviewing(null)}
          onApplied={(msg) => {
            setReviewing(null);
            setApplied(msg);
          }}
        />
      )}
    </ScreenShell>
  );
}

// ── Active session control ─────────────────────────────────────────

function ActiveControl({ rec, onStop, stopping }: { rec: RecordingDto; onStop: () => void; stopping: boolean }) {
  const [now, setNow] = useState(Date.now());
  useEffect(() => {
    const t = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(t);
  }, []);
  const secs = Math.max(0, Math.floor((now - new Date(rec.startedAt).getTime()) / 1000));
  const mm = String(Math.floor(secs / 60)).padStart(2, "0");
  const ss = String(secs % 60).padStart(2, "0");
  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 12 }}>
      <div style={{ display: "flex", alignItems: "center", gap: 10 }}>
        <span
          style={{
            width: 10,
            height: 10,
            borderRadius: 99,
            background: stopping ? "var(--text-4)" : "#e85c4a",
            boxShadow: stopping ? "none" : "0 0 10px #e85c4a",
          }}
        />
        <span style={{ fontFamily: "var(--f-mono)", fontSize: 20 }}>
          {mm}:{ss}
        </span>
        <Pill tone={stopping ? "neutral" : "err"}>{stopping ? "stopping…" : "recording"}</Pill>
      </div>
      {rec.intent && <div style={{ fontSize: 12, color: "var(--text-3)", whiteSpace: "pre-wrap" }}>{rec.intent}</div>}
      <div style={{ fontSize: 11, color: "var(--text-4)", fontFamily: "var(--f-mono)" }}>
        {rec.allowedOrigins.join(", ")}
      </div>
      <BtnPrimary onClick={onStop} disabled={stopping}>
        {stopping ? "Finishing…" : "■ Stop recording"}
      </BtnPrimary>
    </div>
  );
}

// ── Live feed ──────────────────────────────────────────────────────

interface RecEvent {
  seq: number;
  t: number;
  kind: string;
  actionId: string | null;
  data: any; // eslint-disable-line @typescript-eslint/no-explicit-any
  url?: string;
}

interface FeedRow {
  key: string;
  t: number;
  kind: "action" | "nav" | "warn" | "info";
  title: string;
  value?: string;
  masked?: boolean;
  effects: string[];
  network: string[];
}

function parseRecEvent(line: string): RecEvent | null {
  const idx = line.indexOf("__MZ_REC__ ");
  if (idx < 0) return null;
  try {
    return JSON.parse(line.slice(idx + "__MZ_REC__ ".length)) as RecEvent;
  } catch {
    return null;
  }
}

function targetLabel(t: any): string { // eslint-disable-line @typescript-eslint/no-explicit-any
  if (!t) return "page";
  const who = t.role ?? t.tag ?? "element";
  if (t.name) return `${who} "${t.name}"`;
  if (t.text) return `${who} "${t.text}"`;
  const best = (t.candidates ?? []).find((c: any) => c.count === 1)?.selector ?? t.candidates?.[0]?.selector; // eslint-disable-line @typescript-eslint/no-explicit-any
  return best ? `${who} ${best}` : who;
}

function summarizeEffects(d: any): string[] { // eslint-disable-line @typescript-eslint/no-explicit-any
  const out: string[] = [];
  for (const a of d?.appeared ?? []) out.push(`+ ${targetLabel(a)}${a.floating ? " (floating)" : ""}`);
  if (d?.disappeared?.length) out.push(`− ${d.disappeared.length} removed`);
  for (const c of d?.changed ?? []) {
    if (c.attr === "class") {
      const parts = [...(c.added ?? []).map((x: string) => `+.${x}`), ...(c.removed ?? []).map((x: string) => `−.${x}`)];
      out.push(`~ class ${parts.join(" ")}`);
    } else out.push(`~ ${c.attr} ${c.from ?? "∅"} → ${c.to ?? "∅"}`);
  }
  for (const t of d?.text ?? []) out.push(`✎ "${t.from}" → "${t.to}"`);
  return out;
}

function pathOf(u: string): string {
  try {
    const x = new URL(u);
    return x.pathname + x.search;
  } catch {
    return u;
  }
}

function buildRows(events: RecEvent[]): FeedRow[] {
  const rows: FeedRow[] = [];
  const byAction = new Map<string, FeedRow>();
  const get = (id: string, t: number) => {
    let r = byAction.get(id);
    if (!r) {
      r = { key: id, t, kind: "action", title: "…", effects: [], network: [] };
      byAction.set(id, r);
      rows.push(r);
    }
    return r;
  };
  for (const e of events) {
    const d = e.data ?? {};
    switch (e.kind) {
      case "ready":
        rows.push({ key: `s${e.seq}`, t: e.t, kind: "info", title: `attached to ${pathOf(d.url ?? "")}`, effects: [], network: [] });
        break;
      case "action": {
        const r = get(e.actionId ?? `s${e.seq}`, e.t);
        const verb = d.type === "key" ? `press ${d.key}` : d.type === "hover" ? "hovered" : d.type === "unhover" ? "left" : d.type;
        r.title = d.type === "drag" ? `drag ${targetLabel(d.target)} → ${targetLabel(d.dest)}` : `${verb} ${targetLabel(d.target)}`;
        if (d.target?.revealedBy?.on === "hover") r.title += ` (needs hover on ${d.target.revealedBy.host})`;
        if (d.value !== undefined && d.value !== null) r.value = String(d.value);
        if (d.label) r.value = String(d.label);
        r.masked = !!d.masked;
        break;
      }
      case "mutations":
        if (e.actionId) get(e.actionId, e.t).effects.push(...summarizeEffects(d));
        break;
      case "network": {
        if (d.pending) {
          // Stuck request: always surface it, attributed to an action or not —
          // a page that "hangs" while recording is usually this.
          const secs = Math.round((d.ms ?? 0) / 1000);
          rows.push({
            key: `s${e.seq}`,
            t: e.t,
            kind: "warn",
            title: d.neverCompleted
              ? `⏳ ${d.method} ${pathOf(d.url ?? "")} never completed during the recording (${secs}s)`
              : `⏳ ${d.method} ${pathOf(d.url ?? "")} — no response after ${secs}s. The server or network may be down.`,
            effects: [],
            network: [],
          });
          break;
        }
        const line = `${d.method} ${pathOf(d.url ?? "")} ${d.status === 0 ? `✗ ${d.error ?? ""}` : d.status ?? ""} · ${d.ms}ms`;
        if (e.actionId) get(e.actionId, e.t).network.push(line);
        break;
      }
      case "nav":
        if (d.paused) rows.push({ key: `s${e.seq}`, t: e.t, kind: "warn", title: `left allowed origins (${d.origin}) — paused`, effects: [], network: [] });
        else if (e.actionId) get(e.actionId, e.t).effects.push(`→ ${pathOf(d.url)}`);
        else rows.push({ key: `s${e.seq}`, t: e.t, kind: "nav", title: `navigated to ${pathOf(d.url)}`, effects: [], network: [] });
        break;
      case "warn":
      case "limit":
        rows.push({ key: `s${e.seq}`, t: e.t, kind: "warn", title: d.msg ?? d.reason ?? e.kind, effects: [], network: [] });
        break;
      case "end":
        rows.push({ key: `s${e.seq}`, t: e.t, kind: "info", title: `ended (${d.reason})`, effects: [], network: [] });
        break;
    }
  }
  return rows;
}

/** `plain` (AutoPilot) shows only what the user did, without page changes, requests or the recorder log. */
export function RecordingFeed({ recordingId, onEnd, plain }: { recordingId: string; onEnd: () => void; plain?: boolean }) {
  const [events, setEvents] = useState<RecEvent[]>([]);
  const [errors, setErrors] = useState<string[]>([]);
  const bottomRef = useRef<HTMLDivElement | null>(null);

  useEffect(() => {
    // EventSource can't send Authorization; the stream is anonymous and keyed
    // by the unguessable recording id, same as run execution streams.
    const es = new EventSource(`/api/recordings/${recordingId}/stream`);
    // On a dropped connection EventSource reconnects and the server replays
    // the whole backlog; seq numbers are strictly increasing, so anything at
    // or below the last one seen is a replay.
    let lastSeq = -1;
    es.onmessage = (m) => {
      let line: string;
      try {
        line = JSON.parse(m.data);
      } catch {
        line = m.data;
      }
      const evt = parseRecEvent(line);
      if (evt) {
        if (evt.seq <= lastSeq) return;
        lastSeq = evt.seq;
        setEvents((xs) => [...xs, evt]);
      } else if (line.trim()) setErrors((xs) => (xs.includes(line) ? xs : [...xs.slice(-20), line]));
    };
    es.addEventListener("end", () => {
      es.close();
      onEnd();
    });
    es.onerror = () => {
      /* transient; the list refetch resyncs */
    };
    return () => es.close();
  }, [recordingId]); // eslint-disable-line react-hooks/exhaustive-deps

  const rows = useMemo(() => {
    const all = buildRows(events);
    return plain ? all.filter((r) => r.kind === "action" || r.kind === "warn") : all;
  }, [events, plain]);
  const actions = events.filter((e) => e.kind === "action").length;
  const requests = events.filter((e) => e.kind === "network").length;

  useEffect(() => {
    bottomRef.current?.scrollIntoView({ block: "nearest" });
  }, [rows.length]);

  return (
    <div className="mz-glass" style={{ padding: 0, overflow: "hidden" }}>
      <div
        style={{
          padding: "12px 16px",
          borderBottom: "1px solid var(--glass-stroke)",
          display: "flex",
          gap: 10,
          alignItems: "center",
        }}
      >
        <div className="mz-eyebrow" style={{ flex: 1 }}>{plain ? "RECORDING — WHAT YOU DID" : "LIVE"}</div>
        <Pill>{actions} actions</Pill>
        {!plain && <Pill>{requests} requests</Pill>}
        {!plain && <Pill>{events.length} events</Pill>}
      </div>
      <div className="mz-scroll" style={{ maxHeight: 460, overflow: "auto", padding: "6px 0" }}>
        {rows.length === 0 && (
          <div style={{ padding: 18, fontSize: 12, color: "var(--text-4)" }}>
            {plain
              ? "Getting ready… then use your app the way you normally would."
              : 'Attaching to the tab… once it says "attached", interact with the page.'}
          </div>
        )}
        {rows.map((r) => (
          <div key={r.key} style={{ padding: "8px 16px", borderBottom: "1px solid var(--glass-stroke)" }}>
            <div style={{ display: "flex", gap: 10, alignItems: "baseline" }}>
              <span style={{ fontFamily: "var(--f-mono)", fontSize: 10, color: "var(--text-4)", width: 48 }}>
                {(r.t / 1000).toFixed(1)}s
              </span>
              <span
                style={{
                  fontSize: 12.5,
                  color: r.kind === "warn" ? "#f1d18a" : r.kind === "action" ? "var(--text-1)" : "var(--text-3)",
                }}
              >
                {r.title}
              </span>
              {r.value !== undefined && (
                <span style={{ fontFamily: "var(--f-mono)", fontSize: 11.5, color: "var(--orange-100)" }}>
                  {r.masked ? "🔒 masked" : `"${r.value}"`}
                </span>
              )}
            </div>
            {!plain && (r.effects.length > 0 || r.network.length > 0) && (
              <div style={{ marginLeft: 58, marginTop: 4, display: "flex", flexDirection: "column", gap: 2 }}>
                {r.effects.slice(0, 6).map((x, i) => (
                  <span key={i} style={{ fontFamily: "var(--f-mono)", fontSize: 11, color: "var(--text-3)" }}>
                    {x}
                  </span>
                ))}
                {r.effects.length > 6 && (
                  <span style={{ fontSize: 11, color: "var(--text-4)" }}>+{r.effects.length - 6} more</span>
                )}
                {r.network.map((x, i) => (
                  <span key={`n${i}`} style={{ fontFamily: "var(--f-mono)", fontSize: 11, color: "#a8cce6" }}>
                    ⇄ {x}
                  </span>
                ))}
              </div>
            )}
          </div>
        ))}
        <div ref={bottomRef} />
      </div>
      {!plain && errors.length > 0 && (
        <details style={{ padding: "8px 16px", borderTop: "1px solid var(--glass-stroke)" }}>
          <summary style={{ cursor: "pointer", fontSize: 11, color: "var(--err)" }}>recorder log ({errors.length})</summary>
          <pre style={{ fontSize: 11, whiteSpace: "pre-wrap", color: "var(--text-3)" }}>{errors.join("\n")}</pre>
        </details>
      )}
    </div>
  );
}

// ── Recordings list ────────────────────────────────────────────────

function RecordingList({
  sigId,
  list,
  loading,
  onReview,
  onError,
}: {
  sigId: string;
  list: RecordingDto[];
  loading: boolean;
  onReview: (label: string, proposal: RecordingProposalDto, fresh: boolean) => void;
  onError: (msg: string) => void;
}) {
  const analyze = useAnalyzeRecording(sigId);
  const analyzeAll = useAnalyzeAllRecordings(sigId);
  const [fresh, setFresh] = useState(true);
  const completed = list.filter((r) => r.status === "Completed" && r.actionCount > 0);

  const onAnalyzeAll = async () => {
    setAnalyzingId("all");
    try {
      const proposal = await analyzeAll.mutateAsync({ fresh });
      onReview(`${proposal.sessionIds.length} recordings`, proposal, fresh);
    } catch (e) {
      onError(e instanceof ApiError ? e.message : String(e));
    } finally {
      setAnalyzingId(null);
    }
  };
  const update = useUpdateRecording(sigId);
  const remove = useDeleteRecording(sigId);
  const [analyzingId, setAnalyzingId] = useState<string | null>(null);
  const [viewing, setViewing] = useState<string | null>(null);

  const onAnalyze = async (rec: RecordingDto) => {
    setAnalyzingId(rec.id);
    try {
      const proposal = await analyze.mutateAsync(rec.id);
      onReview(rec.label, proposal, false);
    } catch (e) {
      onError(e instanceof ApiError ? e.message : String(e));
    } finally {
      setAnalyzingId(null);
    }
  };

  const onDelete = async (rec: RecordingDto) => {
    if (!confirm(`Delete recording "${rec.label}"? Its events are deleted too.`)) return;
    try {
      await remove.mutateAsync(rec.id);
    } catch (e) {
      onError(e instanceof ApiError ? e.message : String(e));
    }
  };

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 10 }}>
      <div style={{ display: "flex", alignItems: "center", gap: 12, flexWrap: "wrap" }}>
        <div className="mz-eyebrow" style={{ flex: 1 }}>RECORDINGS · {list.length}</div>
        {completed.length > 1 && (
          <>
            <Toggle checked={fresh} onChange={setFresh}>
              Rebuild learned elements from scratch
            </Toggle>
            <BtnPrimary onClick={onAnalyzeAll} disabled={analyzingId !== null}>
              {analyzingId === "all" ? "Analyzing all…" : `Analyze all ${completed.length} together`}
            </BtnPrimary>
          </>
        )}
      </div>
      {loading && <div style={{ color: "var(--text-3)", fontSize: 12 }}>Loading…</div>}
      {!loading && list.length === 0 && (
        <div
          style={{
            padding: 20,
            border: "1px dashed var(--glass-stroke-2)",
            borderRadius: 12,
            fontSize: 12.5,
            color: "var(--text-3)",
          }}
        >
          No recordings yet. Start one and demonstrate a task or two — a few minutes is plenty.
        </div>
      )}
      {list.map((r) => (
        <div key={r.id} className="mz-glass" style={{ padding: 14 }}>
          <div style={{ display: "flex", gap: 10, alignItems: "center", flexWrap: "wrap" }}>
            <span style={{ fontSize: 13.5, flex: 1, minWidth: 200 }} title={r.labelIsAuto ? "Named by MAZDA" : undefined}>
              {r.label}
            </span>
            <Pill tone={r.status === "Completed" ? "ok" : r.status === "Failed" ? "err" : "warn"}>{r.status}</Pill>
            <Pill>{r.actionCount} actions</Pill>
            <Pill>{duration(r)}</Pill>
            {r.autoLearnSectionId && <Pill tone="info">auto</Pill>}
            {r.appliedAt && <Pill tone="orange">applied</Pill>}
          </div>
          {r.error && (
            <div style={{ marginTop: 8, fontSize: 11.5, color: r.status === "Failed" ? "#f0a89e" : "var(--text-3)", whiteSpace: "pre-wrap" }}>
              {r.error}
            </div>
          )}
          <LengthNote rec={r} plain={false} />
          {r.status === "Completed" && (
            <IntentAndUnderstanding
              rec={r}
              saving={update.isPending}
              onSave={(text) => update.mutateAsync({ id: r.id, body: { intent: text } })}
            />
          )}
          {r.status === "Completed" && (
            <div style={{ marginTop: 12, display: "flex", gap: 10, alignItems: "center", flexWrap: "wrap" }}>
              <BtnPrimary onClick={() => onAnalyze(r)} disabled={analyzingId !== null || r.actionCount === 0}>
                {analyzingId === r.id ? "Analyzing…" : r.hasProposal ? "Re-analyze" : "Analyze"}
              </BtnPrimary>
              <BtnGhost onClick={() => setViewing(viewing === r.id ? null : r.id)}>
                {viewing === r.id ? "Hide episodes" : "Episodes"}
              </BtnGhost>
              <Toggle
                checked={r.useForGrounding}
                onChange={(v) => update.mutate({ id: r.id, body: { useForGrounding: v } })}
              >
                Use when generating functions
              </Toggle>
              <span style={{ flex: 1 }} />
              <BtnGhost onClick={() => onDelete(r)}>Delete</BtnGhost>
            </div>
          )}
          {r.status === "Failed" && (
            <div style={{ marginTop: 10, display: "flex", justifyContent: "flex-end" }}>
              <BtnGhost onClick={() => onDelete(r)}>Delete</BtnGhost>
            </div>
          )}
          {viewing === r.id && <EpisodesView id={r.id} />}
        </div>
      ))}
    </div>
  );
}

// ── AutoPilot: the recordings, in plain words ──────────────────────

const LEARN_PILL: Record<ReturnType<typeof learnState>, { tone: "ok" | "warn" | "err" | "neutral" | "info"; text: string }> = {
  recording: { tone: "warn", text: "Recording…" },
  learning: { tone: "info", text: "Learning…" },
  waiting: { tone: "neutral", text: "Not learned yet" },
  learned: { tone: "ok", text: "Learned" },
  failed: { tone: "err", text: "Couldn't learn" },
  empty: { tone: "neutral", text: "Nothing to learn from" },
  unfinished: { tone: "neutral", text: "Not used" },
};

/**
 * AutoPilot's list: each recording with where learning from it stands. No
 * analyze / review / apply: that happens by itself as soon as it ends.
 */
function PlainRecordingList({
  sigId,
  list,
  loading,
  onError,
}: {
  sigId: string;
  list: RecordingDto[];
  loading: boolean;
  onError: (msg: string) => void;
}) {
  const remove = useDeleteRecording(sigId);
  const retry = useRetryLearn(sigId);
  // The recordings a "learn automatically" run made are its own business.
  const mine = list.filter((r) => !r.autoLearnSectionId);

  const onDelete = async (rec: RecordingDto) => {
    if (!confirm(`Delete the recording "${rec.label}"? What Mazda already learned from it stays.`)) return;
    try {
      await remove.mutateAsync(rec.id);
    } catch (e) {
      onError(e instanceof ApiError ? e.message : String(e));
    }
  };

  const onRetry = async (rec: RecordingDto) => {
    try {
      await retry.mutateAsync(rec.id);
    } catch (e) {
      onError(e instanceof ApiError ? e.message : String(e));
    }
  };

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 10 }}>
      <div className="mz-eyebrow">YOUR RECORDINGS · {mine.length}</div>
      {loading && <div style={{ color: "var(--text-3)", fontSize: 12 }}>Loading…</div>}
      {!loading && mine.length === 0 && (
        <div style={{ padding: 20, border: "1px dashed var(--glass-stroke-2)", borderRadius: 12, fontSize: 12.5, color: "var(--text-3)" }}>
          No recordings yet. Start one and do a task or two in your app. A few minutes is plenty.
        </div>
      )}
      {mine.map((r) => {
        const state = learnState(r);
        const pill = LEARN_PILL[state];
        return (
          <div key={r.id} className="mz-glass" style={{ padding: 14 }}>
            <div style={{ display: "flex", gap: 10, alignItems: "center", flexWrap: "wrap" }}>
              <span style={{ fontSize: 13.5, flex: 1, minWidth: 200 }}>{r.label}</span>
              <Pill tone={pill.tone}>{pill.text}</Pill>
              <Pill>{duration(r)}</Pill>
            </div>
            {r.intent && <div style={{ marginTop: 8, fontSize: 12, color: "var(--text-3)" }}>You said: {r.intent}</div>}
            {r.understanding && (
              <div style={{ marginTop: 6, fontSize: 12, color: "var(--text-2)", lineHeight: 1.5 }}>
                Mazda understood: {r.understanding}
              </div>
            )}
            <LengthNote rec={r} plain />
            {r.learnSteps && r.learnSteps.length > 0 && (
              <div style={{ marginTop: 12 }}>
                <ProgressSteps steps={r.learnSteps} planned={LEARN_STEPS} running={state === "learning"} />
              </div>
            )}
            {state === "failed" && (
              <div style={{ marginTop: 8, fontSize: 12, color: "#f0a89e", whiteSpace: "pre-wrap" }}>{r.learnError}</div>
            )}
            {r.status === "Failed" && (
              <div style={{ marginTop: 8, fontSize: 12, color: "#f0a89e" }}>
                The recording stopped unexpectedly. Record that task again.
              </div>
            )}
            {state !== "recording" && (
              <div style={{ marginTop: 10, display: "flex", gap: 10, justifyContent: "flex-end" }}>
                {(state === "failed" || state === "waiting") && (
                  <BtnGhost onClick={() => onRetry(r)} disabled={retry.isPending}>
                    {state === "failed" ? "Try again" : "Learn now"}
                  </BtnGhost>
                )}
                {state === "learned" && r.outdated && (
                  <BtnPrimary onClick={() => onRetry(r)} disabled={retry.isPending}>
                    Learn again from all of it
                  </BtnPrimary>
                )}
                <BtnGhost onClick={() => onDelete(r)}>Delete</BtnGhost>
              </div>
            )}
          </div>
        );
      })}
    </div>
  );
}

/** The steps of learning from a recording, in order; "wait" shows only when it happened. */
const LEARN_STEPS: PlannedStep[] = [
  { key: "read", text: "Read your recording" },
  { key: "understand", text: "Understand what you did", slowAfter: 90, slowNote: "Still working: long recordings take the AI longer to read." },
  { key: "check", text: "Check it against your recording" },
  { key: "add", text: "Add it to your app" },
];

/** The steps of building functions, in order; "fix" happens only when a function breaks a rule. */
const BUILD_STEPS: PlannedStep[] = [
  { key: "gather", text: "Gather what Mazda learned" },
  { key: "write", text: "Write the functions", slowAfter: 150, slowNote: "Still working: a page with many parts takes the AI longer." },
  { key: "review", text: "Check them against Mazda's rules" },
  { key: "fix", text: "Fix any that break a rule", slowAfter: 120, slowNote: "Still working on the fixes." },
  { key: "save", text: "Save them" },
];

/**
 * What Mazda could read of a long recording. The recording itself always ran
 * to its end; past a size limit Mazda shortens steps, and only when that is
 * not enough leaves out the last ones. Recordings read the old way used only
 * their start: learning (or analyzing) again reads all of it.
 */
function LengthNote({ rec, plain }: { rec: RecordingDto; plain: boolean }) {
  if (rec.status !== "Completed") return null;
  const style = { marginTop: 8, fontSize: 12, lineHeight: 1.5 } as const;
  if (rec.outdated)
    return (
      <div style={{ ...style, color: "#f0c58e" }}>
        {plain
          ? "Mazda learned only from the start of this recording: it was too long for how Mazda used to read recordings. Your recording is complete, and Mazda can now read all of it. Press “Learn again from all of it”."
          : "Only the start of this recording was analyzed: it was too long for how episodes used to be built, and the end was dropped. The recording is complete; analyzing it again rebuilds its episodes from all of it."}
      </div>
    );
  if (rec.omittedEpisodes)
    return (
      <div style={{ ...style, color: "#f0c58e" }}>
        {plain
          ? `This recording is long, so Mazda could not read its last ${rec.omittedEpisodes} steps, even shortened. Your recording is complete. Shorter recordings, one task each, work best.`
          : `Too long to read whole: the last ${rec.omittedEpisodes} episodes were left out, even after shortening ${rec.briefEpisodes ?? 0}. The recording itself is complete; split long tasks into shorter recordings.`}
      </div>
    );
  if (rec.briefEpisodes && !plain)
    return (
      <div style={{ ...style, color: "var(--text-3)" }}>
        {rec.briefEpisodes} episodes were shortened to fit (mostly repeats); every step is still there.
      </div>
    );
  return null;
}

/**
 * AutoPilot's one step from learning to functions. Waits until every recording
 * has been learned from; once functions exist it rebuilds them, which replaces
 * them (and their validation fixes), so it asks first. Its buttons sit in the
 * page header; its steps get a full-width panel under it.
 */
function useFunctionBuild(sigId: string, recordings: RecordingDto[], onError: (msg: string) => void) {
  const navigate = useNavigate();
  const fns = useSignatureFunctions(sigId);
  const generate = useGenerateFunctions(sigId);
  const have = (fns.data?.length ?? 0) > 0;
  const busy = recordings.some((r) => {
    const s = learnState(r);
    return s === "recording" || (s === "learning" && !r.autoLearnSectionId);
  });
  const learned = recordings.some((r) => learnState(r) === "learned");
  // The build's steps: polled while it runs, kept on screen after it ends
  // (briefly on success, until the next build on failure).
  const [showSteps, setShowSteps] = useState(false);
  const [finishing, setFinishing] = useState(false);
  const progress = useBuildProgress(sigId, generate.isPending || finishing);
  // A build started before this page loaded (reload mid-build) shows too.
  const serverBuilding = buildRunning(progress.data);
  // Once seen running here, its result stays on screen too.
  useEffect(() => {
    if (serverBuilding) setShowSteps(true);
  }, [serverBuilding]);
  const running = generate.isPending || finishing || serverBuilding;
  const steps = showSteps || serverBuilding ? progress.data ?? [] : [];

  const onBuild = async () => {
    if (have && !confirm("Rebuild every function from what Mazda has learned? This replaces the current functions, including fixes validation made.")) return;
    setShowSteps(true);
    try {
      await generate.mutateAsync();
      // Let the last step and "N functions are ready" show before moving on.
      setFinishing(true);
      await progress.refetch();
      await new Promise((r) => setTimeout(r, 1800));
      navigate(`/signatures/${sigId}/functions`);
    } catch (e) {
      await progress.refetch();
      onError(e instanceof ApiError ? e.message : String(e));
    } finally {
      setFinishing(false);
    }
  };

  return {
    sigId, have, busy, learned, running, steps, onBuild,
    showPanel: showSteps || serverBuilding,
    hide: () => setShowSteps(false),
  };
}

type FunctionBuild = ReturnType<typeof useFunctionBuild>;

function BuildFunctionsButtons({ build }: { build: FunctionBuild }) {
  const navigate = useNavigate();
  const { have, busy, learned, running, onBuild, sigId } = build;
  return (
    <div style={{ display: "flex", flexDirection: "column", alignItems: "flex-end", gap: 6, flex: "0 0 auto" }}>
      <div style={{ display: "flex", gap: 10 }}>
        {have && <BtnGhost onClick={() => navigate(`/signatures/${sigId}/functions`)}>Functions →</BtnGhost>}
        {have ? (
          <BtnGhost onClick={onBuild} disabled={busy || running || !learned}>
            {running ? "Rebuilding…" : "Rebuild functions"}
          </BtnGhost>
        ) : (
          <BtnPrimary onClick={onBuild} disabled={busy || running || !learned}>
            {running ? "Building functions…" : "Build functions →"}
          </BtnPrimary>
        )}
      </div>
      <div style={{ fontSize: 11, color: "var(--text-4)" }}>
        {running
          ? "This usually takes a few minutes."
          : busy
            ? "Waiting for Mazda to finish learning…"
            : !learned
              ? "Record at least one task first."
              : ""}
      </div>
    </div>
  );
}

function BuildFunctionsPanel({ build }: { build: FunctionBuild }) {
  const { running, steps, showPanel, hide } = build;
  if (!showPanel) return null;
  const startedAt = steps[0]?.startedAt;
  const failed = steps.some((s) => s.failed);
  return (
    <div className="mz-glass mz-fade-in" style={{ marginTop: 20, padding: "16px 18px 18px" }}>
      <div style={{ display: "flex", alignItems: "center", gap: 12, marginBottom: 14 }}>
        <div className="mz-eyebrow" style={{ flex: 1 }}>
          {running ? "BUILDING FUNCTIONS" : failed ? "THE LAST BUILD STOPPED" : "FUNCTIONS BUILT"}
        </div>
        {startedAt && <TotalTime since={startedAt} until={running ? null : steps[steps.length - 1]?.endedAt ?? null} />}
        {!running && <BtnGhost onClick={hide}>Hide</BtnGhost>}
      </div>
      {steps.length === 0 ? (
        <div style={{ fontSize: 12, color: "var(--text-3)" }}>Starting…</div>
      ) : (
        <ProgressSteps steps={steps} planned={BUILD_STEPS} running={running} layout="row" />
      )}
    </div>
  );
}

/** Time since a job started, ticking while it runs. */
function TotalTime({ since, until }: { since: string; until: string | null }) {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    if (until) return;
    const t = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(t);
  }, [until]);
  const secs = ((until ? Date.parse(until) : now) - Date.parse(since)) / 1000;
  return <span style={{ fontSize: 11.5, color: "var(--text-3)", fontVariantNumeric: "tabular-nums" }}>{formatElapsed(secs)} in all</span>;
}

/**
 * The tuning loop: what the user meant (intent, editable) next to what the
 * analyzer understood. If they don't match, the user rewords the intent and
 * re-analyzes.
 */
function IntentAndUnderstanding({
  rec,
  saving,
  onSave,
}: {
  rec: RecordingDto;
  saving: boolean;
  onSave: (intent: string) => Promise<unknown>;
}) {
  const [editing, setEditing] = useState(false);
  const [draft, setDraft] = useState(rec.intent);
  useEffect(() => {
    if (!editing) setDraft(rec.intent);
  }, [rec.intent, editing]);

  return (
    <div style={{ marginTop: 10, display: "grid", gridTemplateColumns: "1fr 1fr", gap: 10 }}>
      <div style={{ padding: 10, borderRadius: 8, background: "var(--glass-1)", border: "1px solid var(--glass-stroke)" }}>
        <div style={{ display: "flex", alignItems: "center", gap: 8, marginBottom: 6 }}>
          <span className="mz-eyebrow" style={{ flex: 1 }}>YOUR INTENT</span>
          {!editing && (
            <button type="button" onClick={() => setEditing(true)} style={linkBtn}>
              {rec.intent ? "Edit" : "Add"}
            </button>
          )}
        </div>
        {editing ? (
          <>
            <textarea
              value={draft}
              onChange={(e) => setDraft(e.target.value)}
              rows={3}
              autoFocus
              placeholder="What were you demonstrating?"
              style={{ ...inputStyle, fontFamily: "var(--f-sans)", resize: "vertical" }}
            />
            <div style={{ display: "flex", gap: 8, justifyContent: "flex-end", marginTop: 6 }}>
              <button type="button" onClick={() => setEditing(false)} style={linkBtn}>Cancel</button>
              <button
                type="button"
                disabled={saving}
                onClick={async () => {
                  await onSave(draft.trim());
                  setEditing(false);
                }}
                style={{ ...linkBtn, color: "var(--orange-100)" }}
              >
                {saving ? "Saving…" : "Save"}
              </button>
            </div>
          </>
        ) : (
          <div style={{ fontSize: 12.5, color: rec.intent ? "var(--text-2)" : "var(--text-4)", whiteSpace: "pre-wrap" }}>
            {rec.intent || "Not given — MAZDA works from the recording alone."}
          </div>
        )}
      </div>
      <div style={{ padding: 10, borderRadius: 8, background: "rgba(106,168,209,0.06)", border: "1px solid rgba(106,168,209,0.25)" }}>
        <div className="mz-eyebrow" style={{ marginBottom: 6 }}>MAZDA UNDERSTOOD</div>
        <div style={{ fontSize: 12.5, color: rec.understanding ? "var(--text-2)" : "var(--text-4)", whiteSpace: "pre-wrap" }}>
          {rec.understanding || "Analyze to see what MAZDA understood from this recording."}
        </div>
        {rec.understanding && editing === false && (
          <div style={{ fontSize: 11, color: "var(--text-4)", marginTop: 6 }}>
            Not what you meant? Refine your intent and re-analyze.
          </div>
        )}
      </div>
    </div>
  );
}

const linkBtn: CSSProperties = {
  background: "none",
  border: "none",
  padding: 0,
  fontSize: 11.5,
  color: "var(--text-3)",
  cursor: "pointer",
};

function duration(r: RecordingDto): string {
  const end = r.endedAt ? new Date(r.endedAt).getTime() : Date.now();
  const s = Math.max(0, Math.round((end - new Date(r.startedAt).getTime()) / 1000));
  return s >= 60 ? `${Math.floor(s / 60)}m ${s % 60}s` : `${s}s`;
}

function EpisodesView({ id }: { id: string }) {
  const q = useRecordingEpisodes(id);
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  const doc = useMemo<any>(() => {
    try {
      return q.data?.episodesJson ? JSON.parse(q.data.episodesJson) : null;
    } catch {
      return null;
    }
  }, [q.data]);
  if (q.isLoading) return <div style={{ marginTop: 10, fontSize: 12, color: "var(--text-3)" }}>Loading…</div>;
  if (!doc) return <div style={{ marginTop: 10, fontSize: 12, color: "var(--text-3)" }}>No episodes.</div>;
  return (
    <div style={{ marginTop: 12, display: "flex", flexDirection: "column", gap: 4 }}>
      {(doc.episodes ?? []).map((ep: any) => ( // eslint-disable-line @typescript-eslint/no-explicit-any
        <div key={ep.i} style={{ fontFamily: "var(--f-mono)", fontSize: 11.5, color: "var(--text-2)" }}>
          <span style={{ color: "var(--text-4)" }}>#{ep.i} </span>
          {ep.action} {targetLabel(ep.target)}
          {ep.value !== undefined && <span style={{ color: "var(--orange-100)" }}> "{ep.value}"</span>}
          {ep.count > 1 && <span style={{ color: "var(--text-4)" }}> ×{ep.count}</span>}
          {ep.revertsOnLeave && <span style={{ color: "var(--text-4)" }}> · while hovering</span>}
          {ep.target?.revealedBy?.on === "hover" && (
            <span style={{ color: "var(--orange-100)" }}> · needs hover on {ep.target.revealedBy.hostCollection ?? ep.target.revealedBy.host}</span>
          )}
          {ep.effects?.appeared?.length > 0 && <span style={{ color: "var(--text-3)" }}> · +{ep.effects.appeared.length} appeared</span>}
          {ep.network?.length > 0 && (
            <span style={{ color: "#a8cce6" }}> · {ep.network.map((n: any) => `${n.method} ${n.path}`).join(", ")}</span> // eslint-disable-line @typescript-eslint/no-explicit-any
          )}
          {ep.urlAfter && <span style={{ color: "var(--text-3)" }}> → {ep.urlAfter}</span>}
        </div>
      ))}
      <details style={{ marginTop: 8 }}>
        <summary style={{ cursor: "pointer", fontSize: 11, color: "var(--text-3)" }}>raw episodes JSON</summary>
        <pre
          className="mz-scroll"
          style={{ fontSize: 11, maxHeight: 320, overflow: "auto", whiteSpace: "pre-wrap", color: "var(--text-3)" }}
        >
          {JSON.stringify(doc, null, 2)}
        </pre>
      </details>
    </div>
  );
}

// ── Proposal review ────────────────────────────────────────────────

export function ProposalReview({
  sigId,
  label,
  fresh,
  proposal,
  onClose,
  onApplied,
}: {
  sigId: string;
  label: string;
  fresh: boolean;
  proposal: RecordingProposalDto;
  onClose: () => void;
  onApplied: (msg: string) => void;
}) {
  const apply = useApplyRecording(sigId);
  // Controls no recording actually used start unchecked: their behaviour is a guess.
  const [accepted, setAccepted] = useState<Set<string>>(
    () => new Set(proposal.elements.filter((e) => !e.untried).map((e) => e.selector)),
  );
  const [enrich, setEnrich] = useState(true);
  const [applyFlows, setApplyFlows] = useState(true);
  const [replaceLearned, setReplaceLearned] = useState(fresh);
  const [err, setErr] = useState<string | null>(null);

  const flowCounts = useMemo(() => {
    try {
      const g = JSON.parse(proposal.flowsJson || "{}");
      return { nodes: g.nodes?.length ?? 0, edges: g.edges?.length ?? 0 };
    } catch {
      return { nodes: 0, edges: 0 };
    }
  }, [proposal.flowsJson]);

  const newOnes = proposal.elements.filter((e) => e.isNew);
  const known = proposal.elements.filter((e) => !e.isNew);

  const toggle = (sel: string) =>
    setAccepted((s) => {
      const n = new Set(s);
      if (n.has(sel)) n.delete(sel);
      else n.add(sel);
      return n;
    });

  const onApply = async () => {
    setErr(null);
    try {
      const res = await apply.mutateAsync({
        id: proposal.recordingId,
        body: { acceptedSelectors: [...accepted], enrichExisting: enrich, applyFlows, replaceLearned: fresh && replaceLearned },
      });
      const parts = [
        res.removedElements ? `${res.removedElements} previously learned element(s) replaced` : null,
        `${res.addedElements} element(s) added`,
        res.enrichedElements ? `${res.enrichedElements} enriched` : null,
        applyFlows ? `${res.addedNodes} flow states / ${res.addedEdges} transitions added` : null,
      ].filter(Boolean);
      onApplied(
        parts.join(", ") +
          (res.functionsStale
            ? ". The function catalogue predates this — regenerate it so functions use what was learned."
            : ". Generate the function catalogue next — recordings are used as grounding."),
      );
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : String(e));
    }
  };

  return (
    <div
      style={{
        position: "fixed",
        inset: 0,
        background: "rgba(0,0,0,0.6)",
        display: "flex",
        justifyContent: "center",
        alignItems: "flex-start",
        padding: "48px 16px",
        zIndex: 50,
        overflow: "auto",
      }}
      onClick={onClose}
    >
      <div
        className="mz-glass-2"
        style={{ width: "min(980px, 100%)", padding: 24, display: "flex", flexDirection: "column", gap: 16 }}
        onClick={(e) => e.stopPropagation()}
      >
        <div style={{ display: "flex", alignItems: "center", gap: 12 }}>
          <div style={{ flex: 1 }}>
            <div className="mz-eyebrow">PROPOSAL · {label}</div>
            <div style={{ fontSize: 18, marginTop: 4 }}>What MAZDA learned</div>
          </div>
          <Pill>{proposal.tokensUsed} tokens</Pill>
          <BtnGhost onClick={onClose}>Close</BtnGhost>
        </div>
        {proposal.notes && (
          <div style={{ fontSize: 12.5, color: "var(--text-3)", lineHeight: 1.5, whiteSpace: "pre-wrap" }}>{proposal.notes}</div>
        )}

        <ProposalSection title={`New elements · ${newOnes.length}`} items={newOnes} accepted={accepted} onToggle={toggle} />
        {known.length > 0 && (
          <>
            <ProposalSection
              title={`Already in the signature · ${known.length}`}
              subtitle="Applying appends what was observed to their logic notes."
              items={known}
              accepted={accepted}
              onToggle={toggle}
            />
            <Toggle checked={enrich} onChange={setEnrich}>
              Enrich existing elements with observed behaviour
            </Toggle>
          </>
        )}

        {fresh && (
          <Toggle checked={replaceLearned} onChange={setReplaceLearned}>
            Replace elements learned from earlier recordings with this set (source-derived and manual elements are kept)
          </Toggle>
        )}
        <Toggle checked={applyFlows} onChange={setApplyFlows}>
          Merge observed flows ({flowCounts.nodes} states, {flowCounts.edges} transitions) into the user-flow graph
        </Toggle>

        {err && <Pill tone="err">{err}</Pill>}
        <div style={{ display: "flex", justifyContent: "flex-end", gap: 10 }}>
          <BtnGhost onClick={() => setAccepted(new Set())}>Select none</BtnGhost>
          <BtnPrimary onClick={onApply} disabled={apply.isPending || (accepted.size === 0 && !applyFlows)}>
            {apply.isPending ? "Applying…" : `Apply to signature (${accepted.size})`}
          </BtnPrimary>
        </div>
      </div>
    </div>
  );
}

function ProposalSection({
  title,
  subtitle,
  items,
  accepted,
  onToggle,
}: {
  title: string;
  subtitle?: string;
  items: ProposedElementDto[];
  accepted: Set<string>;
  onToggle: (sel: string) => void;
}) {
  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 6 }}>
      <div className="mz-eyebrow">{title}</div>
      {subtitle && <div style={{ fontSize: 11.5, color: "var(--text-4)" }}>{subtitle}</div>}
      <div className="mz-glass" style={{ padding: 0, overflow: "hidden" }}>
        {items.length === 0 && <div style={{ padding: 14, fontSize: 12, color: "var(--text-4)" }}>None.</div>}
        {items.map((e) => (
          <label
            key={e.selector}
            style={{
              display: "grid",
              gridTemplateColumns: "20px 1fr auto",
              gap: 12,
              padding: "12px 16px",
              borderBottom: "1px solid var(--glass-stroke)",
              cursor: "pointer",
            }}
          >
            <input type="checkbox" checked={accepted.has(e.selector)} onChange={() => onToggle(e.selector)} />
            <div style={{ minWidth: 0 }}>
              <div style={{ fontFamily: "var(--f-mono)", fontSize: 12.5, color: "var(--orange-100)", wordBreak: "break-all" }}>
                {e.selector}
              </div>
              {e.matchesExisting && e.matchesExisting !== e.selector && (
                <div style={{ fontFamily: "var(--f-mono)", fontSize: 10.5, color: "var(--text-4)" }}>
                  same as {e.matchesExisting}
                </div>
              )}
              <div style={{ fontSize: 12, color: "var(--text-2)", marginTop: 2 }}>{e.description}</div>
              {e.logic && (
                <div style={{ fontSize: 11, color: "var(--text-4)", marginTop: 4, whiteSpace: "pre-wrap" }}>{e.logic}</div>
              )}
              {e.evidence.length > 0 && (
                <div style={{ fontSize: 10.5, color: "var(--text-4)", marginTop: 4, fontFamily: "var(--f-mono)" }}>
                  seen in episodes {e.evidence.map((i) => `#${i}`).join(" ")}
                </div>
              )}
            </div>
            <div style={{ display: "flex", gap: 6, alignItems: "flex-start" }}>
              <Pill tone={e.category === "informational" ? "info" : "orange"}>{e.category}</Pill>
              <Pill>{e.elementType}</Pill>
              {e.untried && <Pill tone="warn">never used in a recording</Pill>}
            </div>
          </label>
        ))}
      </div>
    </div>
  );
}

// ── Small form bits ────────────────────────────────────────────────

export const inputStyle: CSSProperties = {
  width: "100%",
  boxSizing: "border-box",
  padding: "8px 10px",
  borderRadius: 8,
  border: "1px solid var(--glass-stroke-2)",
  background: "var(--glass-1)",
  color: "var(--text-1)",
  fontSize: 12.5,
  fontFamily: "var(--f-mono)",
};

export function Field({ label, hint, children }: { label: string; hint?: string; children: ReactNode }) {
  return (
    <label style={{ display: "flex", flexDirection: "column", gap: 6 }}>
      <span style={{ fontSize: 11, color: "var(--text-3)" }}>{label}</span>
      {children}
      {hint && <span style={{ fontSize: 10.5, color: "var(--text-4)" }}>{hint}</span>}
    </label>
  );
}

export function Toggle({
  checked,
  onChange,
  children,
}: {
  checked: boolean;
  onChange: (v: boolean) => void;
  children: ReactNode;
}) {
  return (
    <label style={{ display: "flex", gap: 8, alignItems: "flex-start", fontSize: 12, color: "var(--text-2)", cursor: "pointer" }}>
      <input type="checkbox" checked={checked} onChange={(e) => onChange(e.target.checked)} style={{ marginTop: 2 }} />
      <span>{children}</span>
    </label>
  );
}
