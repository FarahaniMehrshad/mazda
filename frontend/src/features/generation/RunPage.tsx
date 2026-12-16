import { useEffect, useMemo, useRef, useState } from "react";
import { useNavigate, useParams } from "react-router-dom";
import { ScreenShell, BtnPrimary, BtnGhost, Pill } from "@/shared/components/Primitives";
import { TopBar } from "@/shared/components/TopBar";
import { isAutoPilot, useSignature, useUpdateSignatureDescription } from "@/features/signatures/api";
import { WizardBar } from "@/features/signatures/WizardBar";
import { humanName } from "@/features/signatures/FunctionsPage";
import { useGeneration, usePlanRun, useExecuteRun, useRunForensics, useStopPlan, useStopRun, type RunTarget } from "./api";
import { pathLabel, useUpdateWorkspace, useWorkspaces } from "@/features/workspaces/api";
import { FailureSnapshot } from "@/shared/components/FailureSnapshot";
import type {
  GenerationDto,
  GatheredStateBlob,
  PlanBlob,
  ExecutionEnvelopeBlob,
  StepResultBlob,
  StepErrorKind,
  StoredRunScope,
} from "@/shared/api/types";
import { ApiError } from "@/shared/api/client";
import { TraceLinks } from "@/features/traces/TracePage";
import { UsagePanel } from "@/features/usage/UsagePanel";
import { costNote, fmtInt, fmtUsd, useSubjectUsage } from "@/features/usage/api";

/**
 * Step 8 of the wizard — Run.
 *
 * Three URL shapes:
 *   /signatures/:id/run          — fresh run against a signature
 *   /workspaces/:id/run          — fresh run against a workspace (every
 *                                  signature beneath it; Mazda first picks
 *                                  the sections the request needs)
 *   /runs/:id                    — resume an existing run
 *
 * Flow:
 *   1. Enter prompt → Plan
 *      Server runs gather (Playwright) + plan (LLM), returns a Ready
 *      generation whose gatheredStateJson + planJson are populated.
 *   2. Review the state snapshot + plan.
 *   3. Execute — fire-and-forget, subscribe to SSE for per-step events.
 *      The interpreter emits `__MZ_EVENT__ {...}` lines the frontend
 *      parses into step cards.
 *   4. When SSE closes, refetch the generation for the terminal envelope.
 */
