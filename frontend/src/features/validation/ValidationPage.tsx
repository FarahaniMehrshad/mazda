import { useEffect, useMemo, useState, type CSSProperties } from "react";
import { useNavigate, useParams } from "react-router-dom";
import { DiffEditor } from "@monaco-editor/react";
import { ScreenShell, BtnPrimary, BtnGhost, Pill } from "@/shared/components/Primitives";
import { TopBar } from "@/shared/components/TopBar";
import { Select } from "@/shared/components/Select";
import { ApiError } from "@/shared/api/client";
import type {
  FunctionValidationDto,
  FunctionVerdict,
  SignatureFunctionDto,
  ValidationRunDto,
} from "@/shared/api/types";
import { isAutoPilot, useSignature } from "@/features/signatures/api";
import { WizardBar } from "@/features/signatures/WizardBar";
import { humanName } from "@/features/signatures/FunctionsPage";
import { useSignatureFunctions } from "@/features/signatures/functionsApi";
import { useCdpStatus } from "@/features/cdp/cdpApi";
import { Field, Toggle, inputStyle } from "@/features/recordings/LearnPage";
import { fmtUsd } from "@/features/usage/api";
import { formatElapsed } from "@/shared/components/LlmActivityBar";
import { emptyProgress, foldProgress, REQUIRED_PASSES, type PlainProgress, type StepTone } from "./plainProgress";
import {
  useRefreshValidations,
  useRevertValidationFix,
  useStartValidation,
  useStopValidation,
  useValidations,
} from "./api";

/**
 * Step 7 of the wizard — Validate.
 *
 * An agent (Claude Code or Codex, as chosen in Settings) takes the functions
 * one at a time: it gets the page ready, runs the function on it, checks what
 * it did (an action's effect, a state function's value), and fixes the body
 * when it did not do its job. "Works" and "fixed" need two passing runs of the
 * final body, with different arguments when the function takes any. A fix is
 * saved right away and can be undone here.
 */
export function ValidationPage() {
  const { id } = useParams<{ id: string }>();
  const navigate = useNavigate();
  const sig = useSignature(id);
  const fns = useSignatureFunctions(id);
  const runs = useValidations(id);
  const cdp = useCdpStatus();
  const auto = isAutoPilot(sig.data);

  const list = runs.data ?? [];
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [creating, setCreating] = useState(false);
  const run = creating ? null : (list.find((r) => r.id === selectedId) ?? list[0] ?? null);
  const anyLive = list.some((r) => r.live);

  const attachedOrigin = useMemo(() => {
    try {
      return cdp.data?.attachedUrl ? new URL(cdp.data.attachedUrl).origin : "";
    } catch {
      return "";
    }
  }, [cdp.data?.attachedUrl]);
  const attached = !!cdp.data?.attachedTargetId && !cdp.data?.attachedTabMissing;

  return (
    <ScreenShell>
      <TopBar />
      <div className="mz-scroll" style={{ flex: 1, overflow: "auto" }}>
        <div style={{ padding: "40px 48px 80px", maxWidth: 1200, margin: "0 auto" }}>
          <WizardBar sig={sig.data} step={7} />

          <div style={{ marginTop: 32, display: "flex", justifyContent: "space-between", alignItems: "flex-end", gap: 20 }}>
            <div>
              <div style={{ fontSize: 11, fontFamily: "var(--f-mono)", color: "var(--text-3)", letterSpacing: "0.05em" }}>
                {auto ? "VALIDATE" : "STEP 07 · VALIDATE"}
              </div>
              <div style={{ fontSize: 22, fontWeight: 500, marginTop: 6 }}>
                {auto ? `Check that each function works on ${sig.data?.name ?? "…"}` : `${sig.data?.name ?? "…"}: check each function on the page`}
              </div>
              <div style={{ fontSize: 13, color: "var(--text-3)", marginTop: 6, maxWidth: 720, lineHeight: 1.55 }}>
                {auto
                  ? "Mazda tries every function on your app and checks that it really did its job. When one does not work, " +
                    "Mazda fixes it and tries again. You can undo any fix."
                  : null}
                {!auto && <>An agent runs every function on its own in your attached tab and checks that it really did its job. When it
                did not, the agent fixes the body and runs it again. A function counts as working only after two passing runs
                of its final body, with different arguments when it takes any.</>}
              </div>
            </div>
            <div style={{ display: "flex", gap: 10 }}>
              <BtnGhost onClick={() => navigate(`/signatures/${id}/functions`)}>← Functions</BtnGhost>
              <BtnPrimary onClick={() => navigate(`/signatures/${id}/run`)}>Continue to Run →</BtnPrimary>
            </div>
          </div>

          {list.length > 0 && (
            <div style={{ marginTop: 28, display: "flex", gap: 10, alignItems: "center", flexWrap: "wrap" }}>
              <div className="mz-eyebrow">RUN</div>
              <div style={{ minWidth: 380 }}>
                <Select
                  value={run?.id ?? ""}
                  placeholder="New validation"
                  ariaLabel="Validation run"
                  options={list.map((r) => ({
                    value: r.id,
                    label: `${new Date(r.createdAt).toLocaleString()} · ${r.status} · ${summaryLine(r.functions)}`,
                  }))}
                  onChange={(v) => {
                    setCreating(false);
                    setSelectedId(v);
                  }}
                />
              </div>
              {!creating && (
                <BtnGhost onClick={() => setCreating(true)} disabled={anyLive}>
                  + New validation
                </BtnGhost>
              )}
            </div>
          )}

          <div style={{ marginTop: 20 }}>
            {runs.isLoading || fns.isLoading ? (
              <div style={{ fontSize: 12, color: "var(--text-3)" }}>Loading…</div>
            ) : !run ? (
              <SetupCard
                sigId={id!}
                functions={fns.data ?? []}
                attached={attached}
                attachedOrigin={attachedOrigin.startsWith("http") ? attachedOrigin : ""}
                plain={auto}
                onStarted={(r) => {
                  setCreating(false);
                  setSelectedId(r.id);
                }}
                onCancel={list.length > 0 ? () => setCreating(false) : undefined}
              />
            ) : (
              <RunView key={run.id} sigId={id!} run={run} plain={auto} />
            )}
          </div>
        </div>
      </div>
    </ScreenShell>
  );
}

