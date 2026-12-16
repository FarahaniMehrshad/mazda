import { useEffect, useState } from "react";
import type { ProgressStepDto } from "@/shared/api/types";
import { formatElapsed } from "@/shared/components/LlmActivityBar";

/** A step a job goes through, before it has started. */
export interface PlannedStep {
  key: string;
  text: string;
  /** Seconds after which a running step adds `slowNote`. */
  slowAfter?: number;
  slowNote?: string;
}

/**
 * A long job, step by step: what is done (and what it found), what is
 * happening now and for how long, and what comes next. The server reports the
 * steps; only the clock ticks here. Reported steps not in `planned` (such as
 * "waiting for its turn") are shown before the planned ones. A planned step
 * the job went past without doing reads "Not needed".
 */
export function ProgressSteps({
  steps,
  planned,
  running,
  layout = "column",
}: {
  steps: ProgressStepDto[];
  planned: PlannedStep[];
  running: boolean;
  /** column: one step per line. row: steps side by side, joined by a line (full-width panels). */
  layout?: "column" | "row";
}) {
  const [now, setNow] = useState(() => Date.now());
  const open = running && steps.some((s) => !s.endedAt);
  useEffect(() => {
    if (!open) return;
    const t = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(t);
  }, [open]);

  const byKey = new Map(steps.map((s) => [s.key, s]));
  const plannedKeys = new Set(planned.map((p) => p.key));
  const lastReached = Math.max(-1, ...planned.map((p, i) => (byKey.has(p.key) ? i : -1)));
  const rows: { key: string; text: string; plan: PlannedStep | null; step: ProgressStepDto | null; skipped: boolean }[] = [
    ...steps.filter((s) => !plannedKeys.has(s.key)).map((s) => ({ key: s.key, text: s.text, plan: null, step: s, skipped: false })),
    ...planned.map((p, i) => {
      const step = byKey.get(p.key) ?? null;
      return { key: p.key, text: p.text, plan: p, step, skipped: !step && i < lastReached };
    }),
  ];
  const failed = steps.some((s) => s.failed);

  const horizontal = layout === "row";
  return (
    <div
      role="status"
      aria-live="polite"
      style={horizontal
        ? { display: "grid", gridTemplateColumns: `repeat(${rows.length}, minmax(0, 1fr))`, columnGap: 0 }
        : { display: "flex", flexDirection: "column", gap: 8 }}
    >
      {rows.map((row, i) => {
        const step = row.step;
        const current = !!step && !step.endedAt && running;
        const done = !!step && !!step.endedAt && !step.failed;
        const pending = !step;
        const secs = step ? ((step.endedAt ? Date.parse(step.endedAt) : now) - Date.parse(step.startedAt)) / 1000 : 0;
        const mark = step?.failed ? "✕" : done ? "✓" : row.skipped ? "–" : current ? "" : String(i + 1);
        const color = step?.failed
          ? "#f0a89e"
          : done
            ? "var(--ok, #7fd1a3)"
            : current
              ? "var(--accent, #ea7028)"
              : "var(--text-4)";
        const dim = row.skipped ? 0.45 : pending ? (failed || !running ? 0.45 : 0.6) : 1;
        const marker = (
          <span
            aria-hidden
            className={current ? "mz-thinking-dot" : undefined}
            style={{
              flex: "0 0 auto",
              width: 20,
              height: 20,
              borderRadius: 10,
              display: "grid",
              placeItems: "center",
              fontSize: 10.5,
              fontWeight: 700,
              color: current ? "#fff" : color,
              background: current ? color : "transparent",
              border: `1.5px solid ${color}`,
              boxShadow: current ? `0 0 8px ${color}` : undefined,
            }}
          >
            {mark}
          </span>
        );
        const title = (
          <div style={{ display: "flex", gap: 8, alignItems: "baseline" }}>
            <span style={{ fontSize: 12.5, color: pending ? "var(--text-3)" : "var(--text-1)", fontWeight: current ? 600 : 400, flex: 1 }}>
              {step ? step.text : row.text}
              {current && "…"}
              {row.skipped && <span style={{ color: "var(--text-4)" }}> · not needed</span>}
            </span>
            {step && (current || secs >= 1) && (
              <span style={{ fontSize: 11, color: "var(--text-3)", fontVariantNumeric: "tabular-nums", whiteSpace: "nowrap" }}>{formatElapsed(secs)}</span>
            )}
          </div>
        );
        const notes = (
          <>
            {step?.detail && (
              <div style={{ fontSize: 11.5, color: step.failed ? "#f0a89e" : "var(--text-3)", lineHeight: 1.45, marginTop: 3, whiteSpace: "pre-wrap" }}>
                {step.detail}
              </div>
            )}
            {current && row.plan?.slowAfter && row.plan.slowNote && secs >= row.plan.slowAfter && (
              <div style={{ fontSize: 11.5, color: "var(--text-4)", lineHeight: 1.45, marginTop: 3 }}>{row.plan.slowNote}</div>
            )}
          </>
        );

        if (horizontal) {
          // Marker on a line that runs on to the next step; text under it.
          const lineColor = done || row.skipped ? "var(--ok, #7fd1a3)" : "var(--glass-stroke-2)";
          return (
            <div key={row.key} style={{ opacity: dim, minWidth: 0, paddingRight: 16 }}>
              <div style={{ display: "flex", alignItems: "center", gap: 8, marginBottom: 8, marginRight: -16 }}>
                {marker}
                {i < rows.length - 1 && <span aria-hidden style={{ flex: 1, height: 1.5, background: lineColor, opacity: 0.7 }} />}
              </div>
              {title}
              {notes}
            </div>
          );
        }
        return (
          <div key={row.key} style={{ display: "flex", gap: 10, alignItems: "flex-start", opacity: dim }}>
            <span style={{ marginTop: 1 }}>{marker}</span>
            <div style={{ flex: 1, minWidth: 0, textAlign: "left" }}>
              {title}
              {notes}
            </div>
          </div>
        );
      })}
    </div>
  );
}