export function RunPage() {
  const params = useParams<{ id: string; sigId: string; wsId: string }>();
  const runId = params.id;
  const routeSigId = params.sigId;
  const navigate = useNavigate();

  // Entry paths. From /runs/:id we have the run but not its target; load the
  // run first, then the signature or workspace it targets. From
  // /signatures/:id/run or /workspaces/:id/run we have the target up front.
  const gen = useGeneration(runId);
  const wsId = params.wsId ?? gen.data?.workspaceId ?? undefined;
  const sigId = wsId ? undefined : routeSigId ?? gen.data?.signatureId ?? undefined;
  const sig = useSignature(sigId);
  const { data: workspaces } = useWorkspaces();
  const ws = wsId ? workspaces?.find((w) => w.id === wsId) : undefined;
  const updateWorkspace = useUpdateWorkspace();
  const saveDescription = useUpdateSignatureDescription();
  const target: RunTarget | null = wsId ? { kind: "workspace", id: wsId } : sigId ? { kind: "signature", id: sigId } : null;
  const scope = useMemo(() => parseBlob<StoredRunScope>(gen.data?.scopeJson), [gen.data?.scopeJson]);

  const navCtx = sigId
    ? runId
      ? ({ mode: "run", runId, signatureId: sigId } as const)
      : ({ mode: "signature", signatureId: sigId } as const)
    : null;
  // AutoPilot shows what Mazda will do and did, in plain words: no gathered
  // state JSON, step ids, raw log, page snapshot, usage or traces.
  const auto = isAutoPilot(sig.data);

  const [prompt, setPrompt] = useState("");
  const [err, setErr] = useState<string | null>(null);
  // A run is immutable once planned — the prompt, gathered state, plan and
  // execution envelope are the record of what happened. "Re-plan" therefore
  // means *a new run against the same signature*, not an edit of this one, so
  // the executed run stays intact in the Runs list. This flag just unlocks the
  // prompt box and swaps the primary button back to Plan.
  const [replanning, setReplanning] = useState(false);
  const plan = usePlanRun();
  const execute = useExecuteRun();
  const stopPlan = useStopPlan();
  const stopRun = useStopRun();
  // Shown after the author stops a planning: the prompt stays as it was, to edit or try again.
  const [stoppedNote, setStoppedNote] = useState<string | null>(null);
  // Stop pressed on this run; the button stays "Stopping…" until the run ends.
  const [stoppingRun, setStoppingRun] = useState<string | null>(null);

  // Pre-fill prompt from an existing run (resume case). Skipped while the user
  // is composing a new prompt, or a background refetch would silently discard
  // what they typed — and `!prompt` alone would re-fill the box the moment they
  // cleared it to start over.
  useEffect(() => {
    if (replanning) return;
    if (gen.data?.prompt && !prompt) setPrompt(gen.data.prompt);
  }, [gen.data?.prompt, replanning]); // eslint-disable-line react-hooks/exhaustive-deps

  const onPlan = async () => {
    if (!target) return;
    setErr(null);
    setStoppedNote(null);
    // A stop belongs to one planning: forget the last one's, or this Stop starts out as "Stopping…".
    stopPlan.reset();
    try {
      const created = await plan.mutateAsync({ target, prompt });
      if (created.status === "Stopped") {
        // Nothing was planned: stay here with the prompt, rather than open an empty run.
        setStoppedNote(created.failureReason || "You stopped the planning.");
        return;
      }
      setReplanning(false);
      // Replace only on the first hop (/signatures/:id/run is a placeholder
      // URL nobody wants Back to return to). Re-planning from an existing run
      // pushes, so Back walks to the run you came from.
      navigate(`/runs/${created.id}`, { replace: !runId });
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : String(e));
    }
  };

  const onStopPlan = async () => {
    if (!target) return;
    try {
      await stopPlan.mutateAsync(target);
    } catch (e) {
      // It may have just finished: the plan request's answer tells.
      if (!(e instanceof ApiError && e.status === 409)) setErr(e instanceof ApiError ? e.message : String(e));
    }
  };

  const onStopRun = async () => {
    if (!runId) return;
    setStoppingRun(runId);
    try {
      await stopRun.mutateAsync(runId);
    } catch (e) {
      setStoppingRun(null);
      if (e instanceof ApiError && e.status === 409) gen.refetch();
      else setErr(e instanceof ApiError ? e.message : String(e));
    }
  };

  const onExecute = async () => {
    if (!runId) return;
    setErr(null);
    // A stopped run can run again; its new execution has not been stopped.
    setStoppingRun(null);
    try {
      await execute.mutateAsync(runId);
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : String(e));
    }
  };

  const gathered = useMemo(() => parseBlob<GatheredStateBlob>(gen.data?.gatheredStateJson), [gen.data]);
  const planBlob = useMemo(() => parseBlob<PlanBlob>(gen.data?.planJson), [gen.data]);
  const envelope = useMemo(() => parseBlob<ExecutionEnvelopeBlob>(gen.data?.executionEnvelopeJson), [gen.data]);

  return (
    <ScreenShell>
      <TopBar />
      {/*
        Same scroll pattern as FunctionsPage — `mz-stage` is a flex column,
        so this child must claim flex:1 + overflow:auto or the RunPage
        (which grows tall once state / plan / execution panes render) will
        clip at the viewport bottom.
      */}
      <div className="mz-scroll" style={{ flex: 1, overflow: "auto" }}>
        <div style={{ padding: "40px 48px 80px", maxWidth: 1200, margin: "0 auto" }}>
        {!wsId && <WizardBar sig={sig.data} step={8} ctx={navCtx} />}

        {wsId ? (
          <div style={{ marginTop: 8 }}>
            <button
              onClick={() => navigate(`/workspaces/${wsId}`)}
              style={{ background: "none", border: "none", padding: 0, cursor: "pointer", fontSize: 12, color: "var(--text-3)" }}
            >
              ← {pathLabel(workspaces, wsId) || "workspace"}
            </button>
            <div style={{ fontSize: 11, fontFamily: "var(--f-mono)", color: "var(--text-3)", letterSpacing: "0.05em", marginTop: 20 }}>
              WORKSPACE RUN
            </div>
            <div style={{ fontSize: 22, fontWeight: 500, marginTop: 6 }}>
              What should Mazda do in {ws?.name ?? scope?.name ?? "…"}?
            </div>
            <div style={{ fontSize: 13, color: "var(--text-3)", marginTop: 6, maxWidth: 720, lineHeight: 1.5 }}>
              Mazda first picks the sections of this workspace your request needs, then reads them on the attached tab
              and shows you its plan. Nothing happens on the page until you run it.
            </div>
          </div>
        ) : (
        <div style={{ marginTop: 32 }}>
          <div style={{ fontSize: 11, fontFamily: "var(--f-mono)", color: "var(--text-3)", letterSpacing: "0.05em" }}>
            {auto ? "RUN" : "STEP 08 · RUN"}
          </div>
          <div style={{ fontSize: 22, fontWeight: 500, marginTop: 6 }}>
            {auto ? `What should Mazda do in ${sig.data?.name ?? "…"}?` : sig.data?.name ?? "…"}
          </div>
          {auto && (
            <div style={{ fontSize: 13, color: "var(--text-3)", marginTop: 6, maxWidth: 720, lineHeight: 1.5 }}>
              Keep your app open in the attached Chrome tab. Mazda first shows you its plan; nothing happens on the page
              until you press Do it.
            </div>
          )}
        </div>
        )}

        {wsId ? (
          <ContextPane
            key={`ws-${wsId}`}
            description={ws?.description ?? ""}
            label="about this workspace · Mazda reads this when it picks sections and plans"
            onSave={ws ? (d) => updateWorkspace.mutateAsync({ id: ws.id, name: ws.name, description: d }) : undefined}
          />
        ) : (
          <ContextPane
            description={sig.data?.humanDescription ?? ""}
            plain={auto}
            onSave={sigId ? (d) => saveDescription.mutateAsync({ id: sigId, description: d }) : undefined}
          />
        )}

        <PromptPane
          prompt={prompt}
          onPromptChange={setPrompt}
          onPlan={onPlan}
          onExecute={onExecute}
          planning={plan.isPending}
          executing={execute.isPending}
          onStopPlan={onStopPlan}
          stoppingPlan={stopPlan.isPending || (stopPlan.isSuccess && plan.isPending)}
          onStopRun={onStopRun}
          stoppingRun={!!runId && stoppingRun === runId && gen.data?.executionStatus === "Running"}
          gen={gen.data ?? null}
          canExecute={!!runId && gen.data?.status === "Ready" && gen.data?.executionStatus !== "Running"}
          replanning={replanning}
          plain={auto}
          onStartReplan={() => setReplanning(true)}
          onCancelReplan={() => {
            setReplanning(false);
            setPrompt(gen.data?.prompt ?? "");
            setErr(null);
          }}
        />

        {err && (
          <div style={{ marginTop: 20 }}>
            <Pill tone="err">{err}</Pill>
          </div>
        )}
        {stoppedNote && !err && !plan.isPending && (
          <div style={{ marginTop: 20 }}>
            <Pill tone="warn">{stoppedNote}</Pill>
          </div>
        )}
        {gen.data?.failureReason && !err && !replanning && (
          <div style={{ marginTop: 20 }}>
            <Pill tone={gen.data.status === "Declined" || gen.data.status === "Stopped" ? "warn" : "err"}>{gen.data.failureReason}</Pill>
          </div>
        )}

        {scope && <SectionsPane scope={scope} />}
        {!auto && gathered && <StatePane state={gathered} />}
        {planBlob && <PlanPane plan={planBlob} plain={auto} />}
        {runId && gen.data?.executionStatus && gen.data.executionStatus !== "Idle" && (
          <ExecutionPane key={runId} runId={runId} status={gen.data.executionStatus} envelope={envelope} hasForensics={!!gen.data.hasForensics} onDone={() => gen.refetch()} plain={auto} />
        )}
        {!auto && runId && (
          <div style={{ marginTop: 20 }}>
            <UsagePanel subject={runId} refreshKey={`${gen.data?.status}-${gen.data?.executionStatus}`}
              live={gen.data?.status === "Generating"} />
          </div>
        )}
        {!auto && runId && (
          <div style={{ marginTop: 20 }}>
            <TraceLinks subject={runId} refreshKey={`${gen.data?.status}-${gen.data?.executionStatus}`} />
          </div>
        )}
        </div>
      </div>
    </ScreenShell>
  );
}

