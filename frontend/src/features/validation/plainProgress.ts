import { humanName } from "@/features/signatures/humanName";

/**
 * What validation is doing, in plain words, for AutoPilot. The validation
 * feed (`__MZ_VAL__` events) is folded into:
 * - `now`: what Mazda is doing this moment, and since when (so a long wait
 *   for the AI reads "Thinking about the next step… 40 s", not a hang);
 * - `steps`: what it has done so far for the function it is checking.
 */

export type StepTone = "ok" | "err" | "fix" | "warn" | "info";

export interface PlainStep {
  key: string;
  text: string;
  tone: StepTone;
  /** The same step in a row: "Looked at the page" ×3. */
  times: number;
}

export interface PlainProgress {
  /** The function being checked (its catalogue name). */
  fn: string | null;
  /** When checking it began (ms). */
  fnSince: number | null;
  now: string | null;
  nowSince: number | null;
  steps: PlainStep[];
  /** Passing runs of the current body, of the needed number. */
  passes: number;
}

export const REQUIRED_PASSES = 2;
const MAX_STEPS = 12;

export const emptyProgress: PlainProgress = { fn: null, fnSince: null, now: null, nowSince: null, steps: [], passes: 0 };

const THINKING = "Thinking about the next step";

// eslint-disable-next-line @typescript-eslint/no-explicit-any
type FeedEvent = Record<string, any>;

/** Browser tools: what Mazda is doing (now) and what it did (step). */
const BROWSER: Record<string, [now: string, done: string]> = {
  snapshot: ["Looking at the page", "Looked at the page"],
  screenshot: ["Looking at the page", "Looked at the page"],
  navigate: ["Going to another page of the app", "Went to another page"],
  back: ["Going back a page", "Went back a page"],
  scroll: ["Scrolling the page", "Scrolled the page"],
  wait: ["Waiting for the page", "Waited for the page"],
  click: ["Clicking on the page", "Clicked on the page"],
  hover: ["Pointing at something on the page", "Pointed at something"],
  type: ["Typing into the page", "Typed into the page"],
  press: ["Pressing a key", "Pressed a key"],
  select: ["Choosing from a list", "Chose from a list"],
  drag: ["Dragging something on the page", "Dragged something"],
  act: ["Doing a few steps on the page", "Did a few steps on the page"],
};

/** The tool name without an MCP prefix ("mcp__mazda__snapshot" → "snapshot"). */
function toolName(raw: unknown): string {
  const s = String(raw ?? "");
  const i = s.lastIndexOf("__");
  return i >= 0 ? s.slice(i + 2) : s;
}

function parse(text: unknown): FeedEvent | null {
  try {
    const v = JSON.parse(String(text ?? ""));
    return v && typeof v === "object" ? v : null;
  } catch {
    return null;
  }
}

const q = (name: string) => `«${humanName(name)}»`;

function addStep(steps: PlainStep[], key: string, text: string, tone: StepTone): PlainStep[] {
  const last = steps[steps.length - 1];
  if (last && last.text === text && last.tone === tone) {
    return [...steps.slice(0, -1), { ...last, times: last.times + 1 }];
  }
  return [...steps, { key, text, tone, times: 1 }].slice(-MAX_STEPS);
}

/** Folds one feed event in. `at` is when it arrived (ms). */
export function foldProgress(p: PlainProgress, e: FeedEvent, key: string, at: number): PlainProgress {
  const fn = p.fn;
  const under = (name: unknown) => !!fn && name === fn;
  const thinking = (next: PlainProgress): PlainProgress => ({ ...next, now: THINKING, nowSince: at });

  switch (e.type) {
    case "function-started":
      return { fn: e.name, fnSince: at, now: "Getting started", nowSince: at, steps: [], passes: 0 };

    case "agent": {
      if (e.kind === "tool") {
        const name = toolName(e.tool);
        const input = parse(e.text);
        let now: string;
        if (name === "run_function") {
          const target = String(input?.name ?? "");
          now = under(target) || !target ? `Trying ${q(target || fn || "")}` : `Getting the page ready with ${q(target)}`;
        } else if (name === "update_body") now = `Saving a fix to ${q(fn ?? "")}`;
        else if (name === "report") now = "Writing up the result";
        else now = BROWSER[name]?.[0] ?? "Working on the page";
        return { ...p, now, nowSince: at };
      }
      // The agent wrote something or got a tool's answer: it is deciding what to do next.
      if (e.kind === "text" || e.kind === "tool_result") return p.now === THINKING ? p : thinking(p);
      return p;
    }

    case "tool": {
      const name = toolName(e.tool);
      const done = BROWSER[name]?.[1] ?? "Did something on the page";
      return thinking({ ...p, steps: addStep(p.steps, key, e.ok ? done : `${done}, but it didn't go as planned`, e.ok ? "info" : "warn") });
    }

    case "function-run": {
      if (e.underTest || under(e.function)) {
        const passes = typeof e.passes === "number" ? e.passes : e.ok ? p.passes + 1 : 0;
        const text = e.ok
          ? `Tried ${q(e.function)}: it ran (${Math.min(passes, REQUIRED_PASSES)} of ${REQUIRED_PASSES} good tries needed)`
          : `Tried ${q(e.function)}: it didn't work`;
        return thinking({ ...p, passes, steps: addStep(p.steps, key, text, e.ok ? "ok" : "err") });
      }
      const text = e.ok ? `Got the page ready with ${q(e.function)}` : `Tried to get the page ready with ${q(e.function)}, but it didn't work`;
      return thinking({ ...p, steps: addStep(p.steps, key, text, e.ok ? "info" : "warn") });
    }

    case "body-updated": {
      const text = e.original ? `Put ${q(e.function)} back the way it was` : `Changed how ${q(e.function)} works, to fix it`;
      return thinking({ ...p, passes: 0, steps: addStep(p.steps, key, text, "fix") });
    }

    case "body-reverted":
      return thinking({ ...p, passes: 0, steps: addStep(p.steps, key, `Put ${q(e.function)} back the way it was`, "fix") });

    case "report": {
      const v = String(e.verdict);
      const text = v === "Works" ? "Done: it works"
        : v === "Fixed" ? "Done: it works after the fix"
        : v === "Broken" ? "Done: Mazda couldn't make it work"
        : v === "Skipped" ? "Done: it can't be checked here"
        : `Done: ${v.toLowerCase()}`;
      return { ...p, now: "Saving the result", nowSince: at, steps: addStep(p.steps, key, text, v === "Works" || v === "Fixed" ? "ok" : v === "Broken" ? "err" : "warn") };
    }

    case "reconnected":
    case "connection-lost":
    case "limit":
      return { ...p, steps: addStep(p.steps, key, String(e.message ?? "Something interrupted the check."), "warn") };

    default:
      return p;
  }
}
