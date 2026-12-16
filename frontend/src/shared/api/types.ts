export interface AuthResponse {
  userId: string;
  email: string;
  displayName: string;
  token: string;
}

export interface SignatureElementDto {
  selector: string;
  category: "Interactive" | "Informational" | string;
  elementType: string;
  description: string;
  /** Optional structural / lifecycle / relational notes. May be empty. */
  logic?: string;
  /**
   * Provenance: "source" (analyzer, from uploaded code), "recorded" (learned
   * from a "learn by watching" session) or "manual". Round-trip it on save.
   */
  origin?: "source" | "recorded" | "manual" | string;
}

export interface SignatureDto {
  id: string;
  name: string;
  version: string;
  source: string;
  type: string;
  humanDescription: string;
  userFlowsJson: string;
  /**
   * Element-relationship graph JSON produced by the relationship-analysis
   * step. Captures semantic edges between selectors that the DOM tree itself
   * doesn't reveal (a parent container's heading labels its children, a
   * button controls a field, a row's name identifies its delete action,
   * etc.). Empty string until the step runs.
   */
  relationshipsJson: string;
  nodeCount: number;
  updatedAt: string;
  elements: SignatureElementDto[];
  /**
   * IDs of OTHER signatures this one depends on. Generation pipelines union
   * every transitive dep's elements into the LLM context, so a test author
   * can reference behaviour of an embedded component without re-declaring
   * its selectors. Empty when the signature stands alone.
   */
  dependencyIds: string[];
  /** False for signatures created without uploaded source (learn-by-watching only). */
  hasSourceCode?: boolean;
  /**
   * AutoPilot: only Learn, Functions, Validate and Run, in plain language, and
   * recordings are learned from by themselves. Manual: every page, as before.
   */
  mode?: SignatureMode;
  /** The workspace it sits in; null at the top of the shelf. */
  workspaceId?: string | null;
  /** How many functions its catalogue has. */
  functionCount?: number;
}

export type SignatureMode = "AutoPilot" | "Manual";

// ── Workspaces ───────────────────────────────────────────────────────

/**
 * A folder of signatures and other workspaces, usually one section of an app.
 * The API returns a flat list; build the tree from `parentId`. Counts are of
 * this workspace's own signatures, not of its children's.
 */
export interface WorkspaceDto {
  id: string;
  name: string;
  description: string;
  parentId: string | null;
  signatureCount: number;
  functionCount: number;
  updatedAt: string;
}

export interface CatalogueFunctionDto {
  name: string;
  kind: "State" | "Action";
  description: string;
}

export interface CatalogueSignatureDto {
  id: string;
  name: string;
  description: string;
  functions: CatalogueFunctionDto[];
}

/** Every function a workspace run can use, grouped by workspace and signature. */
export interface WorkspaceCatalogueDto {
  id: string;
  name: string;
  description: string;
  signatures: CatalogueSignatureDto[];
  workspaces: WorkspaceCatalogueDto[];
}

/**
 * What a workspace run used (GenerationDto.scopeJson): the signatures the
 * section picker chose, the names their functions were called by, the
 * workspace tree, and why.
 */
export interface StoredRunScope {
  name: string;
  reasoning: string | null;
  workspaces: { id: string; name: string; parentId: string | null }[];
  signatures: { id: string; name: string; namespace: string; workspaceId: string | null; usedBy?: string[] | null }[];
}

export interface SignatureDependencyDto {
  id: string;
  name: string;
  type: string;
  elementCount: number;
}

export interface UserFlowsGraph {
  nodes: Array<{ id: string; label: string; description?: string }>;
  edges: Array<{
    id: string;
    from: string;
    to: string;
    action: string;
    elementSelector: string;
    label: string;
    description?: string;
    value?: string;
  }>;
}