// ── Context pane ─────────────────────────────────────────────────────
//
// The signature's human description, editable in place.
//
// It is first captured on the upload page, but the upload page is a one-shot:
// once the wizard moves on there is no way back to it, and the description is
// exactly the kind of thing an operator learns *later* — a business rule, what
// a field actually means, which account this run is against. The planner reads
// it on every run (LlmPlanGenerator puts it in the `signature` block of the
// context payload), so it is worth being able to correct right before planning.
//
// Persisted through PUT /api/signatures/{id}/description, so an edit made here
// also feeds the catalogue generator and the flow analyzer next time they run.

// Matches the backend cap (UpdateSignatureDescriptionValidator.MaxChars).
const MAX_DESCRIPTION_CHARS = 50_000;

function ContextPane({
  description,
  plain,
  label,
  onSave: persist,
}: {
  description: string;
  plain?: boolean;
  /** Overrides the small caption above the text. */
  label?: string;
  /** Saves the text; absent while the target is still loading. */
  onSave?: (description: string) => Promise<unknown>;
}) {
  const [editing, setEditing] = useState(false);
  const [draft, setDraft] = useState(description);
  const [fileName, setFileName] = useState("");
  const [saveErr, setSaveErr] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const fileRef = useRef<HTMLInputElement | null>(null);

  // The signature arrives asynchronously, and a run resumed from /runs/:id
  // fetches it a beat after the page mounts. Re-seed the draft whenever the
  // stored value changes underneath us — but never while the user is typing,
  // or a background refetch would silently discard their edit.
  useEffect(() => {
    if (!editing) setDraft(description);
  }, [description, editing]);

  const tooLong = draft.length > MAX_DESCRIPTION_CHARS;
  const dirty = draft !== description;

  async function onFile(file: File) {
    if (!/\.(md|markdown|txt)$/i.test(file.name)) {
      setSaveErr("Description must be a .md / .markdown / .txt file.");
      return;
    }
    const text = await file.text();
    if (text.length > MAX_DESCRIPTION_CHARS) {
      setSaveErr(
        `File too large (${text.length.toLocaleString()} chars, limit ${MAX_DESCRIPTION_CHARS.toLocaleString()}).`,
      );
      return;
    }
    setSaveErr(null);
    setFileName(file.name);
    setDraft(text);
  }

  async function onSave() {
    if (!persist || tooLong) return;
    setSaveErr(null);
    setSaving(true);
    try {
      await persist(draft);
      setEditing(false);
      setFileName("");
    } catch (e) {
      setSaveErr(e instanceof ApiError ? e.message : String(e));
    } finally {
      setSaving(false);
    }
  }

  function onCancel() {
    setDraft(description);
    setFileName("");
    setSaveErr(null);
    setEditing(false);
  }

  return (
    <div style={{ marginTop: 24 }}>
      <div
        style={{
          display: "flex",
          justifyContent: "space-between",
          alignItems: "baseline",
          gap: 8,
          marginBottom: 6,
        }}
      >
        <div style={{ fontSize: 11, color: "var(--text-3)", fontFamily: "var(--f-mono)" }}>
          {label ?? (plain ? "about your app · Mazda reads this every time" : "context · passed to the planner")}
        </div>
        <div style={{ display: "flex", gap: 8, alignItems: "center" }}>
          {editing && (
            <>
              <input
                ref={fileRef}
                type="file"
                accept=".md,.markdown,.txt"
                style={{ display: "none" }}
                onChange={(e) => {
                  const f = e.target.files?.[0];
                  // Reset so picking the same file twice still fires onChange.
                  e.target.value = "";
                  if (f) onFile(f);
                }}
              />
              <MiniBtn onClick={() => fileRef.current?.click()}>
                {fileName ? `↻ ${fileName}` : "Load from .md"}
              </MiniBtn>
            </>
          )}
          <MiniBtn onClick={() => (editing ? onCancel() : setEditing(true))}>
            {editing ? "Cancel" : description ? "Edit" : "Add context"}
          </MiniBtn>
          {editing && (
            <MiniBtn onClick={onSave} disabled={saving || tooLong || !dirty || !persist} accent>
              {saving ? "Saving…" : "Save"}
            </MiniBtn>
          )}
        </div>
      </div>

      {editing ? (
        <>
          <textarea
            value={draft}
            onChange={(e) => {
              setDraft(e.target.value);
              // Hand-edited — the "loaded from" chip would now be lying.
              if (fileName) setFileName("");
            }}
            placeholder="Anything the planner should know that the component's source code doesn't say — business rules, what a field means, which account this run is against."
            rows={8}
            style={{
              width: "100%",
              padding: "14px 16px",
              background: "var(--glass-1)",
              border: `1px solid ${tooLong ? "var(--err, #e07a5f)" : "var(--glass-stroke-2)"}`,
              borderRadius: 10,
              color: "var(--text-1)",
              fontSize: 13,
              lineHeight: 1.6,
              resize: "vertical",
              outline: "none",
            }}
          />
          <div
            style={{
              fontFamily: "var(--f-mono)",
              fontSize: 10.5,
              textAlign: "right",
              marginTop: 4,
              color: tooLong ? "var(--err, #e07a5f)" : "var(--text-4)",
            }}
          >
            {draft.length.toLocaleString()} / {MAX_DESCRIPTION_CHARS.toLocaleString()} chars
          </div>
        </>
      ) : (
        <div
          style={{
            padding: "12px 16px",
            background: "var(--glass-1)",
            border: "1px solid var(--glass-stroke-2)",
            borderRadius: 10,
            fontSize: 13,
            lineHeight: 1.6,
            color: description ? "var(--text-2)" : "var(--text-4)",
            fontStyle: description ? "normal" : "italic",
            // Long descriptions are commonly a pasted spec. Cap the resting
            // height so the pane cannot push the prompt below the fold.
            maxHeight: 180,
            overflow: "auto",
            whiteSpace: "pre-wrap",
          }}
        >
          {description || "No context yet. The planner will see only the signature's name, type and observed state."}
        </div>
      )}

      {saveErr && (
        <div style={{ marginTop: 8 }}>
          <Pill tone="err">{saveErr}</Pill>
        </div>
      )}
    </div>
  );
}