// ── Setup ─────────────────────────────────────────────────────────────

// Mirrors ValidationRun.MaxHint on the server.
const MAX_HINT = 4000;

function SetupCard({
  sigId,
  functions,
  attached,
  attachedOrigin,
  onStarted,
  onCancel,
  plain,
}: {
  sigId: string;
  functions: SignatureFunctionDto[];
  attached: boolean;
  attachedOrigin: string;
  onStarted: (run: ValidationRunDto) => void;
  onCancel?: () => void;
  plain?: boolean;
}) {
  const start = useStartValidation(sigId);
  const ordered = useMemo(
    () =>
      functions
        .slice()
        .sort((a, b) => (a.kind === b.kind ? a.order - b.order : a.kind === "state" ? -1 : 1)),
    [functions],
  );
  const [chosen, setChosen] = useState<Set<string>>(() => new Set(functions.map((f) => f.id)));
  const [accepted, setAccepted] = useState(false);
  const [hint, setHint] = useState("");
  const [origins, setOrigins] = useState(attachedOrigin);
  const [err, setErr] = useState<string | null>(null);
  useEffect(() => {
    if (!origins && attachedOrigin) setOrigins(attachedOrigin);
  }, [attachedOrigin]); // eslint-disable-line react-hooks/exhaustive-deps
  useEffect(() => {
    // Functions loaded after the first render: choose them all.
    if (chosen.size === 0 && functions.length > 0) setChosen(new Set(functions.map((f) => f.id)));
  }, [functions]); // eslint-disable-line react-hooks/exhaustive-deps

  const toggle = (fid: string) =>
    setChosen((s) => {
      const n = new Set(s);
      if (n.has(fid)) n.delete(fid);
      else n.add(fid);
      return n;
    });

  const onStart = async () => {
    setErr(null);
    try {
      const all = chosen.size === functions.length;
      const r = await start.mutateAsync({
        functionIds: all ? undefined : [...chosen],
        hint: hint.trim() || undefined,
        acceptRisk: accepted,
        // AutoPilot hides the field: use the attached tab's site as it is now, not as it was when the page opened.
        allowedOrigins: (plain && attachedOrigin ? attachedOrigin : origins)
          .split(/[\s,]+/)
          .map((s) => s.trim())
          .filter(Boolean),
      });
      onStarted(r);
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : String(e));
    }
  };

  if (functions.length === 0)
    return (
      <div style={{ padding: 24, border: "1px dashed var(--glass-stroke-2)", borderRadius: 12, color: "var(--text-3)", fontSize: 13 }}>
        {plain
          ? "There are no functions yet. Build them on the Learn step first."
          : "This signature has no functions yet. Generate the catalogue on the Functions step first."}
      </div>
    );

  return (
    <div className="mz-glass" style={{ padding: 20, display: "flex", flexDirection: "column", gap: 16, maxWidth: 820 }}>
      <div className="mz-eyebrow">VALIDATE FUNCTIONS</div>
      <div style={{ fontSize: 13, color: "var(--text-3)", lineHeight: 1.55 }}>
        {plain
          ? "Open your app in the attached Chrome tab, signed in. Each function takes a few minutes."
          : "Open the app these functions belong to in your attached tab, signed in. State functions go first, so the agent knows " +
            "what is on the page when it tests the actions. Each function gets a few minutes."}
      </div>

      <div style={warnBox}>
        <div style={{ fontWeight: 600, color: "#f1d18a", fontSize: 13 }}>⚠ The functions really run in this app</div>
        <ul style={{ margin: 0, paddingLeft: 18, display: "grid", gap: 4 }}>
          <li>
            Action functions create, change and <b>delete</b> things, as they would at runtime. The agent also clicks and
            types to get the page ready for each one.
          </li>
          <li>
            Confirmation dialogs are accepted.{" "}
            {plain ? "Mazda only keeps the tab on your app's site." : "Mazda only keeps the tab on the sites below."}
          </li>
          <li>
            Mazda brings the app's tab to the front while it works: Chrome draws nothing for a tab behind another one. To
            watch this page at the same time, move the app's tab to its own window.
          </li>
          <li>Use a test account and test data. Don't use the tab while Mazda works in it.</li>
        </ul>
        <Toggle checked={accepted} onChange={setAccepted}>
          <span style={{ color: "var(--text-1)" }}>I understand, and I take responsibility for everything that runs in this app.</span>
        </Toggle>
      </div>

      <Field label={`Functions (${chosen.size} of ${functions.length})`}>
        <div style={{ display: "flex", gap: 8, marginBottom: 8 }}>
          <BtnGhost onClick={() => setChosen(new Set(functions.map((f) => f.id)))}>All</BtnGhost>
          <BtnGhost onClick={() => setChosen(new Set())}>None</BtnGhost>
        </div>
        <div style={{ display: "grid", gridTemplateColumns: "repeat(auto-fill, minmax(240px, 1fr))", gap: 6 }}>
          {ordered.map((f) => (
            <label
              key={f.id}
              style={{
                display: "flex",
                gap: 8,
                alignItems: "center",
                fontSize: 12.5,
                cursor: "pointer",
                fontFamily: plain ? "var(--f-sans)" : "var(--f-mono)",
              }}
            >
              <input type="checkbox" checked={chosen.has(f.id)} onChange={() => toggle(f.id)} />
              <span>{plain ? humanName(f.name) : f.name}</span>
              {!plain && <span style={{ color: "var(--text-4)", fontSize: 11 }}>{f.kind}</span>}
            </label>
          ))}
        </div>
      </Field>

      <Field
        label={plain ? "Anything Mazda should know? (optional)" : "Note for the agent (optional)"}
        hint="Test data to use, a page to start from, what to leave alone."
      >
        <textarea
          value={hint}
          onChange={(e) => setHint(e.target.value)}
          rows={4}
          maxLength={MAX_HINT}
          placeholder={"e.g.\nUse the project \"Mazda test\" for everything.\nNever delete the default dashboard."}
          style={{ ...inputStyle, fontFamily: "var(--f-sans)", resize: "vertical", minHeight: 84 }}
        />
      </Field>
      {!plain && (
        <Field label="The app's sites" hint="Mazda never follows links away from these (space or comma separated).">
          <input value={origins} onChange={(e) => setOrigins(e.target.value)} style={inputStyle} />
        </Field>
      )}

      {!attached && <Pill tone="warn">Attach a tab from the browser chip in the top bar first.</Pill>}
      {err && <Pill tone="err">{err}</Pill>}
      <div style={{ display: "flex", gap: 10, alignItems: "center" }}>
        <BtnPrimary onClick={onStart} disabled={!attached || !accepted || chosen.size === 0 || start.isPending}>
          {start.isPending ? "Starting…" : `▶ Validate ${chosen.size} function${chosen.size === 1 ? "" : "s"}`}
        </BtnPrimary>
        {onCancel && <BtnGhost onClick={onCancel}>Cancel</BtnGhost>}
      </div>
      <div style={{ fontSize: 11, color: "var(--text-4)", lineHeight: 1.5 }}>
        Needs the Claude Code or Codex provider and the bridge running. The agent's cost shows in Usage under "validating
        functions".
      </div>
    </div>
  );
}