/**
 * Element-relationship graph produced by signature step 4.
 *
 * - `nodes` reuse the selectors from the signature where possible. `role`
 *   distinguishes element nodes (interactive / informational) from purely
 *   structural pivot nodes (container / section) introduced by the
 *   analyzer when a relation pivots on a group / panel that isn't itself
 *   a signature element.
 *
 * - `edges` carry a `relation` discriminator (the structural relationship
 *   type — "labels", "controls", "grouped-under", "refers-to", …) plus
 *   a short human-readable `label` for graph display.
 *
 * The viewer renders this graph via @xyflow/react + dagre, mirroring the
 * UserFlowsPage layout.
 */
export type RelationshipRelation =
  | "labels"
  | "grouped-under"
  | "controls"
  | "submits"
  | "opens"
  | "closes"
  | "mutually-exclusive"
  | "depends-on"
  | "refers-to"
  | "sibling-of"
  | "list-item-of"
  | "value-of"
  | "related"
  | string;

export interface RelationshipGraph {
  nodes: Array<{
    id: string;
    selector: string;
    label: string;
    role: "interactive" | "informational" | "container" | "section" | string;
    description?: string;
  }>;
  edges: Array<{
    id: string;
    from: string;
    to: string;
    relation: RelationshipRelation;
    label: string;
    description?: string;
  }>;
}

/** Declined: the planner made no plan on purpose (failureReason says why); nothing ran. */
/** Stopped: the author stopped the planning (failureReason says so); nothing ran. */
export type GenerationStatus = "Pending" | "Generating" | "Ready" | "Failed" | "Declined" | "Stopped";
export type ExecutionStatus = "Idle" | "Running" | "Passed" | "FailedTest" | "Errored" | "Cancelled";

export interface McpToolDto {
  id: string;
  /** Exactly one of signatureId / workspaceId is set: what the tool runs. */
  signatureId: string | null;
  workspaceId: string | null;
  /** The name of the signature or workspace the tool runs. */
  targetName: string;
  name: string;
  displayName: string;
  description: string;
  /**
   * Prompt used when the caller omits one. Empty means the tool requires
   * `prompt` on every call.
   *
   * Replaced a setup/test pair left over from when a run was two LLM calls;
   * under the function catalogue there is one prompt and one planner call.
   */
  defaultPrompt: string;
  enabled: boolean;
  createdAt: string;
  updatedAt: string;
}

export interface GenerationDto {
  id: string;
  /** Exactly one of signatureId / workspaceId is set: what the run targets. */
  signatureId: string | null;
  workspaceId?: string | null;
  /** Workspace runs: what the section picker chose (see StoredRunScope). */
  scopeJson?: string | null;
  /** The natural-language prompt the planner LLM saw. */
  prompt: string;
  /**
   * JSON blob produced by the state-gather phase — shape
   * `{ signature, capturedAt, state: { <fnName>: <return> } }`. Null until
   * the gather step completes; set once, never mutated.
   */
  gatheredStateJson: string | null;
  /**
   * JSON blob produced by the planner LLM — shape
   * `{ reasoning, steps: [{ id, call, args }, ...] }`. Null until the plan
   * step completes.
   */
  planJson: string | null;
  /**
   * JSON blob produced by the interpreter — shape documented in
   * `ExecutionEnvelope`. Null while executing / never run.
   */
  executionEnvelopeJson: string | null;
  status: GenerationStatus;
  failureReason: string | null;
  tokensUsed: number;
  executionStatus: ExecutionStatus;
  exitCode: number | null;
  executionLog: string | null;
  executionStartedAt: string | null;
  executionEndedAt: string | null;
  createdAt: string;
  updatedAt: string;  /** True when a failure snapshot was stored for this run. */
  hasForensics?: boolean;
}

// ── Signature function catalogue ─────────────────────────────────────

/**
 * One high-level function on a signature. The runtime pipeline splits into
 * two kinds:
 *   - "state"   — read-only observer, no args, returns structured JSON.
 *                 Runs automatically during gatherInformation.
 *   - "action"  — parameterised side-effect. Planner LLM composes plans
 *                 out of these.
 */