function MiniBtn({
  children,
  onClick,
  disabled,
  accent,
}: {
  children: React.ReactNode;
  onClick: () => void;
  disabled?: boolean;
  accent?: boolean;
}) {
  return (
    <button
      onClick={onClick}
      disabled={disabled}
      style={{
        fontSize: 10.5,
        fontFamily: "var(--f-mono)",
        padding: "3px 10px",
        borderRadius: 999,
        background: accent ? "var(--accent-soft, var(--glass-2))" : "var(--glass-1)",
        border: "1px solid var(--glass-stroke)",
        color: accent ? "var(--text-1)" : "var(--text-3)",
        cursor: disabled ? "default" : "pointer",
        opacity: disabled ? 0.45 : 1,
      }}
    >
      {children}
    </button>
  );
}

// ── Prompt pane ──────────────────────────────────────────────────────

function PromptPane({
  prompt,
  onPromptChange,
  onPlan,
  onExecute,
  planning,
  executing,
  gen,
  canExecute,
  replanning,
  onStartReplan,
  onCancelReplan,
  plain,
  onStopPlan,
  stoppingPlan,
  onStopRun,
  stoppingRun,
}: {
  plain?: boolean;
  onStopPlan: () => void;
  stoppingPlan: boolean;
  onStopRun: () => void;
  stoppingRun: boolean;
  prompt: string;
  onPromptChange: (v: string) => void;
  onPlan: () => void;
  onExecute: () => void;
  planning: boolean;
  executing: boolean;
  gen: GenerationDto | null;
  canExecute: boolean;
  replanning: boolean;
  onStartReplan: () => void;
  onCancelReplan: () => void;
}) {
  const readOnly = !!gen && !replanning;
  // Editing mid-execution would be a lie: the interpreter is already walking
  // the old plan, and the new run would race it for the same browser tab.
  const running = gen?.executionStatus === "Running";
  const changed = replanning && prompt.trim() !== (gen?.prompt ?? "").trim();
  return (
    <div style={{ marginTop: 24 }}>
      <div
        style={{
          display: "flex",
          justifyContent: "space-between",
          alignItems: "baseline",
          gap: 8,
          marginBottom: 6,
        }}
      >
        <div style={{ fontSize: 11, color: "var(--text-3)", fontFamily: "var(--f-mono)" }}>
          {plain ? (replanning ? "what you want done · a new request" : "what you want done") : replanning ? "prompt · starts a new run" : "prompt"}
        </div>
        {gen && (
          <MiniBtn
            onClick={replanning ? onCancelReplan : onStartReplan}
            disabled={!replanning && running}
          >
            {replanning ? "Cancel" : running ? "Running…" : "New prompt"}
          </MiniBtn>
        )}
      </div>
      <textarea
        value={prompt}
        onChange={(e) => onPromptChange(e.target.value)}
        placeholder="What do you want done? e.g. 'mark buy-milk as done, then add buy-bread as high priority'"
        rows={4}
        readOnly={readOnly}
        style={{
          width: "100%",
          padding: "14px 16px",
          background: "var(--glass-1)",
          border: "1px solid var(--glass-stroke-2)",
          borderRadius: 10,
          color: "var(--text-1)",
          fontSize: 14,
          resize: "vertical",
          opacity: readOnly ? 0.75 : 1,
        }}
      />
      <div style={{ marginTop: 12, display: "flex", gap: 10, alignItems: "center" }}>
        {!gen && (
          <BtnPrimary onClick={onPlan} disabled={planning || !prompt.trim()}>
            {planning ? "Planning…" : plain ? "Show me the plan" : "Plan"}
          </BtnPrimary>
        )}
        {replanning && (
          <BtnPrimary onClick={onPlan} disabled={planning || !prompt.trim() || !changed}>
            {planning ? "Planning…" : plain ? "Show me the plan" : "Plan new run"}
          </BtnPrimary>
        )}
        {planning && (
          <span title="Stop planning. Nothing has been done on the page yet.">
            <BtnGhost onClick={onStopPlan} disabled={stoppingPlan}>
              {stoppingPlan ? "Stopping…" : "■ Stop"}
            </BtnGhost>
          </span>
        )}
        {gen && !replanning && canExecute && (
          <BtnPrimary onClick={onExecute} disabled={executing}>
            {executing ? "Starting…" : plain ? "Do it" : "Execute plan"}
          </BtnPrimary>
        )}
        {running && (
          <span title="Stop the run. The step in progress is cut off; the steps after it do not run. What is already done on the page stays done.">
            <BtnGhost onClick={onStopRun} disabled={stoppingRun}>
              {stoppingRun ? "Stopping…" : "■ Stop"}
            </BtnGhost>
          </span>
        )}
        {gen && (
          <Pill tone={gen.status === "Ready" ? "ok" : gen.status === "Failed" ? "err" : gen.status === "Declined" || gen.status === "Stopped" ? "warn" : "info"}>
            {plain ? PLAIN_STATUS[gen.status] ?? gen.status : gen.status}
          </Pill>
        )}
        {gen?.executionStatus && gen.executionStatus !== "Idle" && (
          <Pill
            tone={
              gen.executionStatus === "Passed"
                ? "ok"
                : gen.executionStatus === "Running"
                ? "info"
                : gen.executionStatus === "Cancelled"
                ? "warn"
                : "err"
            }
          >
            {plain ? PLAIN_EXECUTION[gen.executionStatus] ?? gen.executionStatus : `exec: ${gen.executionStatus}`}
          </Pill>
        )}
        {gen && !plain && <RunCost id={gen.id} />}
      </div>
    </div>
  );
}