// ── A run: live feed and the results ──────────────────────────────────

interface FeedLine {
  key: string;
  kind: "function" | "run" | "tool" | "text" | "fix" | "verdict" | "limit";
  text: string;
  ok: boolean;
}

const VERDICT_TONE: Record<FunctionVerdict, "neutral" | "ok" | "warn" | "err" | "info"> = {
  Pending: "neutral",
  Running: "info",
  Works: "ok",
  Fixed: "ok",
  Broken: "err",
  Skipped: "warn",
  NotReached: "neutral",
};

const VERDICT_LABEL: Record<FunctionVerdict, string> = {
  Pending: "waiting",
  Running: "checking…",
  Works: "works",
  Fixed: "fixed",
  Broken: "broken",
  Skipped: "skipped",
  NotReached: "not reached",
};

const PLAIN_VERDICT: Record<FunctionVerdict, string> = {
  Pending: "waiting",
  Running: "checking…",
  Works: "works",
  Fixed: "fixed, works now",
  Broken: "doesn't work",
  Skipped: "couldn't check",
  NotReached: "not finished",
};

function RunView({ sigId, run, plain }: { sigId: string; run: ValidationRunDto; plain?: boolean }) {
  const stop = useStopValidation(sigId);
  const revert = useRevertValidationFix(sigId);
  const refresh = useRefreshValidations(sigId);
  const [lines, setLines] = useState<FeedLine[]>([]);
  // AutoPilot's plain account of the same feed: what Mazda is doing now, and the steps so far.
  const [progress, setProgress] = useState<PlainProgress>(emptyProgress);
  const [err, setErr] = useState<string | null>(null);
  const [open, setOpen] = useState<string | null>(null);
  const live = run.live && run.status === "Running";
  const checking = live ? run.functions.find((f) => f.verdict === "Running") ?? null : null;

  useEffect(() => {
    if (!live) return;
    const es = new EventSource(`/api/validations/${run.id}/stream`);
    // A reconnect replays the backlog; `at` + type + text is unique enough to drop repeats.
    const seen = new Set<string>();
    const add = (l: FeedLine) => setLines((xs) => [...xs.slice(-300), l]);
    es.onmessage = (m) => {
      let line: string;
      try {
        line = JSON.parse(m.data);
      } catch {
        line = m.data;
      }
      const i = line.indexOf("__MZ_VAL__ ");
      if (i < 0) return;
      let e: any; // eslint-disable-line @typescript-eslint/no-explicit-any
      try {
        e = JSON.parse(line.slice(i + 11));
      } catch {
        return;
      }
      const key = `${e.at}|${e.type}|${e.text ?? e.args ?? e.function ?? e.name ?? ""}`;
      if (seen.has(key)) return;
      seen.add(key);
      // The server's time, so a reconnect's backlog keeps the real timings.
      const at = Number.isFinite(Date.parse(e.at)) ? Math.min(Date.parse(e.at), Date.now()) : Date.now();
      setProgress((p) => foldProgress(p, e, key, at));
      switch (e.type) {
        case "function-started":
          add({ key, kind: "function", ok: true, text: `${e.name} (${e.kind})` });
          refresh();
          break;
        case "function-run":
          add({
            key,
            kind: "tool",
            ok: !!e.ok,
            text: `run ${e.function}(${e.args})${e.ok ? ` ✓ ${e.ms} ms` : ` ✗ ${e.error ?? ""}`}${e.underTest && e.ok ? ` · passes: ${e.passes}` : ""}`,
          });
          break;
        case "body-updated":
          add({ key, kind: "fix", ok: true, text: `changed the body of ${e.function}: ${e.explanation}` });
          break;
        case "body-reverted":
          add({ key, kind: "fix", ok: false, text: `put the old body of ${e.function} back` });
          break;
        case "report":
          add({ key, kind: "verdict", ok: e.verdict === "Works" || e.verdict === "Fixed", text: `${e.function}: ${e.verdict.toLowerCase()}` });
          break;
        case "function-finished":
        case "run-finished":
          refresh();
          break;
        case "tool":
          add({ key, kind: "tool", ok: !!e.ok, text: `${e.tool} ${e.args ?? ""}${e.ok ? "" : ` — ${e.detail}`}` });
          break;
        case "agent":
          if (e.kind === "text") add({ key, kind: "text", ok: !e.isError, text: e.text });
          break;
        case "limit":
        case "reconnected":
        case "connection-lost":
          add({ key, kind: "limit", ok: false, text: e.message });
          break;
      }
    };
    es.addEventListener("end", () => {
      es.close();
      setTimeout(refresh, 300);
    });
    return () => es.close();
  }, [run.id, live]); // eslint-disable-line react-hooks/exhaustive-deps

  const onStop = async () => {
    setErr(null);
    try {
      await stop.mutateAsync(run.id);
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : String(e));
    }
  };

  const onUndo = async (f: FunctionValidationDto) => {
    if (!confirm(`Undo the fix to ${f.name}? Its body goes back to how it was before this validation.`)) return;
    setErr(null);
    try {
      await revert.mutateAsync({ id: run.id, resultId: f.id });
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : String(e));
    }
  };

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 16 }}>
      <div className="mz-glass" style={{ padding: 16, display: "flex", gap: 12, alignItems: "center", flexWrap: "wrap" }}>
        <Pill tone={run.status === "Completed" ? "ok" : run.status === "Running" ? "info" : run.status === "Failed" ? "err" : "neutral"}>
          {run.status === "Running" ? "validating" : run.status.toLowerCase()}
        </Pill>
        <span style={{ fontSize: 13 }}>{summaryLine(run.functions)}</span>
        {!plain && run.costUsd > 0 && <Pill>agent {fmtUsd(run.costUsd)}</Pill>}
        <span style={{ flex: 1 }} />
        {live && (
          <BtnGhost onClick={onStop} disabled={stop.isPending}>
            {stop.isPending ? "Stopping…" : "■ Stop"}
          </BtnGhost>
        )}
      </div>
      {run.error && <Pill tone="err">{run.error}</Pill>}
      {err && <Pill tone="err">{err}</Pill>}
      {plain && live && <PlainNow run={run} checking={checking} progress={progress} />}

      <div className="mz-glass" style={{ padding: 0, overflow: "hidden" }}>
        {run.functions.map((f) => (
          <div key={f.id} style={rowStyle}>
            <div style={{ display: "flex", gap: 12, alignItems: "center", flexWrap: "wrap" }}>
              <Pill tone={VERDICT_TONE[f.verdict]}>{f.undone ? "fix undone" : (plain ? PLAIN_VERDICT : VERDICT_LABEL)[f.verdict]}</Pill>
              <span style={{ fontFamily: plain ? "var(--f-sans)" : "var(--f-mono)", fontSize: 13 }}>{plain ? humanName(f.name) : f.name}</span>
              {!plain && <span style={{ fontSize: 11, color: "var(--text-4)" }}>{f.kind}</span>}
              {!plain && f.runs > 0 && (
                <span style={{ fontSize: 11, color: "var(--text-3)" }}>
                  {f.runs} run{f.runs === 1 ? "" : "s"}
                  {f.verdict === "Works" || f.verdict === "Fixed" ? ` · ${f.passingRuns} passing` : ""}
                </span>
              )}
              <span style={{ flex: 1 }} />
              {f.verdict === "Fixed" && (
                <>
                  {!plain && (
                    <BtnGhost onClick={() => setOpen(open === f.id ? null : f.id)}>{open === f.id ? "Hide change" : "Show change"}</BtnGhost>
                  )}
                  {!f.undone && (
                    <BtnGhost onClick={() => onUndo(f)} disabled={run.live || revert.isPending}>
                      Undo fix
                    </BtnGhost>
                  )}
                </>
              )}
            </div>
            {f.summary && <div style={{ fontSize: 12.5, color: "var(--text-2)", marginTop: 6, lineHeight: 1.5 }}>{f.summary}</div>}
            {f.problem && (
              <div style={{ fontSize: 12.5, color: f.verdict === "Fixed" ? "var(--text-3)" : "#f1b4a8", marginTop: 4, lineHeight: 1.5 }}>
                {f.verdict === "Fixed" ? "Was wrong: " : ""}
                {f.problem}
              </div>
            )}
            {open === f.id && f.verdict === "Fixed" && (
              <div style={{ marginTop: 10, border: "1px solid var(--glass-stroke-2)", borderRadius: 10, overflow: "hidden" }}>
                <DiffEditor
                  height="240px"
                  language="typescript"
                  theme="vs-dark"
                  original={f.bodyBefore}
                  modified={f.bodyAfter}
                  options={{ minimap: { enabled: false }, fontSize: 12, readOnly: true, renderSideBySide: false, scrollBeyondLastLine: false }}
                />
              </div>
            )}
          </div>
        ))}
      </div>

      {!plain && lines.length > 0 && (
        <div className="mz-glass" style={{ padding: 0, maxHeight: 360, overflow: "auto" }}>
          <div className="mz-eyebrow" style={{ padding: "10px 16px" }}>
            WHAT THE AGENT DOES
          </div>
          {lines.map((l) => (
            <div
              key={l.key}
              style={{
                ...lineStyle,
                color: !l.ok ? "#f1b4a8" : l.kind === "function" ? "var(--text-1)" : l.kind === "text" ? "var(--text-2)" : "var(--text-3)",
                fontWeight: l.kind === "function" || l.kind === "verdict" ? 600 : 400,
                fontFamily: l.kind === "text" ? "var(--f-sans)" : "var(--f-mono)",
              }}
            >
              {l.kind === "function" ? "▸ " : l.kind === "fix" ? "✎ " : ""}
              {l.text}
            </div>
          ))}
        </div>
      )}
    </div>
  );
}