export interface SignatureFunctionDto {
  id: string;
  name: string;
  kind: "state" | "action";
  description: string;
  /** Full JSON Schema doc for the function's parameter object. */
  parametersJsonSchema: string;
  /** Full JSON Schema doc for the return value. */
  returnsJsonSchema: string;
  /** Optional 1-sentence English precondition. Empty when unconditional. */
  preconditions: string;
  /**
   * TypeScript Playwright snippet — the body of the function, executed at
   * runtime inside a per-run harness that also exposes the `__mz*` helpers.
   */
  body: string;
  order: number;
  updatedAt: string;
  /** The latest verdict validation gave this function; null when never checked. */
  lastValidation?: LastValidationDto | null;
}

export interface LastValidationDto {
  verdict: "Works" | "Fixed" | "Broken" | "Skipped";
  summary: string;
  problem: string;
  at: string;
  /** The author undid this fix: the body before it is back. */
  undone: boolean;
  /** The function changed after this check, so it may no longer hold. */
  changedSince: boolean;
}

/**
 * Result of running one catalogue function against the live CDP browser from
 * the Functions page.
 *
 * `ok: false` is a normal, successful response — a body that threw is exactly
 * what the author is testing for. The request itself only fails when the
 * browser is unreachable or the stitched spec won't run.
 */
export interface FunctionTestResultDto {
  /** Qualified name actually invoked — namespaced when it came from a dependency. */
  call: string;
  ok: boolean;
  /** JSON text of the return value. Null for action functions, which return nothing. */
  returnedJson: string | null;
  errorKind: string | null;
  errorMessage: string | null;
  errorStack: string | null;
  durationMs: number;
  /** Where the browser actually was — a wrong-page failure explains itself. */
  pageUrl: string | null;
  pageTitle: string | null;
  logTail: string;
  /** Page snapshot (JSON of `ForensicsBundle`) when the body threw. */
  forensicsJson?: string | null;
  /** Plain-text digest of the snapshot; send it back with a Fix-with-AI request. */
  failureReport?: string | null;
  /** Where the check's time went: /traces/{traceId}. */
  traceId?: string | null;
}

/**
 * An LLM-proposed repair for a function body that failed against the page.
 *
 * A proposal only — nothing is saved server-side. Applying it goes through the
 * ordinary function-update endpoint, so an AI edit and a hand edit take the
 * same path.
 */
export interface FunctionFixProposalDto {
  /** The body as it stands, so the UI can diff without a second fetch. */
  currentBody: string;
  proposedBody: string;
  explanation: string;
  /** False when the model judged the body already correct. */
  changed: boolean;
  tokensUsed: number;
}

/** One driveable Chrome tab, as reported by CDP's /json/list. */
export interface CdpTabDto {
  /** Stable for the life of the tab; survives reloads, dies when it closes. */
  targetId: string;
  title: string;
  url: string;
  attached: boolean;
}

export interface CdpStatusDto {
  available: boolean;
  browserVersion: string | null;
  /** Why the browser could not be reached. Null when available. */
  reason: string | null;
  port: number;
  /** Empty when nothing is attached — harnesses then take the first page found. */
  attachedTargetId: string;
  /** Captured at attach time, so the attachment stays nameable while Chrome is closed. */
  attachedTitle: string;
  attachedUrl: string;
  /** Attached to a tab that is no longer open — runs would fail until re-picked. */
  attachedTabMissing: boolean;
  tabs: CdpTabDto[];
}

// ── Runtime pipeline blob shapes ────────────────────────────────────
// These are the typed views of the JSON blobs on GenerationDto. The wire
// still carries opaque strings; consumers parse into these when rendering.

export interface GatheredStateBlob {
  signature: string;        // e.g. "todo-list@1.2.0"
  capturedAt: string;
  state: Record<string, unknown>;
}

export interface PlanStepBlob {
  id: string;
  call: string;
  args: Record<string, unknown>;
}

export interface PlanBlob {
  reasoning: string | null;
  steps: PlanStepBlob[];
}

export type StepStatus = "ok" | "failed" | "skipped";
export type RunOutcome = "ok" | "failed";
export type StepErrorKind =
  | "SchemaMismatch"
  | "FunctionNotFound"
  | "PreconditionFailed"
  | "RuntimeError"
  | "HarnessError";