const PLAIN_STATUS: Record<string, string> = {
  Pending: "waiting",
  Generating: "planning…",
  Ready: "plan ready",
  Failed: "couldn't plan",
  Declined: "can't do this",
  Stopped: "you stopped it",
};

const PLAIN_EXECUTION: Record<string, string> = {
  Running: "doing it…",
  Passed: "done",
  FailedTest: "a step didn't work",
  Errored: "couldn't run",
  Cancelled: "you stopped it",
};

/** A step's arguments for people: `index: 11, role: «محور مبنا»`. */
function plainArgs(args: Record<string, unknown>): string {
  return Object.entries(args)
    .map(([k, v]) => `${humanName(k).toLowerCase()}: ${typeof v === "string" ? `«${v}»` : JSON.stringify(v)}`)
    .join(", ");
}

// ── State snapshot pane ──────────────────────────────────────────────

/**
 * Workspace runs: the sections the picker chose, where each sits in the
 * workspace, and why. Components they embed are listed as such.
 */
function SectionsPane({ scope }: { scope: StoredRunScope }) {
  const byId = new Map(scope.workspaces.map((w) => [w.id, w]));
  const names = new Map(scope.signatures.map((s) => [s.id, s.name]));
  const where = (id: string | null) => {
    const parts: string[] = [];
    const seen = new Set<string>();
    let cur = id ? byId.get(id) : undefined;
    while (cur && !seen.has(cur.id)) {
      seen.add(cur.id);
      parts.unshift(cur.name);
      cur = cur.parentId ? byId.get(cur.parentId) : undefined;
    }
    return parts.join(" / ");
  };
  return (
    <div style={{ marginTop: 28 }}>
      <div style={{ fontSize: 11, color: "var(--text-3)", fontFamily: "var(--f-mono)", marginBottom: 8 }}>
        sections used · {scope.signatures.length}
      </div>
      <div className="mz-glass" style={{ padding: 16, display: "flex", flexDirection: "column", gap: 10 }}>
        {scope.reasoning && <div style={{ fontSize: 13, color: "var(--text-2)", lineHeight: 1.5 }}>{scope.reasoning}</div>}
        {scope.signatures.length === 0 && (
          <div style={{ fontSize: 13, color: "var(--text-3)" }}>No section of this workspace fits the request.</div>
        )}
        <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
          {scope.signatures.map((s) => {
            const usedBy = (s.usedBy ?? []).map((id) => names.get(id)).filter(Boolean);
            const path = where(s.workspaceId);
            return (
              <Pill key={s.id} tone={usedBy.length > 0 && !s.workspaceId ? "neutral" : "orange"}>
                {path ? `${path} / ` : ""}
                {s.name}
                {usedBy.length > 0 && !s.workspaceId ? ` (used by ${usedBy.join(", ")})` : ""}
              </Pill>
            );
          })}
        </div>
      </div>
    </div>
  );
}

