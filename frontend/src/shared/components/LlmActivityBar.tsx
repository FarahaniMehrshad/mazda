import { useEffect, useState } from "react";
import { useIsMutating, useQuery } from "@tanstack/react-query";
import { api } from "@/shared/api/client";
import { useAuth } from "@/features/auth/useAuth";

/** One LLM call Mazda is waiting on (GET /api/usage/activity). */
interface LlmActivityCall {
  id: string;
  kind: string;
  subjectId: string | null;
  subjectLabel: string;
  purpose: string;
  provider: string;
  model: string;
  startedAt: string;
  endedAt: string | null;
  ok: boolean | null;
  timeoutSeconds: number;
}

/** What each call does, in words a non-developer understands. */
const PURPOSE: Record<string, string> = {
  "analyze recording": "Learning from your recording",
  "generate catalogue": "Building the functions",
  "repair catalogue": "Checking and fixing the functions",
  plan: "Working out a plan",
  "build state": "Reading what is on the page",
  "fix function": "Fixing a function",
  "analyze component": "Reading your component",
  "analyze informational elements": "Finding what the page shows",
  "analyze relationships": "Working out how the elements relate",
  "analyze user flows": "Working out the user flows",
  "connection test": "Testing the connection",
};

export function describePurpose(purpose: string): string {
  return PURPOSE[purpose] ?? purpose.charAt(0).toUpperCase() + purpose.slice(1);
}

export function formatElapsed(seconds: number): string {
  const s = Math.max(0, Math.floor(seconds));
  if (s < 60) return `${s} s`;
  const m = Math.floor(s / 60);
  return `${m} min ${String(s % 60).padStart(2, "0")} s`;
}

// Purposes a page shows progress for itself (counted, since pages can nest).
// The card leaves those calls out so the same wait is not shown twice.
const shownByPage = new Map<string, number>();
const listeners = new Set<() => void>();

/**
 * While mounted, the activity card leaves out calls with these purposes: the
 * page shows their progress itself, step by step.
 */
export function useShowsOwnProgress(purposes: string[]) {
  const key = purposes.join("|");
  useEffect(() => {
    const list = key.split("|").filter(Boolean);
    for (const p of list) shownByPage.set(p, (shownByPage.get(p) ?? 0) + 1);
    listeners.forEach((l) => l());
    return () => {
      for (const p of list) {
        const n = (shownByPage.get(p) ?? 1) - 1;
        if (n > 0) shownByPage.set(p, n);
        else shownByPage.delete(p);
      }
      listeners.forEach((l) => l());
    };
  }, [key]);
}

function useShownByPage(): ReadonlySet<string> {
  const [, bump] = useState(0);
  useEffect(() => {
    const l = () => bump((n) => n + 1);
    listeners.add(l);
    return () => void listeners.delete(l);
  }, []);
  return new Set(shownByPage.keys());
}

function useLlmActivity() {
  const { user } = useAuth();
  // Poll fast while the page waits on a request (that is when a call starts),
  // or while a call is open; otherwise slowly, to catch background work such
  // as learning from a recording that just ended.
  const mutating = useIsMutating() > 0;
  const query = useQuery({
    queryKey: ["llm-activity"],
    queryFn: () => api.get<LlmActivityCall[]>("/api/usage/activity"),
    enabled: !!user,
    refetchInterval: (q) => {
      const live = (q.state.data ?? []).some((c) => !c.endedAt);
      return live || mutating ? 1500 : 5000;
    },
    refetchIntervalInBackground: false,
    retry: false,
  });
  return { ...query, mutating };
}

/**
 * Shows, on every page, that Mazda is waiting for the language model: what
 * for, and for how long. An answer can take minutes; without this a button
 * that says "Building functions…" looks stuck.
 */
export function LlmActivityBar() {
  const { data: all, mutating: anyMutating } = useLlmActivity();
  const covered = useShownByPage();
  const data = (all ?? []).filter((c) => !covered.has(c.purpose));
  // A page that shows its own progress also covers the pause between its calls.
  const mutating = anyMutating && covered.size === 0;
  const live = data.filter((c) => !c.endedAt);
  const [now, setNow] = useState(() => Date.now());
  // Between two calls of one job (building functions writes them, then
  // checks them) nothing is open for a moment; while the page's request is
  // still waiting, say so instead of letting the card flicker away.
  const between = live.length === 0 && mutating
    && data.some((c) => c.endedAt && now - Date.parse(c.endedAt) < 20_000);

  useEffect(() => {
    if (live.length === 0 && !mutating) return;
    const t = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(t);
  }, [live.length, mutating]);

  if (between) return <Card title="Finishing up…" note="Mazda got the AI's answer and is putting it to use." />;
  if (live.length === 0) return null;

  // The longest wait leads: it is the one the author is most likely watching.
  const first = [...live].sort((a, b) => Date.parse(a.startedAt) - Date.parse(b.startedAt))[0];
  const elapsed = (now - Date.parse(first.startedAt)) / 1000;
  const limit = first.timeoutSeconds > 0 ? first.timeoutSeconds : 600;
  const slow = elapsed >= 45;
  const others = live.length - 1;

  return (
    <Card
      title={`${describePurpose(first.purpose)}…`}
      elapsed={formatElapsed(elapsed)}
      hint={`${first.subjectLabel || first.kind}${first.provider ? ` · ${first.provider}` : ""}${first.model ? ` (${first.model})` : ""}`}
      note={(slow
        ? `Still working. Mazda is waiting for the AI's answer, which can take a few minutes; it gives up after ${formatElapsed(limit).replace(" 00 s", "")}.`
        : "Mazda is waiting for the AI's answer.")
        + (others > 0 ? ` ${others === 1 ? "One more task is" : `${others} more tasks are`} running too.` : "")}
    />
  );
}

function Card({ title, elapsed, note, hint }: { title: string; elapsed?: string; note: string; hint?: string }) {
  return (
    <div
      role="status"
      aria-live="polite"
      className="mz-fade-in"
      title={hint}
      style={{
        position: "fixed",
        left: 20,
        bottom: 20,
        zIndex: 50,
        width: 340,
        padding: "12px 14px 14px",
        borderRadius: 14,
        border: "1px solid var(--glass-stroke-2)",
        background: "rgba(14,10,16,0.92)",
        backdropFilter: "blur(16px)",
        WebkitBackdropFilter: "blur(16px)",
        boxShadow: "0 12px 32px rgba(0,0,0,0.45)",
        display: "grid",
        gap: 6,
      }}
    >
      <div style={{ display: "flex", alignItems: "center", gap: 8 }}>
        <span className="mz-dot mz-thinking-dot" style={{ background: "var(--accent, #ea7028)", boxShadow: "0 0 8px var(--accent, #ea7028)" }} />
        <span style={{ fontSize: 12.5, fontWeight: 600, color: "var(--text-1)", flex: 1, minWidth: 0 }}>
          {title}
        </span>
        {elapsed && (
          <span style={{ fontSize: 11.5, color: "var(--text-3)", fontVariantNumeric: "tabular-nums" }}>{elapsed}</span>
        )}
      </div>
      <div className="mz-indeterminate" aria-hidden />
      <div style={{ fontSize: 11.5, color: "var(--text-3)", lineHeight: 1.45 }}>
        {note}
      </div>
    </div>
  );
}