export interface StepResultBlob {
  id: string;
  call: string;
  status: StepStatus;
  durationMs: number;
  error: {
    kind: StepErrorKind;
    message: string;
    /** Added with failure forensics; absent on older runs. */
    stack?: string | null;
    pageUrl?: string | null;
    pageTitle?: string | null;
  } | null;
}

// ── Failure forensics (page snapshot of the failing step) ──────────

export interface ForensicsRequest {
  n: number;
  step: string | null;
  method: string;
  url: string;
  type: string;
  t: number;
  ms?: number;
  status?: number;
  mime?: string;
  failure?: string;
  reqBody?: string;
  body?: string;
}

/**
 * What the harness captured when a step threw: the page at that moment, the
 * requests around it, and console output. `report` is the plain-text digest
 * (same text an MCP agent gets) added by the forensics endpoint.
 */
export interface ForensicsBundle {
  capturedAt: string;
  stepId: string;
  call: string;
  args?: Record<string, unknown>;
  prevStepId?: string | null;
  url?: string | null;
  title?: string | null;
  readyState?: string;
  viewport?: { w: number; h: number };
  scrollY?: number;
  activeElement?: string | null;
  error?: { message: string; stack?: string };
  aria?: string | null;
  dom?: string | null;
  fields?: Array<{ tag: string; type?: string | null; name?: string | null; id?: string | null; value: string; checked?: boolean }>;
  console?: Array<{ type: string; text: string }>;
  pageErrors?: string[];
  inflight?: string[];
  network?: ForensicsRequest[];
  networkTotal?: number;
  screenshotJpegBase64?: string | null;
  redactionError?: string;
  report?: string;
}

export interface ExecutionEnvelopeBlob {
  outcome: RunOutcome;
  stepsTotal: number;
  stepsExecuted: number;
  steps: StepResultBlob[];
  capturedState: GatheredStateBlob;
  plan: PlanBlob;
}

// ── "Learn by watching" recordings ──────────────────────────────────

export type RecordingStatus = "Recording" | "Stopping" | "Completed" | "Failed";

export interface RecordingDto {
  id: string;
  signatureId: string;
  /** Display name: a timestamp, then the analyzer's title — unless the user renamed it. */
  label: string;
  labelIsAuto: boolean;
  /** Optional: what the user says they demonstrated (given to the analyzer as the goal). */
  intent: string;
  /** The analyzer's readback of what the session shows; empty until analyzed. */
  understanding: string;
  status: RecordingStatus;
  startedAt: string;
  endedAt: string | null;
  startUrl: string;
  allowedOrigins: string[];
  captureBodies: boolean;
  maskAllInputs: boolean;
  eventCount: number;
  actionCount: number;
  truncated: boolean;
  error: string;
  hasEpisodes: boolean;
  hasProposal: boolean;
  appliedAt: string | null;
  useForGrounding: boolean;
  /** The "learn automatically" task this recording watched; null for the user's own recordings. */
  autoLearnSectionId?: string | null;
  /** AutoPilot: why learning from it by itself did not work; empty otherwise. */
  learnError?: string;
  /** AutoPilot: Mazda is learning from it right now. */
  learning?: boolean;
  /** Steps Mazda shortened so the whole recording fits what it reads at once. */
  briefEpisodes?: number;
  /** The last steps left out because even shortened they did not fit. */
  omittedEpisodes?: number;
  /** Read the old way: only its start was used. Learning (or analyzing) again reads all of it. */
  outdated?: boolean;
  /** AutoPilot: the steps of learning from it, while it runs and for a while after. */
  learnSteps?: ProgressStepDto[] | null;
}

/** One step of a long job (learning from a recording, building functions). */
export interface ProgressStepDto {
  key: string;
  text: string;
  detail: string;
  startedAt: string;
  endedAt: string | null;
  failed: boolean;
}

export interface RecordingEpisodesDto {
  recordingId: string;
  episodesJson: string;
}