function StatePane({ state }: { state: GatheredStateBlob }) {
  return (
    <Section title="Gathered state" badge={state.signature} subtitle={`captured ${new Date(state.capturedAt).toLocaleString()}`}>
      <pre
        style={{
          margin: 0,
          padding: 14,
          background: "var(--glass-1)",
          border: "1px solid var(--glass-stroke-2)",
          borderRadius: 10,
          fontFamily: "var(--f-mono)",
          fontSize: 12,
          maxHeight: 260,
          overflow: "auto",
        }}
      >
        {JSON.stringify(state.state, null, 2)}
      </pre>
    </Section>
  );
}

// ── Plan pane ────────────────────────────────────────────────────────

function PlanPane({ plan, plain }: { plan: PlanBlob; plain?: boolean }) {
  return (
    <Section title={plain ? "Mazda's plan" : "Plan"} subtitle={`${plan.steps.length} step${plan.steps.length === 1 ? "" : "s"}`}>
      {plan.reasoning && (
        <div style={{ fontSize: 13, color: "var(--text-2)", marginBottom: 12, fontStyle: "italic" }}>
          {plan.reasoning}
        </div>
      )}
      {plan.steps.length === 0 ? (
        <div style={{ fontSize: 13, color: "var(--text-3)" }}>
          {plain
            ? "Mazda can't do this with what it has learned so far. Teach it the task on the Learn step, then build the functions again."
            : "The planner emitted an empty plan — usually means the prompt didn't ground into the state."}
        </div>
      ) : (
        <ol
          style={{
            margin: 0,
            padding: 0,
            listStyle: "none",
            display: "flex",
            flexDirection: "column",
            gap: 8,
          }}
        >
          {plan.steps.map((s, i) => (
            <li
              key={s.id}
              style={{
                display: "grid",
                gridTemplateColumns: "40px 1fr",
                gap: 12,
                padding: "10px 14px",
                background: "var(--glass-1)",
                border: "1px solid var(--glass-stroke-2)",
                borderRadius: 8,
              }}
            >
              <span style={{ fontFamily: "var(--f-mono)", fontSize: 11, color: "var(--text-3)" }}>
                {String(i + 1).padStart(2, "0")}
              </span>
              <div>
                {plain ? (
                  <div style={{ fontSize: 13.5 }}>
                    {humanName(s.call)}
                    {Object.keys(s.args).length > 0 && (
                      <span style={{ color: "var(--text-3)" }}> — {plainArgs(s.args)}</span>
                    )}
                  </div>
                ) : (
                  <div style={{ fontFamily: "var(--f-mono)", fontSize: 13 }}>
                    {s.call}
                    <span style={{ color: "var(--text-3)" }}>({formatArgs(s.args)})</span>
                  </div>
                )}
              </div>
            </li>
          ))}
        </ol>
      )}
    </Section>
  );
}

function formatArgs(args: Record<string, unknown>): string {
  const entries = Object.entries(args);
  if (entries.length === 0) return "";
  return entries.map(([k, v]) => `${k}=${JSON.stringify(v)}`).join(", ");
}

// ── Execution pane (SSE-driven live steps) ───────────────────────────

interface LiveEvent {
  type: string;
  id?: string;
  call?: string;
  args?: Record<string, unknown>;
  durationMs?: number;
  error?: { kind: string; message: string };
}

