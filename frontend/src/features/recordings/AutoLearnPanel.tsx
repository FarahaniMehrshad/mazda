import {
  useEffect,
  useMemo,
  useRef,
  useState,
  type CSSProperties,
} from "react";
import { BtnGhost, BtnPrimary, Pill } from "@/shared/components/Primitives";
import { Select } from "@/shared/components/Select";
import { ApiError } from "@/shared/api/client";
import type {
  AutoLearnApplyResultDto,
  AutoLearnRunDto,
  AutoLearnSectionDto,
  AutoLearnSectionOutcome,
  RecordingProposalDto,
} from "@/shared/api/types";
import { fmtUsd } from "@/features/usage/api";
import {
  Field,
  ProposalReview,
  RecordingFeed,
  Toggle,
  inputStyle,
} from "./LearnPage";
import { useRecordings } from "./api";
import { useUsableFunctions, type UsableFunctionDto } from "./autolearnApi";
import {
  autolearnApi,
  useApplyAutoLearn,
  useAutoLearnRuns,
  useRefreshAutoLearn,
  useStartAutoLearn,
  useStopAutoLearn,
} from "./autolearnApi";

/**
 * "Learn automatically".
 *
 * 1. The author accepts responsibility (Mazda blocks nothing but leaving the
 *    app's sites) and picks how many minutes Mazda may explore.
 * 2. The agent (Claude Code or Codex, as chosen in Settings) explores the
 *    attached tab freely, one section at a time:
 *    an area of the app and one intent. Each section is its own small
 *    recording, split into parts when it grows, and analyzed on its own
 *    while exploring goes on.
 * 3. The results come grouped by area; the author reviews each proposal, or
 *    applies an area, or all of them.
 */
export function AutoLearnPanel({
  sigId,
  attached,
  attachedOrigin,
  onApplied,
  plain,
}: {
  sigId: string;
  attached: boolean;
  attachedOrigin: string;
  onApplied: (msg: string) => void;
  /** AutoPilot: no agent log, costs, sites or apply buttons; what is learned is applied by itself. */
  plain?: boolean;
}) {
  const runs = useAutoLearnRuns(sigId);
  const list = runs.data ?? [];
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [creating, setCreating] = useState(false);
  const run = creating
    ? null
    : (list.find((r) => r.id === selectedId) ?? list[0] ?? null);
  const anyLive = list.some((r) => r.live);

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 18 }}>
      {list.length > 0 && (
        <div
          style={{
            display: "flex",
            gap: 10,
            alignItems: "center",
            flexWrap: "wrap",
          }}
        >
          <div className="mz-eyebrow">RUN</div>
          <div style={{ minWidth: 340 }}>
            <Select
              value={run?.id ?? ""}
              placeholder="New run"
              ariaLabel="Auto-learn run"
              options={list.map((r) => ({
                value: r.id,
                label: `${new Date(r.createdAt).toLocaleString()} · ${r.budgetMinutes} min · ${r.status} · ${r.sections.length} section(s)`,
              }))}
              onChange={(v) => {
                setCreating(false);
                setSelectedId(v);
              }}
            />
          </div>
          {!creating && (
            <BtnGhost onClick={() => setCreating(true)} disabled={anyLive}>
              + New run
            </BtnGhost>
          )}
        </div>
      )}

      {runs.isLoading ? (
        <div style={{ fontSize: 12, color: "var(--text-3)" }}>Loading…</div>
      ) : !run ? (
        <SetupCard
          sigId={sigId}
          attached={attached}
          attachedOrigin={attachedOrigin}
          plain={plain}
          onStarted={(r) => {
            setCreating(false);
            setSelectedId(r.id);
          }}
          onCancel={list.length > 0 ? () => setCreating(false) : undefined}
        />
      ) : (
        <RunView key={run.id} sigId={sigId} run={run} onApplied={onApplied} plain={plain} />
      )}
    </div>
  );
}

// ── 1. Setup: accept responsibility, pick the minutes ─────────────────