export interface ProposedElementDto {
  selector: string;
  category: string;
  elementType: string;
  description: string;
  logic: string;
  matchesExisting: string | null;
  evidence: number[];
  /** False when it maps onto an element the signature already has (apply only enriches it). */
  isNew: boolean;
  /** Interactive, but no recording acted on it — what it does is inferred. */
  untried?: boolean;
}

export interface RecordingProposalDto {
  recordingId: string;
  elements: ProposedElementDto[];
  flowsJson: string;
  notes: string;
  tokensUsed: number;
  /** Every recording the proposal was derived from (joint analysis). */
  sessionIds: string[];
}

export interface ApplyRecordingResultDto {
  signature: SignatureDto;
  addedElements: number;
  enrichedElements: number;
  addedNodes: number;
  addedEdges: number;
  functionsStale: boolean;
  /** Previously learned elements replaced by a "rebuild from scratch" apply. */
  removedElements: number;
}

// ── "Learn automatically" ────────────────────────────────────────────

export type AutoLearnStatus = "Running" | "Analyzing" | "Completed" | "Failed" | "Stopped";
export type AutoLearnStopReason = "None" | "Time" | "Covered" | "User" | "Error" | "UsageLimit";
export type AutoLearnSectionOutcome = "Open" | "Learned" | "Partial" | "Failed" | "CutShort";
export type AutoLearnAnalysis = "None" | "Queued" | "Running" | "Ready" | "Failed";

/** One part of the exploration: an area of the app and the one thing the agent tried there. */
export interface AutoLearnSectionDto {
  id: string;
  ordinal: number;
  area: string;
  intent: string;
  /** 1 for a new section; 2, 3, … when it went on past the size limit. */
  part: number;
  outcome: AutoLearnSectionOutcome;
  summary: string;
  learned: string;
  /** Why Mazda closed it (CutShort). */
  note: string;
  recordingId: string | null;
  actionCount: number;
  /** This section's own analysis of its recording. */
  analysis: AutoLearnAnalysis;
  analysisError: string;
  startedAt: string;
  finishedAt: string | null;
}

export interface AutoLearnRunDto {
  id: string;
  signatureId: string;
  status: AutoLearnStatus;
  stopReason: AutoLearnStopReason;
  startUrl: string;
  allowedOrigins: string[];
  focus: string;
  budgetMinutes: number;
  /** The agent's cost so far (analysis is in the ledger on its own). */
  costUsd: number;
  error: string;
  createdAt: string;
  startedAt: string;
  deadline: string;
  exploredAt: string | null;
  finishedAt: string | null;
  /** The engine is running it right now. */
  live: boolean;
  sections: AutoLearnSectionDto[];
}

export interface AutoLearnApplyResultDto {
  applied: number;
  addedElements: number;
  enrichedElements: number;
  addedNodes: number;
  addedEdges: number;
  functionsStale: boolean;
  errors: string[];
}

// ── Validate (step 7) ───────────────────────────────────────────────

export type ValidationStatus = "Running" | "Completed" | "Failed" | "Stopped";
export type FunctionVerdict = "Pending" | "Running" | "Works" | "Fixed" | "Broken" | "Skipped" | "NotReached";

/** One function's result in a validation run. */
export interface FunctionValidationDto {
  id: string;
  functionId: string;
  name: string;
  kind: "state" | "action";
  ordinal: number;
  verdict: FunctionVerdict;
  /** The agent's account: what it ran and what it saw. */
  summary: string;
  /** What is wrong, why it was skipped, or why Mazda ended it. */
  problem: string;
  runs: number;
  /** Passing runs of the final body. */
  passingRuns: number;
  /** For Fixed: the body before and after the fix. */
  bodyBefore: string;
  bodyAfter: string;
  /** The author undid the fix. */
  undone: boolean;
  startedAt: string | null;
  finishedAt: string | null;
}

export interface ValidationRunDto {
  id: string;
  signatureId: string;
  status: ValidationStatus;
  startUrl: string;
  allowedOrigins: string[];
  hint: string;
  costUsd: number;
  error: string;
  createdAt: string;
  startedAt: string;
  finishedAt: string | null;
  /** The engine is running it right now. */
  live: boolean;
  functions: FunctionValidationDto[];
}