function ExecutionPane({
  runId,
  status,
  envelope,
  hasForensics,
  onDone,
  plain,
}: {
  runId: string;
  status: string;
  envelope: ExecutionEnvelopeBlob | null;
  hasForensics: boolean;
  onDone: () => void;
  plain?: boolean;
}) {
  // Page snapshot of the failing step, when the run stored one.
  const forensics = useRunForensics(runId, !plain && hasForensics && envelope?.outcome === "failed" && status !== "Cancelled");
  const [events, setEvents] = useState<LiveEvent[]>([]);
  const [rawLog, setRawLog] = useState<string[]>([]);
  const esRef = useRef<EventSource | null>(null);

  // Subscribe to the SSE stream while executing. Close on unmount or when
  // the server sends the terminal 'end' event.
  useEffect(() => {
    if (status !== "Running") return;
    // EventSource can't set Authorization headers; the backend accepts the
    // stream unauthenticated (the id is unguessable GUID) so it's fine.
    const es = new EventSource(`/api/generations/${runId}/execution/stream`);
    esRef.current = es;

    es.onmessage = (e) => {
      let line: string;
      try {
        line = JSON.parse(e.data);
      } catch {
        line = e.data;
      }
      const evt = parseMzEvent(line);
      if (evt) setEvents((es) => [...es, evt]);
      // Everything (event lines included) goes to the raw log for debugging.
      setRawLog((log) => [...log, line]);
    };
    es.addEventListener("end", () => {
      es.close();
      esRef.current = null;
      // Give the server a beat to persist the terminal state, then refetch
      // so the envelope shows up.
      setTimeout(onDone, 250);
    });
    es.onerror = () => {
      // Silent — SSE errors on connection loss are common; the onDone
      // refetch will resync when the stream ends normally.
    };

    return () => {
      es.close();
      esRef.current = null;
    };
  }, [runId, status]); // eslint-disable-line react-hooks/exhaustive-deps

  // Once the envelope arrives, the SSE list is redundant — the envelope
  // has authoritative step data. Prefer it when present.
  const steps: StepResultBlob[] = envelope?.steps ?? deriveStepsFromEvents(events);

  return (
    <Section
      title={plain ? "What Mazda did" : "Execution"}
      subtitle={plain ? PLAIN_EXECUTION[status] ?? status : status === "Running" ? "live" : status}
    >
      <div style={{ display: "flex", flexDirection: "column", gap: 8 }}>
        {steps.map((s) => (
          <StepRow key={s.id} step={s} plain={plain} />
        ))}
        {steps.length === 0 && (
          <div style={{ fontSize: 12, color: "var(--text-3)" }}>
            {status === "Running" ? "Waiting for first step…" : "No steps."}
          </div>
        )}
      </div>

      {envelope && status === "Cancelled" && (
        <div style={{ marginTop: 16, display: "flex", gap: 8, alignItems: "center" }}>
          <Pill tone="warn">{plain ? "You stopped it" : "Stopped"}</Pill>
          <span style={{ fontSize: 11, color: "var(--text-3)", fontFamily: plain ? "var(--f-sans)" : "var(--f-mono)" }}>
            {plain
              ? `You stopped it after ${envelope.stepsExecuted} of ${envelope.stepsTotal} steps. What was done on the page stays done.`
              : `stopped by the author · ${envelope.stepsExecuted} / ${envelope.stepsTotal} executed`}
          </span>
        </div>
      )}
      {envelope && status !== "Cancelled" && (
        <div style={{ marginTop: 16, display: "flex", gap: 8, alignItems: "center" }}>
          <Pill tone={envelope.outcome === "ok" ? "ok" : "err"}>
            {envelope.outcome === "ok" ? (plain ? "Done" : "Passed") : plain ? "Stopped" : "Failed"}
          </Pill>
          <span style={{ fontSize: 11, color: "var(--text-3)", fontFamily: plain ? "var(--f-sans)" : "var(--f-mono)" }}>
            {plain
              ? envelope.outcome === "ok"
                ? `All ${envelope.stepsTotal} steps done.`
                : `Stopped after ${envelope.stepsExecuted} of ${envelope.stepsTotal} steps. Validate the functions, then try again.`
              : `${envelope.stepsExecuted} / ${envelope.stepsTotal} executed`}
          </span>
        </div>
      )}

      {forensics.data && <FailureSnapshot bundle={forensics.data} report={forensics.data.report} />}

      {!plain && rawLog.length > 0 && (
        <details style={{ marginTop: 16 }}>
          <summary style={{ cursor: "pointer", fontSize: 11, color: "var(--text-3)", fontFamily: "var(--f-mono)" }}>
            raw log ({rawLog.length} lines)
          </summary>
          <pre
            style={{
              margin: "8px 0 0",
              padding: 12,
              background: "var(--glass-1)",
              border: "1px solid var(--glass-stroke-2)",
              borderRadius: 8,
              fontFamily: "var(--f-mono)",
              fontSize: 11,
              maxHeight: 240,
              overflow: "auto",
              whiteSpace: "pre-wrap",
            }}
          >
            {rawLog.join("\n")}
          </pre>
        </details>
      )}
    </Section>
  );
}