// ── AutoPilot: what validation is doing, in plain words ───────────────

const STEP_MARK: Record<StepTone, [mark: string, color: string]> = {
  ok: ["✓", "var(--ok)"],
  err: ["✗", "#f1b4a8"],
  fix: ["✎", "#f1d18a"],
  warn: ["!", "#f1d18a"],
  info: ["·", "var(--text-3)"],
};

/** Per function, the agent gives up after this long (ValidationEngine.PerFunction). */
const PER_FUNCTION_MINUTES = 8;

function PlainNow({ run, checking, progress }: { run: ValidationRunDto; checking: FunctionValidationDto | null; progress: PlainProgress }) {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    const t = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(t);
  }, []);

  // The feed names the function it started; the run's rows may lag a poll behind.
  const current = progress.fn ? run.functions.find((f) => f.name === progress.fn) ?? checking : checking;
  const index = current ? run.functions.indexOf(current) + 1 : 0;
  const fnSince = progress.fn && current?.name === progress.fn ? progress.fnSince : current?.startedAt ? Date.parse(current.startedAt) : null;
  const doing = current && progress.fn === current.name ? progress.now : null;
  const doingFor = doing && progress.nowSince ? (now - progress.nowSince) / 1000 : 0;
  const steps = current && progress.fn === current.name ? progress.steps : [];
  const slowThought = doing === "Thinking about the next step" && doingFor >= 30;

  return (
    <div className="mz-glass" style={{ padding: 16, display: "grid", gap: 12 }}>
      <div style={{ display: "flex", alignItems: "baseline", gap: 10, flexWrap: "wrap" }}>
        <span style={{ fontSize: 14, fontWeight: 600, color: "var(--text-1)" }}>
          {current ? `Checking «${humanName(current.name)}»` : "Getting ready to check your functions"}
        </span>
        {current && (
          <span style={{ fontSize: 12, color: "var(--text-3)" }}>
            {index} of {run.functions.length}
            {fnSince ? ` · ${formatElapsed((now - fnSince) / 1000)} so far (up to ${PER_FUNCTION_MINUTES} min)` : ""}
          </span>
        )}
      </div>

      <div style={{ display: "grid", gap: 6 }}>
        <div style={{ display: "flex", alignItems: "center", gap: 8 }}>
          <span className="mz-dot mz-thinking-dot" style={{ background: "var(--accent, #ea7028)", boxShadow: "0 0 8px var(--accent, #ea7028)" }} />
          <span style={{ fontSize: 13, color: "var(--text-1)", flex: 1 }}>
            {doing ? `${doing}…` : current ? "Starting…" : "Opening the app's tab and checking it is ready…"}
          </span>
          {doing && doingFor >= 3 && (
            <span style={{ fontSize: 11.5, color: "var(--text-3)", fontVariantNumeric: "tabular-nums" }}>{formatElapsed(doingFor)}</span>
          )}
        </div>
        <div className="mz-indeterminate" aria-hidden />
        {slowThought && (
          <div style={{ fontSize: 11.5, color: "var(--text-3)" }}>
            The AI is deciding what to try next. This can take a minute; Mazda is still working.
          </div>
        )}
      </div>

      {current && (
        <div style={{ display: "flex", alignItems: "center", gap: 8, fontSize: 12, color: "var(--text-3)" }}>
          <span>Good tries</span>
          {Array.from({ length: REQUIRED_PASSES }, (_, i) => (
            <span
              key={i}
              style={{
                width: 10, height: 10, borderRadius: 999,
                border: "1px solid var(--glass-stroke-2)",
                background: i < progress.passes && progress.fn === current.name ? "var(--ok)" : "transparent",
              }}
            />
          ))}
          <span>
            {REQUIRED_PASSES} in a row are needed before Mazda says it works.
          </span>
        </div>
      )}

      {steps.length > 0 && (
        <div style={{ display: "grid", gap: 4, borderTop: "1px solid var(--glass-stroke)", paddingTop: 10 }}>
          {steps.map((st) => {
            const [mark, color] = STEP_MARK[st.tone];
            return (
              <div key={st.key} style={{ display: "flex", gap: 8, fontSize: 12.5, lineHeight: 1.5, color: st.tone === "info" ? "var(--text-2)" : "var(--text-1)" }}>
                <span style={{ width: 12, color, textAlign: "center", flex: "0 0 auto" }}>{mark}</span>
                <span>
                  {st.text}
                  {st.times > 1 && <span style={{ color: "var(--text-4)" }}> ×{st.times}</span>}
                </span>
              </div>
            );
          })}
        </div>
      )}
    </div>
  );
}