const MINUTE_PRESETS = [5, 10, 20, 30];
// Mirrors AutoLearnRun.MaxFocus on the server.
const MAX_FOCUS = 4000;

function SetupCard({
  sigId,
  attached,
  attachedOrigin,
  onStarted,
  onCancel,
  plain,
}: {
  sigId: string;
  attached: boolean;
  attachedOrigin: string;
  onStarted: (run: AutoLearnRunDto) => void;
  onCancel?: () => void;
  plain?: boolean;
}) {
  const start = useStartAutoLearn(sigId);
  const [accepted, setAccepted] = useState(false);
  const [minutes, setMinutes] = useState(10);
  const [origins, setOrigins] = useState(attachedOrigin);
  const [focus, setFocus] = useState("");
  const [err, setErr] = useState<string | null>(null);
  useEffect(() => {
    if (!origins && attachedOrigin) setOrigins(attachedOrigin);
  }, [attachedOrigin]); // eslint-disable-line react-hooks/exhaustive-deps

  const valid = Number.isInteger(minutes) && minutes >= 1 && minutes <= 120;

  const onStart = async () => {
    setErr(null);
    try {
      const r = await start.mutateAsync({
        minutes,
        focus: focus.trim() || undefined,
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

  return (
    <div
      className="mz-glass"
      style={{
        padding: 20,
        display: "flex",
        flexDirection: "column",
        gap: 16,
        maxWidth: 780,
      }}
    >
      <div className="mz-eyebrow">LET MAZDA EXPLORE</div>
      <div style={{ fontSize: 13, color: "var(--text-3)", lineHeight: 1.55 }}>
        {plain ? (
          "Open your app in the attached Chrome tab, signed in. Mazda then tries it by itself for the time you " +
          "pick, one part of the app at a time, and learns from everything it does."
        ) : (
          <>
            Open the app you want learned in your attached tab, signed in. Claude
            Code or Codex (whichever Settings uses) then explores it on its own for the time you pick. It works one
            section at a time (an area of the app and one thing to try there), and
            each section becomes its own small recording that Mazda analyzes as it
            goes. Afterwards you review what it learned, grouped by area.
          </>
        )}
      </div>

      <div style={warnBox}>
        <div style={{ fontWeight: 600, color: "#f1d18a", fontSize: 13 }}>
          ⚠ Mazda will really use this app
        </div>
        <ul style={{ margin: 0, paddingLeft: 18, display: "grid", gap: 4 }}>
          <li>
            It clicks, types, submits and <b>deletes</b> whatever it needs to
            learn. Depending on the app, that can include paying, sending
            messages, changing settings or signing out.
          </li>
          <li>
            Confirmation dialogs (“Are you sure?”) are accepted. Mazda does
            not block any action; it only keeps the tab on the sites below.
          </li>
          <li>
            Use a test account and test data, never production data you
            care about.
          </li>
          <li>
            Don't use the tab while Mazda works in it: your clicks would end up
            in its recordings.
          </li>
        </ul>
        <Toggle checked={accepted} onChange={setAccepted}>
          <span style={{ color: "var(--text-1)" }}>
            I understand, and I take responsibility for everything Mazda does in
            this app.
          </span>
        </Toggle>
      </div>

      <Field label="How long may Mazda explore?">
        <div
          style={{
            display: "flex",
            gap: 8,
            alignItems: "center",
            flexWrap: "wrap",
          }}
        >
          {MINUTE_PRESETS.map((m) =>
            m === minutes ? (
              <BtnPrimary key={m} onClick={() => setMinutes(m)}>
                {m} min
              </BtnPrimary>
            ) : (
              <BtnGhost key={m} onClick={() => setMinutes(m)}>
                {m} min
              </BtnGhost>
            ),
          )}
          <input
            type="number"
            min={1}
            max={120}
            value={minutes}
            aria-label="Minutes"
            onChange={(e) => setMinutes(Math.round(Number(e.target.value)))}
            style={{ ...inputStyle, width: 90 }}
          />
          <span style={{ fontSize: 12, color: "var(--text-3)" }}>minutes</span>
        </div>
      </Field>

      <Field
        label="Focus (optional)"
        hint="What to explore, and what to leave alone. The explorer reads this as written, line breaks included."
      >
        <textarea
          value={focus}
          onChange={(e) => setFocus(e.target.value)}
          rows={5}
          maxLength={MAX_FOCUS}
          placeholder={
            "e.g.\nExplore the settings pages: profile, notifications, billing.\nSkip the admin area and the help center."
          }
          style={{
            ...inputStyle,
            fontFamily: "var(--f-sans)",
            resize: "vertical",
            minHeight: 100,
          }}
        />
      </Field>
      <ReusedFunctions sigId={sigId} plain={plain} />
      {!plain && (
        <Field
          label="The app's sites"
          hint="Mazda never follows links away from these (space or comma separated)."
        >
          <input
            value={origins}
            onChange={(e) => setOrigins(e.target.value)}
            style={inputStyle}
          />
        </Field>
      )}

      {!attached && (
        <Pill tone="warn">
          Attach a tab from the browser chip in the top bar first.
        </Pill>
      )}
      {err && <Pill tone="err">{err}</Pill>}
      <div style={{ display: "flex", gap: 10, alignItems: "center" }}>
        <BtnPrimary
          onClick={onStart}
          disabled={!attached || !accepted || !valid || start.isPending}
        >
          {start.isPending ? "Starting…" : `▶ Explore for ${minutes} min`}
        </BtnPrimary>
        {onCancel && <BtnGhost onClick={onCancel}>Cancel</BtnGhost>}
      </div>
      <div style={{ fontSize: 11, color: "var(--text-4)", lineHeight: 1.5 }}>
        Needs the Claude Code or Codex provider and the bridge running. Each section
        costs a few cents for the agent, plus its analysis; both show in Usage.
      </div>
    </div>
  );
}

// ── 2./3. Exploring, then the results by area ─────────────────────────

interface FeedLine {
  key: string;
  kind: "tool" | "text" | "info" | "limit" | "section" | "split" | "function";
  text: string;
  ok: boolean;
}

const OUTCOME_TONE: Record<
  AutoLearnSectionOutcome,
  "neutral" | "ok" | "warn" | "err" | "info"
> = {
  Open: "info",
  Learned: "ok",
  Partial: "warn",
  Failed: "err",
  CutShort: "neutral",
};

const OUTCOME_LABEL: Record<AutoLearnSectionOutcome, string> = {
  Open: "recording…",
  Learned: "learned",
  Partial: "partly",
  Failed: "failed",
  CutShort: "cut short",
};

const STOP_REASON: Record<string, string> = {
  Time: "The time was up.",
  Covered: "The agent found nothing left to try.",
  User: "You stopped it.",
  Error: "It stopped on an error.",
  UsageLimit: "The agent's 5-hour usage reached the limit set in Settings.",
};

function RunView({
  sigId,
  run,
  onApplied,
  plain,
}: {
  sigId: string;
  run: AutoLearnRunDto;
  onApplied: (msg: string) => void;
  plain?: boolean;
}) {
  const stop = useStopAutoLearn(sigId);
  const apply = useApplyAutoLearn(sigId);
  const refresh = useRefreshAutoLearn(sigId);
  const recordings = useRecordings(sigId);
  const [lines, setLines] = useState<FeedLine[]>([]);
  const [liveRecording, setLiveRecording] = useState<string | null>(null);
  /** The agent CLI's latest 5-hour usage report, while the run is live. */
  const [cliUsage, setCliUsage] = useState<string | null>(null);
  const [err, setErr] = useState<string | null>(null);
  const [reviewing, setReviewing] = useState<{
    label: string;
    proposal: RecordingProposalDto;
  } | null>(null);
  const [openingId, setOpeningId] = useState<string | null>(null);
  const live = run.live && (run.status === "Running" || run.status === "Analyzing");
  const exploring = run.live && run.status === "Running";
  const now = useNow(exploring);

  useEffect(() => {
    if (!live) return;
    const es = new EventSource(`/api/autolearn/${run.id}/stream`);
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
      const i = line.indexOf("__MZ_AL__ ");
      if (i < 0) return;
      let e: any; // eslint-disable-line @typescript-eslint/no-explicit-any
      try {
        e = JSON.parse(line.slice(i + 10));
      } catch {
        return;
      }
      const key = `${e.at}|${e.type}|${e.text ?? e.args ?? e.sectionId ?? ""}`;
      if (seen.has(key)) return;
      seen.add(key);
      switch (e.type) {
        case "section-started":
          setLiveRecording(e.recordingId);
          add({
            key,
            kind: "section",
            ok: true,
            text: `#${e.ordinal + 1} ${e.area}: ${e.intent}${e.part > 1 ? ` (part ${e.part})` : ""}`,
          });
          refresh();
          break;
        case "section-finished":
          setLiveRecording(null);
          refresh();
          break;
        case "rollover":
          add({
            key,
            kind: "split",
            ok: true,
            text: `size limit (${e.reason}): continuing as part ${e.part}`,
          });
          break;
        case "analysis":
        case "exploring-finished":
        case "call-finished":
          refresh();
          break;
        case "applied": // AutoPilot applied what the run learned
        case "run-finished":
          refresh();
          recordings.refetch();
          break;
        case "functions-available":
          add({
            key,
            kind: "info",
            ok: true,
            text: `Can use ${e.count} function${e.count === 1 ? "" : "s"} Mazda already has, from ${(e.signatures ?? [])
              .map((x: { name: string }) => x.name)
              .join(", ")}`,
          });
          break;
        case "function-run":
          add({
            key,
            kind: "function",
            ok: !!e.ok,
            text: `used ${e.function}${e.args && e.args !== "{}" ? ` ${e.args}` : ""} (not recorded)${e.ok ? "" : ` — ${e.error ?? "failed"}`}`,
          });
          break;
        case "covered":
          add({ key, kind: "info", ok: true, text: `Nothing left to try: ${e.reason}` });
          break;
        case "claude-usage":
          setCliUsage(e.text);
          break;
        case "tool":
          add({
            key,
            kind: "tool",
            ok: !!e.ok,
            text: `${e.tool} ${e.args ?? ""}${e.ok ? "" : ` — ${e.detail}`}`,
          });
          break;
        case "agent":
          if (e.kind === "text" || e.kind === "info")
            add({ key, kind: e.kind, ok: !e.isError, text: e.text });
          break;
        case "limit":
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

  const appliedRecordings = useMemo(
    () =>
      new Set(
        (recordings.data ?? []).filter((r) => r.appliedAt).map((r) => r.id),
      ),
    [recordings.data],
  );
  const canApply = (s: AutoLearnSectionDto) =>
    s.analysis === "Ready" && !!s.recordingId && !appliedRecordings.has(s.recordingId);
  const ready = run.sections.filter(canApply);
  const areas = useMemo(() => groupByArea(run.sections), [run.sections]);
  const current = run.sections.find((s) => s.outcome === "Open") ?? null;
  const recordingId = liveRecording ?? current?.recordingId ?? null;
  const analyzing = run.sections.filter(
    (s) => s.analysis === "Queued" || s.analysis === "Running",
  ).length;
  const left = Math.max(0, new Date(run.deadline).getTime() - now);

  const onStop = async () => {
    setErr(null);
    try {
      await stop.mutateAsync(run.id);
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : String(e));
    }
  };

  const onReview = async (s: AutoLearnSectionDto) => {
    if (!s.recordingId) return;
    setErr(null);
    setOpeningId(s.id);
    try {
      setReviewing({
        label: `${s.area}: ${s.intent}`,
        proposal: await autolearnApi.proposal(s.recordingId),
      });
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : String(e));
    } finally {
      setOpeningId(null);
    }
  };

  const onApply = async (area?: string) => {
    setErr(null);
    try {
      const r = await apply.mutateAsync({ id: run.id, area });
      refresh();
      recordings.refetch();
      onApplied(describeApply(r, area));
    } catch (e) {
      setErr(e instanceof ApiError ? e.message : String(e));
    }
  };

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 16 }}>
      <div
        className="mz-glass"
        style={{
          padding: 16,
          display: "flex",
          gap: 12,
          alignItems: "center",
          flexWrap: "wrap",
        }}
      >
        <Pill
          tone={
            run.status === "Completed"
              ? "ok"
              : run.status === "Running" || run.status === "Analyzing"
                ? "info"
                : run.status === "Failed"
                  ? "err"
                  : "neutral"
          }
        >
          {run.status === "Running" ? "exploring" : run.status.toLowerCase()}
        </Pill>
        {exploring ? (
          <span
            style={{ fontFamily: "var(--f-mono)", fontSize: 15 }}
            title="Time left for exploring"
          >
            {fmtClock(left)} left
          </span>
        ) : (
          <span style={{ fontSize: 13, color: "var(--text-3)" }}>
            {run.budgetMinutes} min budget
            {run.stopReason !== "None" && STOP_REASON[run.stopReason]
              ? ` · ${STOP_REASON[run.stopReason]}`
              : ""}
          </span>
        )}
        <span style={{ fontSize: 13 }}>
          {plural(run.sections.length, "section")} in {plural(areas.length, "area")}
        </span>
        {analyzing > 0 && <Pill tone="info">{plain ? "learning…" : `analyzing ${analyzing}…`}</Pill>}
        {!plain && run.costUsd > 0 && <Pill>agent {fmtUsd(run.costUsd)}</Pill>}
        {!plain && live && cliUsage && (
          <span style={{ fontSize: 12, color: "var(--text-3)" }}>{cliUsage}</span>
        )}
        <span style={{ flex: 1 }} />
        {err && <Pill tone="err">{err}</Pill>}
        {live && (
          <BtnGhost onClick={onStop} disabled={stop.isPending}>
            {stop.isPending ? "Stopping…" : "■ Stop"}
          </BtnGhost>
        )}
        {/* AutoPilot applies by itself when the run ends; the button stays only for what is left over. */}
        {(!plain || (!live && ready.length > 0)) && (
          <BtnPrimary
            onClick={() => onApply()}
            disabled={ready.length === 0 || apply.isPending}
          >
            {apply.isPending ? "Applying…" : plain ? "Use what it learned" : `Apply all (${ready.length})`}
          </BtnPrimary>
        )}
      </div>
      {run.error && <Pill tone="err">{run.error}</Pill>}
      {run.focus && (
        <div
          style={{ fontSize: 12, color: "var(--text-3)", whiteSpace: "pre-wrap" }}
        >
          Focus: {run.focus}
        </div>
      )}

      {exploring && plain && (
        <div style={{ display: "flex", flexDirection: "column", gap: 10 }}>
          <div style={{ fontSize: 13, color: "var(--text-2)" }}>
            {current ? `Now trying: ${current.area} — ${current.intent}` : "Choosing what to try next…"}
          </div>
          {recordingId && (
            <RecordingFeed key={recordingId} recordingId={recordingId} plain onEnd={() => setTimeout(refresh, 300)} />
          )}
        </div>
      )}

      {exploring && !plain && (
        <div
          style={{
            display: "grid",
            gridTemplateColumns: "minmax(320px, 1fr) minmax(360px, 1.2fr)",
            gap: 16,
            alignItems: "start",
          }}
        >
          <AgentFeed
            title={
              current
                ? `NOW · ${current.area}: ${current.intent}${current.part > 1 ? ` (part ${current.part})` : ""}`
                : "AGENT · picking the next section"
            }
            lines={lines.slice(-80)}
          />
          {recordingId ? (
            <RecordingFeed
              key={recordingId}
              recordingId={recordingId}
              onEnd={() => setTimeout(refresh, 300)}
            />
          ) : (
            <div
              className="mz-glass"
              style={{ padding: 16, fontSize: 12, color: "var(--text-4)" }}
            >
              The recorder starts when the agent begins a section.
            </div>
          )}
        </div>
      )}

      {areas.length === 0 && !exploring && (
        <div style={{ fontSize: 12, color: "var(--text-3)" }}>
          No section was recorded.
        </div>
      )}
      {areas.map((a) => {
        const applicable = a.sections.filter(canApply).length;
        return (
          <div
            key={a.key}
            className="mz-glass"
            style={{ padding: 0, overflow: "hidden" }}
          >
            <div
              style={{
                padding: "12px 16px",
                borderBottom: "1px solid var(--glass-stroke)",
                display: "flex",
                gap: 10,
                alignItems: "center",
                flexWrap: "wrap",
              }}
            >
              <div className="mz-eyebrow">{a.name}</div>
              <span style={{ fontSize: 11.5, color: "var(--text-4)" }}>
                {plural(a.sections.length, "section")}
              </span>
              <span style={{ flex: 1 }} />
              {!plain && applicable > 0 && (
                <BtnGhost
                  onClick={() => onApply(a.name)}
                  disabled={apply.isPending}
                >
                  Apply area ({applicable})
                </BtnGhost>
              )}
            </div>
            {a.sections.map((s) => (
              <SectionRow
                key={s.id}
                section={s}
                applied={!!s.recordingId && appliedRecordings.has(s.recordingId)}
                opening={openingId === s.id}
                onReview={() => onReview(s)}
                plain={plain}
              />
            ))}
          </div>
        );
      })}

      {!plain && !live && run.sections.length > 0 && (
        <div style={{ fontSize: 12, color: "var(--text-3)", lineHeight: 1.55 }}>
          Each section has its own recording in “Watch me” (marked <b>auto</b>),
          where you can look at its episodes or analyze it again. Sections that
          failed or did nothing are kept out of function generation.
        </div>
      )}

      {reviewing && (
        <ProposalReview
          sigId={sigId}
          label={reviewing.label}
          fresh={false}
          proposal={reviewing.proposal}
          onClose={() => setReviewing(null)}
          onApplied={(msg) => {
            setReviewing(null);
            refresh();
            recordings.refetch();
            onApplied(msg);
          }}
        />
      )}
    </div>
  );
}

function SectionRow({
  section: s,
  applied,
  opening,
  onReview,
  plain,
}: {
  section: AutoLearnSectionDto;
  applied: boolean;
  opening: boolean;
  onReview: () => void;
  plain?: boolean;
}) {
  if (plain) {
    const state = applied
      ? { tone: "ok" as const, text: "Learned" }
      : s.analysis === "Queued" || s.analysis === "Running"
        ? { tone: "info" as const, text: "Learning…" }
        : s.analysis === "Failed"
          ? { tone: "err" as const, text: "Couldn't learn" }
          : null;
    return (
      <div style={{ padding: "12px 16px", borderBottom: "1px solid var(--glass-stroke)", display: "flex", flexDirection: "column", gap: 6 }}>
        <div style={{ display: "flex", gap: 8, alignItems: "center", flexWrap: "wrap" }}>
          <span style={{ fontSize: 13.5, flex: 1, minWidth: 180 }}>{s.intent}</span>
          {state && <Pill tone={state.tone}>{state.text}</Pill>}
        </div>
        {s.learned && <div style={{ fontSize: 12, color: "var(--text-2)", lineHeight: 1.5 }}>{s.learned}</div>}
      </div>
    );
  }
  return (
    <div
      style={{
        padding: "12px 16px",
        borderBottom: "1px solid var(--glass-stroke)",
        display: "flex",
        flexDirection: "column",
        gap: 6,
      }}
    >
      <div
        style={{
          display: "flex",
          gap: 8,
          alignItems: "center",
          flexWrap: "wrap",
        }}
      >
        <span
          style={{
            fontFamily: "var(--f-mono)",
            fontSize: 11,
            color: "var(--text-4)",
          }}
        >
          #{s.ordinal + 1}
        </span>
        <span style={{ fontSize: 13.5, flex: 1, minWidth: 180 }}>
          {s.intent}
          {s.part > 1 && (
            <span style={{ color: "var(--text-4)" }}> · part {s.part}</span>
          )}
        </span>
        <Pill tone={OUTCOME_TONE[s.outcome]}>{OUTCOME_LABEL[s.outcome]}</Pill>
        {s.actionCount > 0 && <Pill>{plural(s.actionCount, "action")}</Pill>}
      </div>
      {s.learned && (
        <div style={{ fontSize: 12, color: "var(--text-2)", lineHeight: 1.5 }}>
          → {s.learned}
        </div>
      )}
      {s.summary && s.summary !== s.learned && (
        <div style={{ fontSize: 12, color: "var(--text-3)", lineHeight: 1.5 }}>
          {s.summary}
        </div>
      )}
      {s.note && (
        <div style={{ fontSize: 11.5, color: "var(--text-4)" }}>{s.note}</div>
      )}
      {(s.analysis !== "None" || s.analysisError) && (
        <div style={{ display: "flex", gap: 10, alignItems: "center" }}>
          {s.analysis === "Queued" && <Pill>analysis queued</Pill>}
          {s.analysis === "Running" && <Pill tone="info">analyzing…</Pill>}
          {s.analysis === "Failed" && <Pill tone="err">analysis failed</Pill>}
          {s.analysis === "Ready" &&
            (applied ? (
              <>
                <Pill tone="ok">applied</Pill>
                <BtnGhost onClick={onReview} disabled={opening}>
                  {opening ? "Opening…" : "View proposal"}
                </BtnGhost>
              </>
            ) : (
              <BtnPrimary onClick={onReview} disabled={opening}>
                {opening ? "Opening…" : "Review proposal"}
              </BtnPrimary>
            ))}
          {s.analysisError && (
            <span style={{ fontSize: 11.5, color: "var(--text-4)" }}>
              {s.analysisError}
            </span>
          )}
        </div>
      )}
    </div>
  );
}

function AgentFeed({ title, lines }: { title: string; lines: FeedLine[] }) {
  const bottomRef = useRef<HTMLDivElement | null>(null);
  useEffect(() => {
    bottomRef.current?.scrollIntoView({ block: "nearest" });
  }, [lines.length]);
  const color: Record<FeedLine["kind"], string> = {
    tool: "var(--text-1)",
    text: "var(--text-3)",
    info: "#f1d18a",
    limit: "#f1d18a",
    section: "#a8e6c4",
    split: "#9cc7f0",
    function: "#c9b6f2",
  };
  return (
    <div className="mz-glass" style={{ padding: 0, overflow: "hidden" }}>
      <div
        style={{
          padding: "12px 16px",
          borderBottom: "1px solid var(--glass-stroke)",
        }}
      >
        <div className="mz-eyebrow">{title}</div>
      </div>
      <div
        className="mz-scroll"
        style={{ maxHeight: 320, overflow: "auto", padding: "6px 0" }}
      >
        {lines.length === 0 && (
          <div style={{ padding: 16, fontSize: 12, color: "var(--text-4)" }}>
            Starting the agent…
          </div>
        )}
        {lines.map((l) => (
          <div key={l.key} style={lineStyle}>
            <span
              style={{
                color: (l.kind === "tool" || l.kind === "function") && !l.ok ? "#f0a89e" : color[l.kind],
                fontWeight: l.kind === "section" ? 600 : 400,
              }}
            >
              {l.kind === "tool" ? "▸ " : l.kind === "section" ? "■ " : l.kind === "function" ? "ƒ " : ""}
              {l.text}
            </span>
          </div>
        ))}
        <div ref={bottomRef} />
      </div>
    </div>
  );
}

// ── Helpers ──────────────────────────────────────────────────────────

function groupByArea(sections: AutoLearnSectionDto[]) {
  const map = new Map<string, { key: string; name: string; sections: AutoLearnSectionDto[] }>();
  for (const s of [...sections].sort((a, b) => a.ordinal - b.ordinal)) {
    const key = s.area.trim().toLowerCase();
    const g = map.get(key) ?? { key, name: s.area.trim(), sections: [] };
    g.sections.push(s);
    map.set(key, g);
  }
  return [...map.values()];
}

function describeApply(r: AutoLearnApplyResultDto, area?: string) {
  const parts = [
    `${r.applied} proposal(s) applied${area ? ` from “${area}”` : ""}`,
    `${r.addedElements} element(s) added`,
    `${r.enrichedElements} enriched`,
    `${r.addedNodes} flow state(s) and ${r.addedEdges} transition(s) added`,
  ];
  if (r.functionsStale) parts.push("the functions should be regenerated");
  if (r.errors.length) parts.push(`skipped: ${r.errors.join("; ")}`);
  return parts.join(", ") + ".";
}

/** The current time, ticking every second while `on`. */
function useNow(on: boolean) {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    if (!on) return;
    const t = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(t);
  }, [on]);
  return now;
}