function StepRow({ step, plain }: { step: StepResultBlob; plain?: boolean }) {
  const tone = step.status === "ok" ? "ok" : step.status === "failed" ? "err" : "neutral";
  if (plain)
    return (
      <div
        style={{
          display: "flex",
          gap: 12,
          alignItems: "flex-start",
          padding: "10px 14px",
          background: "var(--glass-1)",
          border: "1px solid var(--glass-stroke-2)",
          borderRadius: 8,
        }}
      >
        <Pill tone={tone}>{step.status === "ok" ? "done" : step.status === "failed" ? "didn't work" : step.status === "skipped" ? "not done" : "…"}</Pill>
        <div>
          <div style={{ fontSize: 13.5 }}>{humanName(step.call)}</div>
          {step.error && <div style={{ fontSize: 12, color: "#f0a89e", marginTop: 4 }}>{step.error.message}</div>}
        </div>
      </div>
    );
  return (
    <div
      style={{
        display: "grid",
        gridTemplateColumns: "auto 1fr auto",
        gap: 12,
        alignItems: "center",
        padding: "10px 14px",
        background: "var(--glass-1)",
        border: "1px solid var(--glass-stroke-2)",
        borderRadius: 8,
      }}
    >
      <Pill tone={tone}>{step.status}</Pill>
      <div>
        <div style={{ fontFamily: "var(--f-mono)", fontSize: 13 }}>
          {step.call} <span style={{ color: "var(--text-3)" }}>[{step.id}]</span>
        </div>
        {step.error && (
          <div style={{ fontSize: 12, color: "#f0a89e", marginTop: 4 }}>
            <b>{step.error.kind}:</b> {step.error.message}
            {step.error.pageUrl && (
              <div style={{ color: "var(--text-3)", marginTop: 2, wordBreak: "break-all" }}>
                on <code>{step.error.pageUrl}</code>
                {step.error.pageTitle ? ` — “${step.error.pageTitle}”` : ""}
              </div>
            )}
          </div>
        )}
      </div>
      {step.durationMs > 0 && (
        <span style={{ fontSize: 11, color: "var(--text-3)", fontFamily: "var(--f-mono)" }}>
          {step.durationMs}ms
        </span>
      )}
    </div>
  );
}

/**
 * The harness prints `__MZ_EVENT__ {...}` lines through Playwright's
 * reporter, which may prefix them with icons / paths / whitespace. Grep
 * for the sentinel anywhere on the line and parse the JSON that follows.
 * Non-matching lines return null and get shown only in the raw log.
 */
function parseMzEvent(line: string): LiveEvent | null {
  const idx = line.indexOf("__MZ_EVENT__ ");
  if (idx < 0) return null;
  const payload = line.slice(idx + "__MZ_EVENT__ ".length).trim();
  try {
    return JSON.parse(payload) as LiveEvent;
  } catch {
    return null;
  }
}

/**
 * Reconstruct a step list from the live event stream while the envelope
 * hasn't arrived yet. Once step-ok / step-failed appears, that's the final
 * per-step verdict; step-started alone becomes an "in progress" placeholder.
 */
function deriveStepsFromEvents(events: LiveEvent[]): StepResultBlob[] {
  const map = new Map<string, StepResultBlob>();
  for (const e of events) {
    if (!e.id) continue;
    if (e.type === "step-started") {
      if (!map.has(e.id)) {
        map.set(e.id, {
          id: e.id,
          call: e.call ?? "",
          status: "skipped",
          durationMs: 0,
          error: null,
        });
      }
    } else if (e.type === "step-ok" || e.type === "step-failed") {
      // e.error.kind is `string` on the wire (LiveEvent), but StepErrorKind
      // is the closed union documented in types.ts. Anything the harness
      // emits is already in that set — cast at this narrow boundary rather
      // than widening the whole StepResultBlob.
      const err: StepResultBlob["error"] = e.error
        ? { kind: e.error.kind as StepErrorKind, message: e.error.message }
        : null;
      map.set(e.id, {
        id: e.id,
        call: e.call ?? map.get(e.id)?.call ?? "",
        status: e.type === "step-ok" ? "ok" : "failed",
        durationMs: e.durationMs ?? 0,
        error: err,
      });
    }
  }
  return Array.from(map.values());
}

// ── Section helper (used by every pane below the prompt) ─────────────

function Section({
  title,
  badge,
  subtitle,
  children,
}: {
  title: string;
  badge?: string;
  subtitle?: string;
  children: React.ReactNode;
}) {
  return (
    <div style={{ marginTop: 32 }}>
      <div style={{ display: "flex", alignItems: "baseline", gap: 12, marginBottom: 12 }}>
        <div style={{ fontSize: 13, fontWeight: 500 }}>{title}</div>
        {badge && <Pill tone="neutral">{badge}</Pill>}
        {subtitle && <span style={{ fontSize: 11, color: "var(--text-3)", fontFamily: "var(--f-mono)" }}>{subtitle}</span>}
      </div>
      {children}
    </div>
  );
}

function parseBlob<T>(json: string | null | undefined): T | null {
  if (!json) return null;
  try {
    return JSON.parse(json) as T;
  } catch {
    return null;
  }
}

/** Exact LLM tokens and cost of this run, in one line (the full breakdown is in the usage panel). */
function RunCost({ id }: { id: string }) {
  const q = useSubjectUsage(id);
  const t = q.data?.totals;
  if (!t || t.calls === 0) return null;
  return (
    <span style={{ fontSize: 11, color: "var(--text-3)", fontFamily: "var(--f-mono)" }}
      title={`${fmtInt(t.input)} input + ${fmtInt(t.cacheRead)} cache read + ${fmtInt(t.cacheWrite)} cache write + ${fmtInt(t.output)} output; cost ${costNote(t)}`}>
      {fmtInt(t.total)} tokens · {fmtUsd(t.costUsd)}{t.unknownCostCalls ? "+?" : ""}
    </span>
  );
}