function summaryLine(fs: FunctionValidationDto[]) {
  const n = (v: FunctionVerdict) => fs.filter((f) => f.verdict === v).length;
  const parts = [
    n("Works") && `${n("Works")} work`,
    n("Fixed") && `${n("Fixed")} fixed`,
    n("Broken") && `${n("Broken")} broken`,
    n("Skipped") && `${n("Skipped")} skipped`,
    n("NotReached") && `${n("NotReached")} not reached`,
    n("Running") + n("Pending") && `${n("Running") + n("Pending")} to go`,
  ].filter(Boolean);
  return `${fs.length} function${fs.length === 1 ? "" : "s"}${parts.length ? ": " + parts.join(", ") : ""}`;
}

const warnBox: CSSProperties = {
  border: "1px solid rgba(241, 209, 138, 0.45)",
  background: "rgba(241, 209, 138, 0.07)",
  borderRadius: 10,
  padding: "14px 16px",
  display: "flex",
  flexDirection: "column",
  gap: 10,
  fontSize: 12.5,
  color: "var(--text-2)",
  lineHeight: 1.55,
};

const rowStyle: CSSProperties = {
  padding: "12px 16px",
  borderBottom: "1px solid var(--glass-stroke)",
};

const lineStyle: CSSProperties = {
  padding: "6px 16px",
  borderBottom: "1px solid var(--glass-stroke)",
  fontSize: 12,
  lineHeight: 1.45,
  whiteSpace: "pre-wrap",
  wordBreak: "break-word",
};