function plural(n: number, word: string) {
  return `${n} ${word}${n === 1 ? "" : "s"}`;
}

function fmtClock(ms: number) {
  const s = Math.round(ms / 1000);
  return `${Math.floor(s / 60)}:${String(s % 60).padStart(2, "0")}`;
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

const lineStyle: CSSProperties = {
  padding: "6px 16px",
  borderBottom: "1px solid var(--glass-stroke)",
  fontSize: 12,
  lineHeight: 1.45,
  whiteSpace: "pre-wrap",
  wordBreak: "break-word",
};

/**
 * The functions other signatures of this app already have. The explorer uses
 * them to set the page up (create what it explores) instead of learning them
 * again, and building functions does not write them again.
 */
function ReusedFunctions({ sigId, plain }: { sigId: string; plain?: boolean }) {
  const usable = useUsableFunctions(sigId);
  const [open, setOpen] = useState(false);
  const fns = usable.data ?? [];
  if (fns.length === 0) return null;
  const groups: { signature: string; path: string; fns: UsableFunctionDto[] }[] = [];
  for (const f of fns) {
    const g = groups.find((x) => x.signature === f.signature && x.path === f.path);
    if (g) g.fns.push(f);
    else groups.push({ signature: f.signature, path: f.path, fns: [f] });
  }
  const shown = open ? groups : groups.slice(0, 3);
  const short = (name: string) => name.slice(name.lastIndexOf(".") + 1);
  return (
    <div
      style={{
        fontSize: 12,
        color: "var(--text-3)",
        lineHeight: 1.5,
        padding: "10px 12px",
        border: "1px solid var(--glass-stroke-2)",
        borderRadius: 10,
      }}
    >
      <div style={{ color: "var(--text-2)", marginBottom: 6 }}>
        {plain
          ? `Mazda already knows ${fns.length} thing${fns.length === 1 ? "" : "s"} elsewhere in this app. It uses them to get the page ready and does not learn them again:`
          : `The explorer can use ${fns.length} function${fns.length === 1 ? "" : "s"} Mazda already has elsewhere in this app (use_function, not recorded); building functions will not write them again:`}
      </div>
      {shown.map((g) => (
        <div key={`${g.path}/${g.signature}`} style={{ marginTop: 3 }}>
          <span style={{ color: "var(--text-1)" }}>{g.signature}</span>
          {g.path && <span style={{ color: "var(--text-4)" }}> · {g.path}</span>}
          <span>: </span>
          {g.fns.map((f, i) => (
            <span key={f.name} title={f.description}>
              {i > 0 && ", "}
              {short(f.name)}
            </span>
          ))}
        </div>
      ))}
      {groups.length > 3 && (
        <button
          type="button"
          onClick={() => setOpen((o) => !o)}
          style={{ marginTop: 6, background: "none", border: 0, padding: 0, color: "var(--accent, #ea7028)", cursor: "pointer", fontSize: 12 }}
        >
          {open ? "Show fewer" : `Show all ${groups.length}`}
        </button>
      )}
    </div>
  );
}
