# MAZDA

> A UI-driven assistant pipeline. Given a frontend component and a plain-English
> instruction, MAZDA drives the real UI in a real browser — so an LLM agent can
> "use" an app the same way a human does, without going through an API.

---

## Table of contents

1. [What MAZDA is, and why it exists](#what-mazda-is-and-why-it-exists)
2. [Mental model of the system](#mental-model-of-the-system)
3. [The Signature aggregate](#the-signature-aggregate)
4. [The function catalogue](#the-function-catalogue)
5. [The wizard pipeline (8 steps)](#the-wizard-pipeline-8-steps) — and [AutoPilot and Manual](#autopilot-and-manual)
6. [Runtime: gather → plan → execute](#runtime-gather--plan--execute)
7. [Workspaces: runs over many signatures](#workspaces-runs-over-many-signatures)
8. [Backend layout](#backend-layout)
9. [LLM ports and implementations](#llm-ports-and-implementations)
10. [Runtime helpers injected into generated code](#runtime-helpers-injected-into-generated-code)
11. [Playwright authoring rules](#playwright-authoring-rules) — *hard-won, read before writing a body*
12. [CDP attach: the three-problem stack](#cdp-attach-the-three-problem-stack)
13. [Learn by watching (recordings)](#learn-by-watching-recordings)
14. [Validate](#validate-test-and-fix-each-function-on-the-page)
15. [Trace: where the time goes](#trace-where-the-time-goes)
16. [MCP server](#mcp-server)
17. [Frontend](#frontend)
18. [Persistence](#persistence)
19. [Deployment](#deployment)
20. [Running and operating the stack](#running-and-operating-the-stack)
21. [Quirks and gotchas](#quirks-and-gotchas)
22. [Glossary](#glossary)

---

## What MAZDA is, and why it exists

There are two ways an LLM agent can drive an application:

| Approach | How it works | Where it hurts |
|---|---|---|
| **API-driven** | Agent calls the backend API directly. | APIs are often undocumented, scattered across many endpoints, require client-side logic to produce valid input/output shapes, and don't compose well across services. |
| **Front-driven (UI-driven)** | Agent drives the frontend just like a human user. | Some UI elements (canvases, custom widgets) aren't selectable from the DOM; interactions can require many clicks; selectors are unstable. |

MAZDA is a **front-driven** assistant pipeline. Its bet is that for many
products — especially complex ones with weak API docs and rich client-side
logic — driving the UI is the more tractable problem.

When you build an assistant for a product, pick the entry point based on which
surface has lower complexity for *that* product: well-documented,
single-service APIs that don't hide logic in the client favour API-driven;
tangled or undocumented APIs, or a client that carries meaningful logic,
favour front-driven. MAZDA's contribution is making the front-driven path
tractable, so teams that would otherwise be forced into API-driven work despite
the pain have a real alternative.

To make UI-driving robust, MAZDA shifts the cost: it does heavy LLM work
**once per component** (at design time) to produce a structured description of
every UI surface *and a catalogue of executable operations over it*, then uses
that catalogue at **runtime** to fulfil requests cheaply and reliably.

The core thesis: **a stable, semantic description of the UI — plus a
pre-built set of operations over it — is a far better contract for an LLM than
the raw DOM.**

---

## Mental model of the system

```
DESIGN-TIME (per component, per change)
    Component source code  ─┐
    DOM snapshots          ─┤
    Documentation          ─┼─►  LLM analysis  ─►  Signature  ─►  Storage
    Manual hints           ─┘                      + function catalogue

RUNTIME (per agent request)
    state functions  ─►  gather()  ─►  state snapshot ─┐
                                                       ├─►  LLM  ─►  Plan
    user prompt  ──────────────────────────────────────┘             │
                                                                     ▼
                                                          interpreter executes
                                                          action functions in
                                                          the real browser
```

Two cost centres, deliberately separated:

- **Design-time** is LLM-heavy and slow, but happens once per component.
- **Runtime** is fast and predictable because the LLM never writes browser code.
  It picks function names from a catalogue and fills in arguments grounded in a
  freshly-captured state snapshot. Everything it emits is schema-validated
  before a browser is touched.

---

## The Signature aggregate

A **Signature** is MAZDA's structured description of one component. It lives in
`Mazda.Domain.Modules.Signatures`:

```csharp
class Signature
{
    Guid    OwnerId, Id;
    string  Name, Version, Source, SourceCode;   // SourceCode = the bundled component text
    string  Type;                                // form | wizard | grid | modal | …
    string  HumanDescription;
    string  UserFlowsJson;                       // step 5 output
    string  RelationshipsJson;                   // step 4 output
    List<SignatureElement>     Elements;
    List<SignatureDependency>  Dependencies;
    List<SignatureFunction>    Functions;        // step 6 output — the catalogue
}

class SignatureElement
{
    string           ElementSelector;     // Playwright-ready CSS
    ElementCategory  Category;            // Interactive | Informational
    string           ElementType;         // button | input | text | status | …
    string           ElementDescription;  // 1 sentence, plain English
    string           ElementLogic;        // optional structural / lifecycle notes
    int              Order;
}

class SignatureDependency
{
    Guid SignatureId, DependsOnSignatureId;
}
```

`InvalidateDerivedCaches()` clears `UserFlowsJson`, `RelationshipsJson`, **and
the entire function catalogue** whenever the element set meaningfully changes —
function bodies hard-reference selectors, so an element rename or removal makes
them stale in exactly the way it makes the relationship graph stale.

**Effective-signature resolver** (`IEffectiveSignatureResolver`): when a
signature has dependencies, the resolver returns the transitive closure in
topological order (deepest dep first, root last). Every design-time and runtime
step unions the dependency graph's elements, relationships and functions into
one context so a prompt can reference embedded components transparently.

---

## The function catalogue

Each signature carries a catalogue of **high-level functions** — the operations
an agent can perform on the component. This is what makes runtime cheap: the
planner LLM composes these by name instead of writing Playwright.

```csharp
class SignatureFunction
{
    string        Name;                  // PascalCase, unique per signature
    FunctionKind  Kind;                  // State | Action
    string        Description;           // what the planner reads
    string        ParametersJsonSchema;  // always a type:"object" schema
    string        ReturnsJsonSchema;     // {"type":"null"} for actions
    string        Preconditions;         // advisory English, not enforced
    string        Body;                  // TypeScript Playwright snippet
    int           Order;
}
```

**Two kinds, and the split matters:**

- **`State`** — read-only observer. No parameters. Returns structured JSON.
  Runs automatically during gather. The planner **never calls these** — it
  consumes their aggregated output. Named as queries: `GetTasks`,
  `GetActiveFilter`, `GetPagination`.
- **`Action`** — parameterised, side-effect producing, returns nothing. These
  are what the planner sequences into a plan. Named as commands: `AddTask`,
  `RemoveTask`, `ChangePriority`.

A body executes as `async (page, args) => { ... }` with every declared
parameter destructured into scope and the `__mz*` helpers available.

**Worked example — a to-do list component:**

```
state:   GetTasks()  → Task[]
         GetFilters() → { view, sortBy }
action:  AddTask(name, priority)
         RemoveTask(index)
         DoneTask(index)
         ChangePriority(index, priority)
```

Given that catalogue, *"mark buy-milk done and add buy-bread as high priority"*
becomes a two-step plan with literal arguments — no DOM reasoning, no
Playwright authored at request time.

**Granularity rules** the generator's prompt enforces: names convey user
intent, not click transcripts (`AddTask(name, priority)`, never
`ClickAddButton()`); no giant catch-alls that swallow a 40-field form; no
trivial single-click wrappers; row-targeting actions take a numeric `index`,
never a raw selector.

---

## The wizard pipeline (8 steps)

Each step is addressable by URL via `useStepNavigator`.

| # | Step | URL | What runs | Outputs |
|---|---|---|---|---|
| 1 | Upload | `/signatures/new` | First-pass analyzer over uploaded source | Signature created with `elements[]` |
| 2 | Interactable | `/signatures/:id` | Hand-review + optional re-analyze (LLM) | Edited interactive subset |
| 3 | Informational | `/signatures/:id/informational` | Deep informational pass (LLM) | Read-target selectors |
| 4 | Relationships | `/signatures/:id/relationships` | Relationship graph analyzer (LLM) | `{nodes, edges}` semantic graph |
| 5 | User flows | `/signatures/:id/flows` | Flow analyzer (LLM) | DFA-shaped flow graph JSON |
| 6 | **Functions** | `/signatures/:id/functions` | Catalogue generator (LLM) + hand-editing | State + action functions |
| 7 | **Validate** | `/signatures/:id/validate` | An agent runs each function on the page and fixes it ([Validate](#validate-test-and-fix-each-function-on-the-page)) | A verdict per function; fixed bodies (with undo) |
| 8 | **Run** | `/signatures/:id/run` or `/runs/:id` | gather → plan → execute | State snapshot, plan, execution envelope |

Steps 1–7 are **signature-scoped** (per component, done once). Step 8 is
**run-scoped** — one pass per user request.

One more signature page sits beside the wizard: **Learn**
(`/signatures/:id/learn`) records the user operating the component and learns
elements and flows from it ([Learn by watching](#learn-by-watching-recordings)).

The eight steps are **Manual** mode. An **AutoPilot** signature shows four:
Learn, Functions, Validate, Run (see below).

### AutoPilot and Manual

Creating a signature (`/signatures/new`) first asks how to work on it. The
answer is `signatures.mode` (`SignatureModes`: `AutoPilot` | `Manual`; the
column defaults to `Manual`, so every older signature stays Manual). It only
decides what the author sees and whether recordings are learned from by
themselves; switching (`PATCH /api/signatures/{id}/mode`, the **Show advanced
(Manual)** / **Switch to AutoPilot** button beside the step bar) loses nothing.

**AutoPilot is for someone who does not read code.** It starts with a name and
an optional description (no source upload) and goes straight to Learn. The
step bar shows **1 Learn · 2 Functions · 3 Validate · 4 Run**
(`StepIndicator autopilot`, step 0 is Learn), and the Manual-only routes
(`/signatures/:id`, `/informational`, `/relationships`, `/flows`) redirect to
Learn (`ManualOnlyRoute`). Pages are the same components with a `plain` switch,
not forks:

| Page | AutoPilot hides | AutoPilot shows instead |
|---|---|---|
| Learn | allowed origins (the attached tab's site is used), body capture, the Elements button, the recorder log, episodes, analyze / review / apply, auto-learn's agent log, costs and apply buttons | one status per recording (Learning… / Learned / Couldn't learn + **Try again** / Not learned yet + **Learn now**), a feed of what the user did, **Build functions** |
| Functions | code, schemas, Edit / Test / Add, "state / action" | the name in words (`AddCard` → "Add card"), the description, and the last validation verdict |
| Validate | origins, the agent's tool-by-tool feed, the body diff, cost | the function being checked (2 of 5, time so far), what Mazda is doing now with a timer ("Looking at the page…", "Trying «Add card»…", "Saving a fix…", "Thinking about the next step… 40 s"), a good-tries meter, the steps so far in plain words, plain verdicts, **Undo fix** |
| Run | gathered state JSON, step ids and timings, the raw log, the failure snapshot, usage, traces | the plan as plain steps ("Assign chart field — index: 11, role: «محور مبنا»"), **Do it**, what was done |

**Learning by itself** (`AutoPilotLearning`, a singleton). A recording of an
AutoPilot signature is analyzed on its own (small input) and applied with the
review dialog's default (every proposed element some recording used) as soon as
it ends. The learner is called from `RecordingHost.FinalizeAsync` after a clean
end, from a sweep at startup (`ListUnlearnedAutoPilotAsync`: recordings that
ended while the API was down), and when a signature switches to AutoPilot
(recordings made in Manual and never applied). It skips a recording that is not
`Completed` with actions, is already applied, already failed, or belongs to an
auto-learn section, or has no episodes. At most `MaxAtOnce` (2) run at once.
A stored proposal is applied without analyzing again.

**Showing progress.** Learning is one long AI call between quick steps, so
the learner keeps each recording's steps in memory (`LearnProgress`): *wait*
(only when no slot is free), *read* (how many steps, how long, what was
shortened to fit), *understand* (the AI call; the analysis reports through
`IAnalysisProgress` what the AI found), *check* (how many proposed elements
the recording confirms) and *add* (what was added or improved). Recordings
carry them as `learnSteps` while learning and for 10 minutes after, and the
Learn page shows them as a step list with a live timer, failures marked on the
step they happened in.

Building functions shows its steps the same way (`CatalogueBuilds`, a
singleton keyed by user and signature): *gather* (how many elements and
recordings), *write* (the AI call; then how many state and action functions),
*review* (how many bodies break a rule), *fix* (only then: the repair call and
how many came back fixed) and *save*. The generator reports through
`ICatalogueProgress`. `GET /api/signatures/{id}/functions/generate/progress`
returns the steps while the build request waits and for 10 minutes after; a
build that ends without finishing (an error, a dropped request) is marked
failed, never left running. The Learn page's Build functions shows them under
the button, and picks a running build up again after a reload.

Every apply (`RecordingApply.ApplyAsync`) holds the signature's lock
(`SignatureLocks`) from reading its elements to writing them back. Applying
replaces every element row, so two applies at once would each start from the
same elements and the last to commit would drop what the other added.

A failure is kept in `recording_sessions.learn_error` as a plain reason.
`POST /api/recordings/{id}/learn` clears it and tries again from a new
analysis, because the stored one may be what failed.

The recordings list says whether each one is being learned from now
(`RecordingDto.Learning`). A recording that should be learned from but is not
being learned shows "Not learned yet" with **Learn now**, the same endpoint
keeping its analysis, instead of an endless "Learning…". An auto-learn run of an
AutoPilot signature applies its analyzed sections at the end
(`AutoLearnApply.ApplyAsync`, the same code as its Apply button) and writes an
`applied` feed line. **Build functions** calls the catalogue generator; once
functions exist it reads **Rebuild functions** and warns that it replaces them
and their validation fixes.

**Validation in plain words.** The AutoPilot Validate page reads the same `__MZ_VAL__` feed
as Manual's, through `foldProgress` (`features/validation/plainProgress.ts`):
- the agent's `tool` event (a tool starting) sets what Mazda is doing now;
- the toolbox's result events (`tool`, `function-run`, `body-updated`, `report`) add a step;
- after a result, "Thinking about the next step" runs, with a timer, until the next tool
  starts.

Repeats merge ("Looked at the page ×3"). The good-tries meter follows `passes` from
`function-run`. Timings use the events' server time, so a reconnect's backlog keeps them.

**Each function's last verdict.** `SignatureFunctionDto.lastValidation` is the
latest finished `validation_functions` row for that function (Works, Fixed,
Broken or Skipped), with `undone` and `changedSince` (the function was saved
more than 5 s after the check, other than by undoing the fix). Regenerating the
catalogue makes new functions, which start unchecked.

---

## Runtime: gather → plan → execute

Three phases per request. Only the middle one involves an LLM. A
[workspace run](#workspaces-runs-over-many-signatures) adds one small LLM call
before them, which picks the sections the request needs.

### 1. Gather (deterministic)

`IStateGatherer` stitches every state function into an ephemeral spec, runs it
once against the connected browser, and collects the returns:

```json
{
  "signature": "todo-list@1.2.0",
  "capturedAt": "2026-08-09T13:22:04Z",
  "state": {
    "GetTasks": [{ "index": 0, "name": "buy milk", "priority": "med", "done": false }],
    "GetFilters": { "view": "all", "sortBy": "created" }
  }
}
```

Keys are function names; dependency-owned functions are namespaced
(`Cart.GetItems`). A function that throws lands as `{"__mz_error": "..."}`
rather than aborting the snapshot — the planner sees what was and wasn't
observed. Signatures with no state functions skip the browser round-trip
entirely.

The harness settles the page once before the first state function. Each state
function then has its own 30 s (`FunctionHarnessBuilder.StateFunctionBudgetMs`).
One that runs out, usually because it waits for something the page does not
show right now, lands as `{"__mz_error": "timed out after 30s …"}`, and the
other state functions still reach the planner.

### 2. Plan (the only runtime LLM call of a signature run)

`IPlanGenerator` sees the **action** functions, the state snapshot, and the
user's prompt. State functions are deliberately hidden from it — showing them
would tempt it into reading state mid-plan, which the contract doesn't support.

```json
{
  "reasoning": "buy milk is index 0 (not done). Mark it, then append the new task.",
  "steps": [
    { "id": "s1", "call": "DoneTask", "args": { "index": 0 } },
    { "id": "s2", "call": "AddTask",  "args": { "name": "buy bread", "priority": "high" } }
  ]
}
```

Flat sequence. **Literal arguments only** — no variables, no `$refs`, no
interpolation. **No control flow** — acting on N items means N explicit steps.
Every `call` is cross-checked against the catalogue at parse time; an unknown
name rejects the whole plan before anything runs.

Because gather already produced concrete state, the planner can resolve fuzzy
references itself ("the groceries task" → read the names, pick the index) and
write literals. That single design choice is what lets the plan format stay
this small.

Things the plan itself creates are not in the snapshot yet (a chart card it
adds, and that chart's data roles). The planner takes those from the
functions' descriptions: a description can list the values that apply to a
new item, as tart's `AssignChartField` lists each chart type's data roles as
the recordings showed them. A role is passed by its label (`role`), which the
body matches against the sections on the page.

**No plan is a decline, not a failure.** When the planner returns no steps
(the catalogue cannot do it, or nothing says which values to use), the run
is `Declined` and `failure_reason` holds the planner's reason. Nothing ran
and nothing went wrong; the run page shows it as a warning, and the MCP
result's status is `Declined`.

**The reasoning is English only, and only about the plan.** It never answers
the user's question or adds facts the snapshot does not show, and it names
page items in English; args keep the page's own names. When a reasoning
still contains letters other than Latin ones, one short call rewrites it in
English (`LlmPlanGenerator.IsEnglishOnly`).

**The author can stop the planning.** The Run page shows **■ Stop** while it plans.
- Planning answers inside its own request, so the page does not know the run's id yet:
  `POST /api/generations/plan/stop?signature=…` finds it by owner and signature, through the
  `RunStops` singleton.
- The handler plans on a token that the stop cancels. That ends the page read or the AI call;
  the bridge kills the `claude`/`codex` process when Mazda hangs up, so the stopped answer
  costs nothing more.
- The run is then `Stopped` (not `Failed`), with a reason. The plan request still answers
  `200` with it. The page stays on the prompt and shows "You stopped the planning."
- A lost request also cancels, but is not a stop (`Stoppable.Stopped` is only the author's).

### 3. Execute (deterministic)

`IPlanInterpreter` builds a second ephemeral spec — a dispatch table over the
action functions plus the plan as a JSON literal — and runs it. Each step emits
a structured `__MZ_EVENT__` line that streams through the existing
`IExecutionRegistry` to the SSE endpoint, so the UI renders per-step progress
live.

**Fail-fast:** the first failed step stops the run. Everything after it is
reported as `skipped`.

**The author can stop it.** The Run page shows **■ Stop** while it runs; it calls
`POST /api/generations/{id}/stop`.
- The interpreter runs on a `RunStops` token, and the runner stops the harness process. The
  step in progress is cut off, and the rest are `skipped`.
- The execution status becomes `Cancelled`; the steps that ran are kept.
- What a step already did on the page stays done.

**A time limit per step, not per run.** Each step races its own 60 s
(`FunctionHarnessBuilder.ExecuteStepBudgetMs`); the timer starts with the step
and is cleared when it ends, so a long plan of quick steps is never cut off. A
stuck step fails with `Step timed out after 60 s: <call> was still running`.
Playwright's test timeout (`steps × (60 s + 30 s) + 60 s`) is only a safety net,
for example if closing the browser hangs.

**Failure snapshot (forensics).** When a step fails while the page is still
there, the harness captures one bundle (`__mzCaptureForensics`): URL and
title, an accessibility snapshot, a trimmed DOM (scripts, styles and SVG
removed, password values blanked), form-field values, console output and page
errors, the network log around the failure, and a JPEG screenshot. Every probe
is time-boxed, and capturing never changes the run's outcome.
`ForensicsRedactor` scrubs URLs and bodies the same way recordings are
scrubbed, and headers are never captured. The bundle is stored on the run
(`generations.forensics_json`) and cleared when the run is executed again.
Function tests capture the same bundle.
- The run page shows the failing step's snapshot (`FailureSnapshot`).
- `GET /api/generations/{id}/forensics` returns the bundle;
  `GET /api/generations/{id}/forensics/network?urlContains&step&failedOnly`
  filters its network log.
- MCP agents get it through the debug tools (see [MCP server](#mcp-server)).

The terminal result is an **execution envelope**:

```json
{
  "outcome": "failed",
  "stepsTotal": 2,
  "stepsExecuted": 1,
  "steps": [
    { "id": "s1", "call": "DoneTask", "status": "ok",     "durationMs": 340, "error": null },
    { "id": "s2", "call": "AddTask",  "status": "failed", "durationMs": 120,
      "error": { "kind": "RuntimeError", "message": "..." } }
  ],
  "capturedState": { ... },
  "plan": { ... }
}
```

Envelopes embed the state and plan, so a historical run renders without a
second fetch. Error kinds: `SchemaMismatch`, `FunctionNotFound`,
`PreconditionFailed`, `RuntimeError`, `HarnessError`.

### Accepted limits of this design

- All state functions run on every request — no lazy/on-demand state.
- A plan can't observe between action steps; if the world shifts mid-plan
  (a modal opens, indices move), later steps hold stale assumptions and fail.
- Return values don't flow between steps. A workflow needing
  `CreateProject() → id` then `AddTaskTo(id, …)` is modelled as one compound
  action.

These are deliberate. Each keeps the contract small enough that the runtime
stays predictable.

---

## Workspaces: runs over many signatures

Mazda learns best on a narrow scope. One signature for a whole app has too many
elements, flows and functions for each LLM step to get right, so an app is
better taught as several small signatures, one per section. A **workspace** is
a folder that groups them, and a whole workspace can be run with one request.

### The tree

- `Workspace` (`Mazda.Domain/Modules/Workspaces`) has an owner, a name, a
  description and an optional `ParentId`. A signature has an optional
  `WorkspaceId`. Both are folders in the file-system sense: a signature sits in
  at most one workspace, a workspace in at most one parent, and with none they
  sit at the top of the shelf.
- `WorkspaceTree` (`Mazda.Application/Modules/Workspaces/WorkspaceScope.cs`)
  holds the rules: a workspace cannot move under itself or one of its
  descendants, and the tree is at most `Workspace.MaxDepth` (8) deep.
- Deleting a workspace moves its signatures and child workspaces up to its
  parent. Nothing inside is deleted.
- Moving a signature does not touch its derived caches: the catalogue does not
  depend on where it is filed.

### `RunScope`: what a run can call

Every runtime piece (`StateGatherer`, `LlmPlanGenerator`, `PlanInterpreter`,
`FunctionHarnessBuilder`) takes a `RunScope`
(`Mazda.Application/Common/Abstractions/RunScope.cs`): the signatures of the
run, each with its **namespace**, the workspace it sits in, and which
signatures embed it.

- A **signature run** is `RunScope.ForSignature(root, deps)`. The root's
  namespace is empty, so its functions keep their bare names; each dependency
  is namespaced by its sanitized name (`Cart.GetItems`). Plans made before
  workspaces existed keep working.
- A **workspace run** is built by `WorkspaceScopeResolver`: every signature in
  the workspace's subtree, in tree order (siblings by name), then the
  signatures they embed that live elsewhere. Every signature gets a namespace,
  so every call is qualified (`Orders.SetStatus`). Two signatures with the same
  name are told apart by their workspace's name (`Sales_Table`,
  `Catalog_Table`), then by `_2`, `_3`. A dependency shared by several
  signatures appears once. Signatures with no functions are left out.
- `RunScope.Qualify` / `SanitizeNamespace` is the only place names are made, so
  the planner's valid calls and the harness's dispatch table always agree.

### Picking sections, then gather and plan

`PlanRunCommand` takes a `SignatureId` or a `WorkspaceId`, never both. For a
workspace:

1. **Pick sections** (`IScopeSelector` → `LlmScopeSelector`, analyzer tier,
   ledger operation `scope`, trace span "pick sections (LLM)"). Its input is
   kept small: the request, the title and URL of the open tab, and an outline of
   the tree: workspace names and descriptions, signature names and the first
   sentence of their descriptions, and for each function its name, whether it
   reads or does, and the first sentence of its description. No schemas, bodies
   or state. Past 60k characters the function lines are dropped and every
   signature line is kept. It answers `{reasoning, signatures:[namespace…]}`;
   unknown names are dropped. With 3 signatures or fewer there is nothing to
   narrow, and the call is skipped.
2. `RunScope.Narrow` keeps the picked signatures and the signatures they embed.
   An empty pick ends the run as **Declined**, with the picker's reasoning,
   before anything touches the page.
3. The narrowed scope is stored on the run (`generations.scope_json`: names,
   namespaces, workspace path and the reasoning). Executing the run rebuilds the
   scope from it (`RunScopeLoader.ForGenerationAsync`), so a rename between
   planning and running cannot change a call name, and only the picked bodies
   are compiled into the harness.
4. **Gather and plan** run over the narrowed scope as for a signature. The
   planner's payload is the workspace tree: each workspace's name and
   description, each signature's name, namespace, description, the signatures
   that embed it, and its actions with full schemas, then the components they
   embed, then the state. A short **workspace rules** section is added to the
   system prompt: calls are always `Namespace.Function`; a section that is not
   on screen shows as empty or `__mz_error` state, so navigate there first if
   the catalogue offers a way, and decline rather than invent values.

**Gather never navigates, by design.** It reads only what the open page
shows; a picked section that is not on screen reads as empty. Mazda does not
visit other pages to read them, so the user's page is never moved around
behind their back. A plan may still navigate as one of its steps (a section's
navigation action), but a request that needs a row from a section that is not
open, such as "ship Ali's order" asked from Settings, is declined: the user
opens that section and asks again.

The run page shows a **Sections used** card: the signatures picked, where each
sits in the tree, and the picker's reasoning. A plan's step names read as
"Set status · Orders".

### MCP tools on a workspace

An `McpTool` targets a signature or a workspace (`signature_id` /
`workspace_id`, exactly one). A workspace tool's description lists the
workspace's sections and their actions with parameter names; an invocation goes
through the same pick → gather → plan → execute path as the run page.

### Learning reuses what the app already has

A signature in a workspace is learned next to others that already have
functions. `WorkspaceNeighbours` finds them: every other signature under the
signature's **top-level** workspace, cousins included (the user's decision:
another branch may already have made what this one needs), plus the
dependencies they embed. They are ordered by tree distance: the own workspace
first, then each step up and back down, shared dependencies last. Names are
those a workspace run of the whole tree would use (`WorkspaceScopeResolver.Build`,
so `Sales_Table` / `Catalog_Table` on a collision). A signature in no workspace
reuses nothing.

- **Learn automatically** gives the agent these functions and a `use_function`
  tool to set the page up with them (see [the agent's tools](#learn-automatically-auto-learn)),
  so what they do is never recorded and never learned again.
- **Building functions** passes them to the generator as "Functions Mazda
  already has elsewhere in this app" (`ExistingFunction`, about 8k characters,
  nearest first). It must not write a function that does what one of them
  does; when one of its functions needs theirs first, it says so in
  `preconditions` ("Needs a chart card; Charts.AddChartCard adds one"). The
  gather step says how many will not be written again.
- `GET /api/signatures/{id}/usable-functions` lists them for the Learn page.

At runtime nothing changes: to create a chart and then configure it in one
request, run a workspace that holds both signatures (their common parent or
above). A run of the signature alone only has its own functions.

### Trying it

`tools/workspace-demo` is a small shop back office made for this: a sidebar and
four sections (customers, orders, products, settings), each in its own file so
each becomes its own signature, two of them named "Table" on purpose. Only the
open section is in the page, so a cross-section request has to navigate.
Its README has the tree to build.

---

## Backend layout

Clean-architecture .NET 8 solution:

```
backend/
  Mazda.sln
  src/
    Mazda.Domain/         ─ Pure domain entities + value objects
    Mazda.Application/    ─ CQRS use cases (MediatR), validators, ports
    Mazda.Infrastructure/ ─ EF Core, LLM clients, runner, harness builder
    Mazda.Api/            ─ Minimal-API endpoints, DI, auth, Program.cs
```

Key cross-cutting tech:

- **MediatR** for CQRS dispatch (every use case is `IRequest<Result<TDto>>`).
- **FluentValidation** for command validation.
- **EF Core 8 + Npgsql** for persistence; schema is provisioned by
  `EnsureCreated` plus a sequence of idempotent `ADD COLUMN IF NOT EXISTS` /
  guarded `ALTER` blocks in `Program.cs` — no migrations folder.
- **LLM providers:** the OpenAI SDK against any OpenAI-compatible endpoint
  (OpenAI, OpenRouter, vLLM, Ollama, …), or the Claude Code CLI on the host
  through a small bridge. See [LLM ports and implementations](#llm-ports-and-implementations).
- **JWT bearer auth** for the REST API; MCP traffic uses the same tokens.

> ⚠️ Two traps this layout keeps setting. **(1)** `ExecuteSqlRaw` passes SQL
> through `string.Format`, so every literal `{` or `}` in raw SQL must be
> doubled. **(2)** Under `EnsureCreated`, removing a column from an EF mapping
> means fresh databases never create it — so every unrelated `ALTER` touching
> that column must be guarded on `information_schema`. Real EF migrations would
> retire both traps.

---

## LLM ports and implementations

The Application layer defines the contracts; Infrastructure implements them.

**Design-time** (`Mazda.Application.Common.Abstractions`):

| Port | Used by step | Output |
|---|---|---|
| `IComponentAnalyzer` | 1, 2 | First-pass element extraction |
| `IInformationalAnalyzer` | 3 | Deep read-target extraction |
| `IRelationshipAnalyzer` | 4 | Semantic graph `{nodes, edges}` |
| `IFlowAnalyzer` | 5 | User-flow DFA JSON |
| `IFunctionCatalogueGenerator` | 6 | State + action functions |
| `IFunctionFixer` | 6 | "Fix with AI": a new body for a function whose test failed |
| `IRecordingAnalyzer` | Learn | Elements and flows from recordings |
| `IBrowserAgent` | Learn automatically | Claude Code or Codex exploring one section through Mazda's browser tools (not a chat call) |

**Runtime:**

| Port | Phase | LLM? |
|---|---|---|
| `IStateGatherer` | gather | No |
| `IPlanGenerator` | plan | **Yes** — the only one |
| `IPlanInterpreter` | execute | No |

**Implementations** live in `Mazda.Infrastructure.Llm` (`LlmComponentAnalyzer`,
`LlmInformationalAnalyzer`, `LlmRelationshipAnalyzer`, `LlmFlowAnalyzer`,
`LlmFunctionCatalogueGenerator`, `LlmPlanGenerator`, `LlmFunctionFixer`,
`LlmRecordingAnalyzer`, `ClaudeBridgeAgent`) and
`Mazda.Infrastructure.Runner` (`FunctionHarnessBuilder`, `StateGatherer`,
`PlanInterpreter`, `LocalProcessScriptRunner`).

Each LLM class is a thin wrapper around `ILlmGateway` (see *Providers* below)
with a carefully-engineered system prompt and strict JSON output validation. The
catalogue generator and the plan generator both use the **generator** model
rather than the analyzer model — one writes real Playwright, the other needs
solid instruction-following to ground arguments in observed state.

**Providers.** Every LLM call goes through `ILlmGateway.ChatAsync(LlmTier.Analyzer|Generator, purpose)`
(`Infrastructure/Llm/LlmGateway.cs`), which picks the provider in effect and records the call
(see *LLM usage* below). Messages stay in the OpenAI SDK's types; the answer is an
`LlmCompletion(Text, Usage)`.
- `openai`: any OpenAI-compatible API with an API key (`OpenAiCompatibleChat`).
- `claude-code`: the Claude Code CLI on the user's computer (`ClaudeBridgeChat`). The API runs
  in Docker, so a host bridge, `tools/claude-bridge/bridge.mjs` (Node, no dependencies), runs
  one `claude -p` per call with the user's own login. That login never enters Docker. Mazda sends
  `POST /v1/complete {model, system, content[], timeoutSec}` with a Bearer token. The bridge
  and the API share `CLAUDE_BRIDGE_TOKEN` through `.env`.
  - **Isolation:** each call runs in an empty temporary folder, so there is no CLAUDE.md. It
    passes `--tools ""`, `--strict-mcp-config` and `--setting-sources ""`, so none of the
    user's hooks or settings apply, and `--no-session-persistence`. `--bare` cannot be used,
    because it does not read the subscription login.
  - **Images:** the input is stream-json, so pictures are real image blocks.
  - **Conversations:** a multi-turn exchange, such as the catalogue's repair round, is
    flattened into one user message that quotes the earlier answer
    (`<your_previous_answer>`, `<follow_up>`), because print mode takes one user turn.
  - **JSON mode:** there is none; the prompts already ask for JSON only, and
    `StripCodeFences` handles fences.
  - **Listening address:** the bridge listens on the docker0 address (what
    `host.docker.internal` resolves to on Linux), else 127.0.0.1, never 0.0.0.0 unless told.
  - **Limits:** at most 2 calls run at once; each process is killed at its timeout.
- `codex`: the Codex CLI on the user's computer, through the same bridge and the same
  `ClaudeBridgeChat`, which posts to `/v1/codex/complete` instead (an older bridge answers 404,
  shown as "too old to run Codex"). `tools/claude-bridge/codex.mjs` runs one `codex exec --json`
  per call.
  - **Isolation:** an empty temporary folder, `--ignore-user-config --ignore-rules --ephemeral
    --skip-git-repo-check`, `-s read-only`, `approval_policy="never"`, `web_search="disabled"`,
    and `--disable` for Codex's own tools (shell, unified exec, apps, plugins, browser and
    computer use, image tools, hooks, goals, multi-agent). Only flags that `codex features list`
    shows are passed, because an unknown one is fatal. The system prompt replaces Codex's base
    instructions through `model_instructions_file`.
  - **Images:** written to the temp folder and passed with `--image`.
  - **Usage:** `turn.completed` gives tokens (input includes the cached part, as in OpenAI's API)
    but no cost, so the ledger prices it from the price list by model. An empty model means
    Codex's own default, which the ledger cannot name.
  - **5-hour window:** `codex exec` does not report it. The bridge keeps one `codex app-server`
    process and asks `account/rateLimits/read`, at most every 15 s; the 300-minute window is the
    5-hour one.
- **Settings:** chosen in the UI (`/settings`) and stored in one installation-wide row,
  `llm_settings`. An empty field falls back to `.env` (`LLM_PROVIDER`, `LLM_*`, `CLAUDE_*`; the
  Codex fields have no `.env` values and fall back to Codex's own defaults), and
  `LlmSettingsResolver` (Application) is the one place that merges the two.
  - `LlmSettingsStore` caches the result for 30 s and is invalidated on save.
  - API keys are write-only: the API reports only whether one is saved. The bridge token
    lives only in `.env`.
  - `POST /api/settings/llm/test` sends "Reply with OK" through the settings in effect.
- **Waiting calls on screen:** an answer can take minutes, so `MeteredChat` also registers
  each call in `LlmActivity` (an in-memory singleton) while it waits. `GET /api/usage/activity`
  lists the signed-in user's open calls, and those that ended in the last 60 s.
  `LlmActivityBar`, mounted once in `App.tsx`, shows a card on every page while a call is open:
  - what it is for, in plain words ("Building the functions…");
  - how long it has waited, with a moving bar;
  - after 45 s, that answers can take minutes and when Mazda gives up (the timeout).

  It polls every 1.5 s while a call is open or the page waits on a request, and every 5 s
  otherwise, which catches background work such as AutoPilot learning from a recording. Between
  two calls of one job (catalogue, then repair), it reads "Finishing up…" instead of
  disappearing.

**Relationship vocabulary** (step 4): `labels`, `grouped-under`, `controls`,
`submits`, `opens`, `closes`, `mutually-exclusive`, `depends-on`, `refers-to`,
`sibling-of`, `list-item-of`, `value-of`, `related`. Direction matters —
labellers, controllers and members are always the `from` side.

### LLM usage

Every LLM call is recorded exactly as the provider reported it, failed and cancelled calls
included, in the ledger table `llm_calls` (never pruned, unlike traces).

- **One place records:** `LlmGateway.ChatAsync(tier, purpose)` wraps the provider in
  `MeteredChat`. Each call writes one row through `ILlmUsageRecorder` (its own unit of work,
  never throws) and adds an `llm` node with the usage to the current trace.
- **Token kinds, one convention for every provider:**
  - `input` is uncached input only;
  - `cache_read` and `cache_write` are separate, because they are priced differently;
  - `output` includes reasoning, and `reasoning` is the part of it spent thinking.

  OpenAI's `prompt_tokens` includes cached tokens, so they are split out. The response is read
  as raw JSON, because the SDK drops `cached_tokens`, OpenRouter's `usage.cost` and proxies'
  cache-write counts. The bridge returns Claude Code's per-model `modelUsage`.
- **Cost:**
  - `reported`: the provider said, as Claude Code (API list price; not billed per token on a
    subscription) and OpenRouter do.
  - `estimated`: tokens × the price list in Settings (`llm_settings.prices_json`, built-in
    OpenAI prices when empty). A model matches its exact name or a dated snapshot of it, never
    a mere prefix. The prices used are stored on the row, so editing prices never rewrites
    history.
  - `unknown`: neither of the above.
- **Attribution:** `LlmUsageContext` is an AsyncLocal, like `TraceContext`.
  - `LlmUsageScopeBehavior` opens it for every MediatR request, with the owner and a kind
    named after the request.
  - Handlers that reach the LLM name their subject with `SetSubject`, e.g. run → generation,
    catalogue → signature, function-fix → function.
  - Background work started with `Task.Run` inherits it; the auto-learn and validation
    engines open their own (`autolearn` / `validation` → the run).
  - Calls with no scope are still recorded, as `unattributed`.
- **API:**
  - `GET /api/usage/calls?subject=` returns the calls and totals of one subject (a run, a validation run…);
  - `GET /api/usage/subjects?ids=` returns totals for lists;
  - `GET /api/usage/summary?from&to&tz` returns totals, per day, per model, per kind and the
    latest calls.
- **UI:**
  - the Usage page (`/usage`);
  - a usage panel on the run page;
  - tokens and cost in the runs list;
  - an LLM line in each trace;
  - the price list in Settings.

---

## Runtime helpers injected into generated code

Function bodies are not pure raw Playwright. `LocalProcessScriptRunner` injects
a set of TypeScript helpers into every spec before execution, but only those the
code actually references (regex-gated detection):

- `__mzClick(locator)` — robust click that retries past detached nodes and
  intercept-overlay issues, falling back to `dispatchEvent`.
- `__mzSelectOption(page, trigger, text)` — framework-agnostic combobox /
  tree-select picker. Pre-baselines visible popups, observes which one opened,
  types the filter text, finds the option scoped to that popup, clicks it, then
  dismisses any lingering popover. Includes Persian/Arabic-Indic digit
  normalisation, ZWNJ stripping, and bidi-mark cleanup.
- `__mzPointerDrag` / `__mzPointerSwap` — pointer-event DnD that works with
  @dnd-kit, react-beautiful-dnd, Angular CDK, etc.
- `__mzConnectViaHost` — rewrites `chromium.connectOverCDP('http://localhost:9222')`
  to `host.docker.internal` automatically.

Function bodies use these freely with no declaration — `FunctionHarnessBuilder`
emits `connectOverCDP('http://localhost:9222')` in every harness preamble and
the runner's existing rewrite + injection path handles the rest.

Two further runner behaviours worth knowing:

- **ANSI stripping.** `StripAnsi` removes CSI/OSC/two-byte escape sequences —
  and bare CSI bodies whose `ESC` was eaten upstream — from every captured line
  before it reaches the registry or the persisted log. Without it the browser
  renders `[33m` / `[7m` garbage inside `<pre>` blocks.
- **No colour env vars are set on the child.** Playwright hard-codes
  `FORCE_COLOR=1` on the workers it spawns (`runner/workerHost.js`). A
  `NO_COLOR` set on the parent is inherited into that worker, Node sees the
  conflict and emits a warning through `process.emitWarning` — which is
  *deferred*, so it can land between the two `console.log` calls a harness uses
  to fence its JSON payload and corrupt it. We cannot stop Playwright setting
  `FORCE_COLOR` on its own children, so the fix is not to create the conflict.
  `StripAnsi` was already doing the real work.
- **Fenced payloads are parsed per line, not concatenated.** For the same
  reason: anything can race into the fence. `HarnessOutput.ExtractFenced` picks
  the interior line that parses as JSON rather than gluing the interior
  together.
- **Trace hand-off.** After a failed run the runner prints the path of
  `test-results/.../trace.zip` plus the `npx playwright show-trace` command to
  run on the host.

---

## Playwright authoring rules

These are the accumulated lessons from watching generated browser code fail.
They were originally hard rules in the old test-generator prompt; they now
govern **function bodies** — whether written by `LlmFunctionCatalogueGenerator`
or edited by hand on the Functions page. Every one exists because a specific
run broke.

**Selectors and indexing**

- **Selector ladder.** Signature selector → Playwright accessibility locator
  (`getByRole` / `getByLabel` / `getByPlaceholder` / `getByText` / `getByTitle`)
  → attribute selector. Never invent a selector that appears in neither the
  signature nor the source.
- **Don't re-scope.** Pass signature selectors to `page.locator` directly; never
  chain them onto unrelated containers. Disambiguate with `.nth(i)`, not by
  adding a parent.
- **Never positional CSS.** No `:nth-of-type(n)`, `:nth-child(n)`,
  `:first-of-type`, `:last-child` for "the n-th of the matched set" — always
  `.nth(i)` / `.first()` / `.last()`. This rewrite obligation holds even when
  the signature itself emitted the pseudo-selector.
- **Read `elementLogic` first.** Before picking an index or assuming an element
  exists, check its logic note — it carries lifecycle, conditional rendering,
  and cardinality relationships that the selector alone doesn't express.

**Element categories**

- `interactive` → an action target. `informational` → read, assert, sort or
  filter by, to identify *which* interactive target to hit.
- Don't click an informational element; don't read a button's label as data.

**Interactions**

- **Clicks** go through `__mzClick`. A raw `.click()` hard-fails on the things
  real UIs are full of: hover-revealed icons, `pointer-events: none` ancestors,
  absolutely-positioned overlays, the screen-reader-only file input behind a
  styled uploader.
- **Dropdowns.** Never `locator.selectOption(...)` for a custom widget — use
  `__mzSelectOption`, which scopes the option search to a popup that became
  visible *after* the trigger click. Plain HTML `<select>` is the only exception.
- **Drag** defaults to `__mzPointerDrag(page, source, target)`. `dragTo` only
  when the source is HTML5-native (`draggable="true"` or a natively draggable
  tag). When a `draggable`-typed interactive element exists whose description
  references reordering the same entity as another element, *that handle* is the
  drag source — not the parent card.
- **Swaps** use `__mzPointerSwap(page, items, i, j)`. Writing the two-drag
  sequence by hand is banned, and a single drag is a *reorder*, not a swap, in
  most sortable libraries.

**Reading and asserting**

- **Swap assertions test identity, not position.** `boundingBox().y` does not
  change when two items swap — slot positions are fixed. Compare `innerText`,
  `data-testid`, `data-id`, or a stable child instead.
- **Don't mix text APIs.** `.innerText()` inserts `\n` between block children;
  `toHaveText` reads `textContent`, which doesn't. Either capture both sides
  the same way and use `expect(x).toBe(y)`, or capture with `.textContent()` to
  match `toHaveText`.
- **Guard attribute reads.** Never pass a possibly-`null` `getAttribute(...)`
  result into `toHaveAttribute(...)` — Playwright throws a TypeError, and
  TypeScript's `!` is compile-time only. Null-check explicitly or fall back to
  text-based identity.

**Hygiene**

- No `TODO` / `FIXME` / placeholder comments in a body.
- No `page.pause()`, `page.screenshot()`, or `console.log` — the harness owns
  observability.
- No hard-coded test data: `AddTask` takes `name` as a parameter; it never
  bakes in `"buy milk"`.
- No network, clock, or LLM calls — runtime determinism is the whole point.

> The catalogue generator's system prompt currently enforces the naming,
> parameter, return, selector-discipline, coverage and anti-pattern rules, plus
> the `__mz*` helper contract. The finer interaction and assertion rules above
> are **not all encoded in it yet** — they are the natural next additions when a
> generated body gets one of them wrong.

`LlmComponentAnalyzer`'s prompt carries its own accumulated rules: CSS
combinator semantics, drag-handle detection across Angular CDK / @dnd-kit /
react-dnd / react-beautiful-dnd / generic markers, and the requirement that
conditionally-rendered elements get an explicit logic note.

---

## CDP attach: the three-problem stack

The user's Chrome runs on their Windows host with
`--remote-debugging-port=9222 --remote-debugging-address=0.0.0.0`. The runner
lives in a Linux container. Three problems stack up, and the rewrite +
`__mzConnectViaHost` injection solves all three:

1. **TCP reach.** The container can't hit `127.0.0.1:9222`. The rewriter swaps
   loopback hosts in `connectOverCDP` URLs to `host.docker.internal`.
2. **HTTP `Host:` check.** Chrome v111+ rejects any `Host:` other than
   `localhost` on `/json/version`. The helper fetches the version probe via raw
   `node:http` with `Host: localhost:<port>`.
3. **WS `Host:` check and a wrong echoed URL.** Chrome's `webSocketDebuggerUrl`
   reflects the `Host:` we sent — so it advertises `ws://localhost:9222/…`,
   which from inside the container resolves to the container's own loopback
   where nothing listens. The helper rewrites that host back to
   `host.docker.internal`, then connects with
   `connectOverCDP({ endpointURL, headers: { Host: 'localhost:9222' } })` so the
   WS upgrade spoofs `Host` too.

### Which tab it drives

Connecting is only half the problem: a Chrome with five tabs open has five
candidate pages. Harnesses used to take `contexts()[0].pages()[0]` — the first
target Chrome reports, which is neither the focused tab nor tab order.

MAZDA now carries a **per-user browser attachment**: a CDP `targetId` stored on
`user_settings`, picked from the panel behind the TopBar chip, and applied
identically by gather, execute and function tests. The harness resolves it by
scanning every context and matching `Target.getTargetInfo`, and throws — rather
than falling back to the first page — when the attached tab is gone.

Listing tabs from the API needs the same `Host: localhost:<port>` spoof as
problem 2 above; `CdpClient` applies it. `FUNCTION_CATALOGUE.md` §12 has the
full design.

**The rewriter only touches `connectOverCDP` calls.** Everything else in a spec
— `page.goto` arguments, URL-prefix matchers, comments — is left verbatim. An
earlier blanket rewrite mangled a `TARGET_PREFIX` string the script compared
against the live page URL; that is no longer the behaviour and must not be
reintroduced.

---

## Learn by watching (recordings)

The source-driven wizard steps can't see inside components that ship without
usable source, such as third-party libraries and closed bundles. Recording
fills that gap. The user operates the attached tab, and MAZDA watches through
CDP and learns from what the page actually did.

**Pipeline:** record, then condense into episodes, then analyze (LLM), then
review and apply. The episodes also ground catalogue generation.

| Stage | Where | What happens |
|---|---|---|
| Record | `Runner/RecorderScriptBuilder.cs`, `Runner/Recorder/recorder-page.js`, `Runner/RecordingHost.cs` | A long-lived Playwright spec attaches to the tab and runs with `test.setTimeout(0)`. It exposes a binding and injects the page script, both into current documents (`frame.evaluate`) and future ones (`page.addInitScript`, page-scoped so it never touches other tabs). It also enables CDP `Network` on its own session and follows main-frame navigations. Each event goes to stdout as one `__MZ_REC__ {json}` line. |
| Persist | `RecordingHost` | Lines are parsed, sanitized (`PayloadSanitizer`) and batched into `recording_events` every 1 s or 100 events. A compact copy (no bodies) goes to `IExecutionRegistry`, which feeds `GET /api/recordings/{id}/stream`. |
| Condense | `Application/Modules/Recordings/EpisodeBuilder.cs` | Deterministic, no LLM. Events are grouped by action id into episodes: action, target (best selector plus candidates), effects (appeared / disappeared / changed / text), network, `urlBefore` and `urlAfter`, settle time. Fills are merged, repeats collapsed, URLs templated (`/items/{id}`), and the result is fitted to 60k chars: bodies, long effect lists and extra selectors go first, then episodes are cut to a short form (`brief: true`, `effectCounts` instead of `effects`), repeats first, then from the end. Only if even that does not fit are the last episodes left out, counted in `omittedEpisodes`. Recordings fitted the old way (end dropped, no count) are rebuilt from their stored events when analyzed or learned from again (`EpisodeRefresh`). |
| Analyze | `Llm/LlmRecordingAnalyzer.cs` + `ProposalValidator` | `AnalyzerModel` proposes elements and flow-graph additions. The server drops any selector that wasn't observed. |
| Apply | `RecordingMerge` | A purely additive merge. New elements get `Origin = Recorded`, existing ones may get "Observed: …" appended to their logic, and flows are unioned by id. It uses `ElementChangePolicy.InvalidateOnlyIfExistingSelectorsChanged`, so the catalogue and relationship graph survive. |
| Ground | `GenerateFunctionCatalogueHandler` → `LlmFunctionCatalogueGenerator` | Completed sessions with `UseForGrounding` add an "Observed behaviour" block to the prompt. It is authoritative for timing and effects: wait on observed effects and responses, never `waitForTimeout`. |

**What is captured about structure.** A clicked target carries its
*collection*: when it sits in a repeated set, the recorder emits a selector
matching every item (`#list > li`), the item count, its index, the path from
the item to the target, and an outline of the item. Every appeared element
carries an outline of its meaningful descendants: classes, `data-*`
attributes, roles, labels, checked/value/options, and text as `textContent`
(with a flag when CSS `text-transform` changes how it displays). Lists that
rebuild on every update show up as "items removed + re-added".
`EpisodeBuilder` diffs each re-mounted item against its previous outline and
records `itemChanges` (e.g. `article.task data-done false → true`). Items that
did not change are marked `rerendered` and lose their outline.

**Analysis is joint and follows the source-analysis rules.**
- **Inputs and model.** `POST /api/signatures/{id}/recordings/analyze` sends
  every completed recording to `LlmRecordingAnalyzer` in one call, on the
  generator model.
- **Rules.** The prompt carries `SignatureRules`: the type vocabulary, the
  mandatory list + listitem pairs for repeating containers, read-target
  criteria and logic notes. These are the source analyzers' rules, restated
  for observation.
- **`fresh`.** With `fresh`, previously learned elements and the flow edges
  recordings added (`source: "recorded"`) are hidden from the model. Applying
  with `replaceLearned` then replaces them rather than adding overlapping
  variants. Source-derived and hand-written flows are kept either way. The
  apply runs in one database transaction, and LLM values are clipped to the
  column limits.
- **Budget.** One analysis sends at most 240k characters of episodes. When
  more recordings are selected, the newest ones that fit are used and the
  proposal notes say how many were left out.
- **Validation.** `ProposalValidator` accepts observed selectors, collection
  item + path, and outline paths under their item, or a combination of those.
  A bare row-relative path (`button`, `span.title`) only counts after a known
  anchor, never on its own.
- **Acted-on check.** Each element's evidence (`"recording:episode"`) is
  resolved to the targets the user actually clicked, typed into or dragged. An
  interactive element whose selector doesn't fit any of them is flagged
  `untried` ("never used in a recording", unchecked by default; its logic is
  prefixed "behaviour inferred"). A `matchesExisting` pointing at a *learned*
  element the evidence never touched is dropped, so a sibling control (the
  pencil next to the ×) can't absorb what was learned about the one clicked.
  An ungrounded selector is rewritten to its `matchesExisting` target or
  dropped; it never survives as itself.

**Intent in, understanding out.** Each recording has an optional user
*intent* ("archive a task, not delete it"), editable at any time. The analyzer
treats it as the stated goal but follows the episodes. For every session it
returns a *title* and an *understanding*: a plain-language readback of what it
saw, which calls out contradictions with the intent. The title replaces the
timestamp label until the user renames the recording (`LabelIsAuto`). The user
compares intent with understanding, refines the intent and re-analyzes.
Function generation receives each recording's title, intent and understanding
alongside its episodes, so action names follow the user's wording.

**Option sets.** A recording usually shows only the few options of a menu or
palette the user hovered or picked. The analyzer records the set's total size
and where labels come from (text, attribute, or a hover tooltip); the
catalogue generator treats observed names as examples, never an `enum`, and
emits a `Get…Options` state function listing every option
(`{index, name, group}`) plus an action taking `name` and/or `index`. Angular
dev-mode comment rewrites (`bindings={…}`) are not recorded as text changes.

**Actions don't check outcomes.** A catalogue action performs its
interactions and then waits only for the network responses they trigger
(`waitForResponse`, registered before the click). No `expect`, no
`waitForTimeout` / `waitForFunction`, no waiting for what the UI shows
afterwards — the planner reads state functions for that. Waits that the
*next* interaction in the same function needs (a menu before clicking an
option) are fine. `CatalogueBodyLint` enforces it: violating actions get one
LLM repair round, then any trailing UI wait still left is stripped.

**Resolve by waiting, settle between steps.** Functions find targets with
waiting locators (`filter({ hasText })`, `nth`) and wait for a list before
reading it to turn a name into an index; they don't throw on instant
snapshots, open toggling menus only when closed, and await the requests their
interactions fire. `CatalogueBodyLint` flags snapshot-then-throw bodies and
actions that skip a request the recording showed. Between plan steps the
execute harness runs `__mzSettle`: it waits until no XHR/fetch has been in
flight and the DOM has been quiet for 300 ms (cap 5 s) — a pause, never a
failure.

**No dead waits.** A wait that runs out its timeout when the thing it waits
for does not happen costs that timeout on every run, and traces showed these
were most of a run's time. Two rules, held by `CatalogueBodyLint` (one LLM
repair round for the generator; fixes from validation that break them are
rejected):
- *An action waits only for the request its interaction itself sends every
  time*, never for follow-up requests (a refresh the app starts after the
  change), and never optionally (`waitForResponse(…).catch(…)`): when that
  request does not come, every call pays the full timeout. The settle between
  steps covers the follow-ups.
- *A state function never waits.* It reports what the page shows now, and an
  empty list or a missing panel is a valid answer. No `waitFor` before reading
  (the gather harness settles the page once before the first state function),
  and no `textContent()` / `getAttribute()` / … on an element that may be
  absent unless `count() > 0` was checked: they wait the whole action timeout.
  Waiting is fine only right after the function's own interaction (opening a
  menu, hovering for a tooltip). Reading such a revealed label stays short and
  tolerant (`waitFor({timeout: 1500}).catch(…)`, `textContent().catch(() => '')`):
  one slow tooltip must leave one label empty, not fail the function. The
  repair round changes only the lines the lint named, so it cannot strip that
  tolerance while fixing something else. Swallowed waits (`waitFor(…).catch(() => {})`)
  that survive the repair round are stripped: they can only delay.

**Identifying attributes.** Besides test ids and `data-*`, the recorder keeps
short semantic attributes (`icon`, `name`, `title`, `aria-label`,
`formcontrolname`, … and any token-like input on a custom element) on targets,
ancestors and outline items, and uses one in path steps:
`app-icon.icon-12[icon="close"]` instead of `:nth-of-type(2)`. Framework
bookkeeping (`_ngcontent-*`, `ng-reflect-*`) is ignored. A click on an icon's
`<svg>` resolves to the icon component around it (the first custom element or
element with a key attribute), unless a real control wraps it closely.

**Action boundary.** An action opens a mutation window on `pointerdown`, not on
`click`, because many libraries (react-select, MUI, AntD) open popups on
mousedown. The window closes after 300 ms of DOM quiet, 3 s after it opened,
when the next action starts, or on stop. Network is attributed to the last
action boundary within 3 s; anything outside that is background traffic.

**Selectors.** Candidates come in preference order: test-id, non-generated
`#id`, Playwright `role=…[name=…]`, stable attribute, `text=`, library class,
CSS path. Each candidate with a CSS form carries a page-time match `count`.
"Best" means the first *semantic* candidate that is unique or unverifiable;
a CSS path is used only as a last resort.

Role selectors are emitted only when the name is one Playwright will compute.
Names taken from text content count only for roles that allow it (button,
link, option…), so you will never see `role=listbox[name="<its options' text>"]`.

**Hover.** Icons and menus that only show on hover are captured in two ways:
- *Hover episodes.* Hover opens no window by itself, so the recorder remembers
  the element under the pointer. A mutation batch within 700 ms that touches
  it (its ancestors, or a floating popup / tooltip) opens a `hover` window
  retroactively; leaving that host can produce an `unhover`. The window becomes
  an episode only if something beyond the host's own hover styling changed.
  `EpisodeBuilder` folds a matching `unhover` into the hover
  (`revertsOnLeave`) and collapses a sweep over list rows into one episode.
- *`revealedBy` on targets.* A click / fill / drag target gets
  `revealedBy: { on: "hover", host, hostCollection?, inner, via }` when it
  appeared during the last hover (`js`), disappears when the host's hover
  classes are removed for a moment (`class`), or matches a stylesheet rule
  `<host>:hover <…>` that reveals it (`css`; pure CSS hover changes no DOM).
The analyzer writes "Only visible while hovering …" into the element's logic,
and generated functions `row.hover()` before `__mzClick`.

**Privacy.**
- Sensitive inputs are masked *in the page* before anything crosses the
  binding: password, card and OTP autocomplete fields, name/label patterns,
  and `[data-mz-mask|data-private|data-sensitive]`.
- Text typed into rich-text (`contenteditable`) editors is treated as input
  too: it is never used as a name or text candidate, and with "mask every
  typed value" it never appears in text mutations. That setting also drops
  `<select>` option values and request bodies (response bodies are kept).
- Bodies and URLs are redacted again server-side, by key: JSON (including
  truncated JSON, and whole subtrees under credential keys such as `token`),
  form-encoded and multipart bodies, query strings, and key=value URL
  fragments (`#access_token=…`).
- Headers are never stored.
- An origin allowlist applies to both the page script and the network capture.
  It defaults to the attached tab's origin.

**Lifecycle.**
- One active recording per user.
- Stop writes the runner's `MAZDA_STOP_FILE`. The spec flushes page buffers and
  disconnects. The runner kills the process only after a 10 s grace period.
- A closed tab ends the session as Completed with a note, so the captured part
  can still be analyzed.
- An API restart marks orphaned sessions Failed on boot.
- Caps are 30 min, 5,000 events and 20 MB.
- Stop and orphan clean-up are conditional status updates, so they can never
  overwrite a session the recorder has just finalized.
- The live feed is kept in memory for 2 minutes after the session ends; the
  stored events are the record. A stream request for an unknown recording
  ends immediately.

**Re-analysis keeps recorded elements.** Re-analyze interactive and the
informational pass rebuild elements from source. Both preserve
`Origin = Recorded` rows, because the source analyzers can't see them.

**Signatures without source.** Upload has a "No source? Create & learn by
watching" action that creates an empty signature. `SignatureDto.HasSourceCode`
lets the UI hide the source-driven steps.

---

## Learn automatically (auto-learn)

"Learn by watching" still needs a person to use the app. Auto-learn removes
that step: Claude Code explores the attached tab on its own for as many minutes
as the author allows, while ordinary recordings watch.

**Responsibility first.** The agent really uses the app: it creates, edits,
deletes, submits, and accepts confirmation dialogs. Mazda blocks nothing except
leaving the app's own sites. So the start request must carry
`acceptRisk: true` (the panel's "I take responsibility" checkbox); the
validator rejects it otherwise, and the run stores `risk_accepted_at`.

**Flow.**
1. *Start* (`POST /api/signatures/{id}/autolearn {minutes 1–120, focus?,
   acceptRisk, allowedOrigins?}`) checks:
   - the provider is Claude Code;
   - the bridge's `/health` lists the `agent` capability;
   - a tab is attached;
   - no recording or other run is live.

   The allowed origins default to the attached tab's origin. The run starts
   `Running` with a deadline of start + minutes, and `AutoLearnLauncher`
   launches `AutoLearnEngine` in the background (the same pattern as round
   trips).
2. *Explore.* The engine starts the driver once, then loops until the deadline
   (no new turn with under 60 s left), until the agent calls `stop_exploring`,
   or until a stop. Each loop iteration is **one short agent call**: a fresh
   `claude -p` with at most 60 turns. Its prompt carries the time left, the
   current url, the focus (when given, a hard scope: the agent picks goals only
   inside it, never opens areas the author excludes, and calls `stop_exploring`
   once the scope is covered), and the `ExplorationLedger`:
   - one line per finished section (`#4 [Edit dialog] Rename a todo → learned: …`),
     the last 40;
   - "Seen but never tried yet": controls seen in any snapshot but never acted
     on (role + name, up to 40), which pushes the agent towards coverage.

   In the call the agent looks (`snapshot`), opens a section with
   `begin_section{area, intent}`, acts, and closes it with
   `end_section{outcome: learned|partial|failed, summary, learned}`. The engine
   then gives it 15 s to stop by itself before cancelling it. At the deadline
   the tools answer "time is up" and the agent gets 30 s to close its section.
   A section still open when a call ends is closed `CutShort`.
3. *Analyze.* Every closed section with at least one action, and not
   `Failed`, goes to the run's `AnalysisQueue`, which analyzes **one recording
   per call**. The agent and the analyses share the CLI bridge's parallel slots
   (`CLAUDE_BRIDGE_MAX_PARALLEL`, 2 by default), which the bridge reports as
   `maxParallel` on `/health`. While exploring, analyses use every slot but one
   (at least one), so the agent never queues for a slot; queuing cost it up to
   a minute before each section. Once exploring is over they use every slot (at
   least two, at most four; `AnalysisQueue.WorkersFor`). The `run-started` feed
   event shows the numbers. Raise `CLAUDE_BRIDGE_MAX_PARALLEL` (and restart the
   bridge) for more analyses alongside exploring. The selectors already proposed go in as known
   (`alsoKnown`), so later analyses add mostly what is new. Two analyses running
   side by side may propose the same control; applying merges by selector. When exploring ends the run shows `Analyzing` until
   the queue is drained, then `Completed`.
4. *Apply* per section (the usual `ProposalReview`, from
   `GET /api/recordings/{rid}/proposal`), per area or all
   (`POST /api/autolearn/{id}/apply {sectionIds?|area?}`). Each proposal is
   applied in order, in a fresh scope, with the review's default (untried
   controls left out). `RecordingMerge` skips selectors the signature already
   has, so overlapping proposals do not duplicate elements, and applying twice
   is a no-op.

**Sections: how the operations are divided.**
- *Declared by the agent.* A section is an **area** of the app ("Todo list",
  "Edit dialog", "Settings page") plus **one intent** ("Delete a todo I
  created"). Browser actions are answered "call begin_section first" until one
  is open; `snapshot` and `wait` always work. Opening a new section closes the
  open one.
- *One recording each.* `SectionRecorder` (the engine's `ISectionControl`)
  creates the `autolearn_sections` row and starts a normal `RecordingSession`
  with intent `"<area>: <intent>"`, `AutoLearnSectionId` set, recorder caps of
  10 min / 1,500 events, and `TrustSyntheticSelect`. It waits for
  the recorder's `ready`; closing stops the recording and waits for it to be
  saved. Its database work uses fresh scopes, because the tools call it from MCP
  requests while the engine waits on the agent.
- *Split by size.* Before each action the toolbox checks `SectionLimits`
  (15 actions, 3 minutes, or 1,000 recorded events from
  `IRecordingHost.LiveCounts`). Past one, the section is closed `CutShort`
  ("split at the size limit") and continues as part 2, 3, … in a new
  recording, and then the action runs. Nothing is refused for size, and no
  recording grows large.
- *Grouped by area* in the UI (case-insensitive), with "Apply area".
- Recordings of `Failed` sections, of sections with no action, and of sections
  cut short (not by a split) with fewer than two actions get
  `UseForGrounding = false`.

**The driver** (`DriverScriptBuilder`, `BrowserDriverHost`, page side
`Runner/Driver/driver-page.js`):
- It is one long-lived Playwright spec per run, attached to the exact
  `targetId` like every harness. It reads `cmd-<n>.json` from `MZ_CMD_DIR`
  (`ScriptRunOptions.ExtraEnv`), runs the command, waits with `__mzSettle`, and
  answers `__MZ_DRV__ {n, ok, snapshot|error, note}` (a screenshot answers
  `{n, ok, shot}`: a JPEG it wrote in the command folder, which the host reads
  and deletes).
- Every action is real CDP input, so the recorder records it like a person's.
- A ref (`e12`) names one of the last snapshot's element handles, kept in Node
  in a map by number. The driver writes nothing into the page, so the recorder
  sees no noise.
- Refs are **stable**. Each observe passes the previous handles and their
  numbers to the page function, so a control still on the page keeps its
  number and a new one gets the next unused number. After a navigation the old
  handles are dead; the read is retried without them and numbering simply
  continues.
- The snapshot copies the recorder's role, name and sensitivity rules.
  Sensitive values are never shown to the agent (it may still type into such
  fields). The page text is `innerText`, which never contains form values.
- Native `alert`/`confirm`/`prompt` dialogs are **accepted** (a prompt with its
  default value) and reported to the agent. The recorder registers a no-op
  dialog listener so its own Playwright connection does not auto-dismiss them
  first.
- The allowed origins are baked into the spec. After any action that leaves
  them (a link, a redirect, `back`), the driver goes back to the last page on
  the app and says so. A popup on another site is closed.
- Clickables without a role are found by a pointer cursor on any tag, custom
  elements included (`<morva-icons>`). Only the outermost pointer element counts,
  and a pointer row of same-looking tiles lists its tiles.
- An open popup (a CDK overlay pane, `:popover-open`, a floating `menu` or
  `listbox`) is scanned first and its controls are listed first. Controls under
  something on top of them (a backdrop, an overlay, a fixed bar; found by
  hit-testing) are left out and only counted.
- A control with no name is named from its tooltip (`aria-describedby`), a
  `title`, an svg `<title>`, a `<use href>` or an icon component's attributes
  (`name`, `ng-reflect-name`, …). Failing that it gets a hint from its classes
  and its place in its row (`clickable (icon: chart icon) [3/8]`).
- Draggable items (`draggable=true`, `.cdk-drag`) are marked, and drop lists
  (`.cdk-drop-list`, `[dropzone]`) are listed as `dropzone`.
- The whole page (`snapshot`, and the page given with each turn's prompt) is
  capped: at most 150 controls and about 6k characters of page text.
- After an action the agent gets only what changed (`SnapshotText.AfterAction`):
  new controls, updated ones, refs that are gone and new lines of page text.
  Unchanged controls keep their refs and are not repeated. Another path, or more
  than 60 new controls, gets the whole page instead. Every tool result stays in
  the agent's context for the rest of its turn, so this is most of what a
  section costs.
- Each turn's prompt carries the page as the last turn left it. The driver
  still holds those handles, so the agent can `begin_section` and act without a
  look-only `snapshot` turn.
- An action waits at most 5 s (`DriverScriptBuilder.ActionMs`) for its control
  to become usable. When it gives up, the error names Playwright's reason, such
  as `<div class="cdk-overlay-backdrop"> intercepts pointer events`, so the
  agent knows what to close. A key pressed on a control that already has the
  focus (after typing into it) goes straight to the keyboard.
- **Charts an action redrew** (`Runner/Driver/driver-watch.js`). A chart drawn
  on a `<canvas>` changes no element, so the text after a drag that rebuilt it
  said "nothing visible" and the agent spent a turn on a full screenshot.
  - Around click, hover, type, press, select and drag (not scroll or
    navigation), the driver arms a watch: a `MutationObserver`, plus a
    fingerprint of each canvas. The fingerprint is a copy drawn into Mazda's own
    96×96 `OffscreenCanvas`; `getContext` is never called on the app's
    canvases, since that would create a context on one that has none.
  - After the settle it collects the canvases that changed or were added, and
    the large SVGs (at least 80×80 px, 20+ changed nodes; icons and spinners
    don't count). If a canvas changed, it first waits for the animation to end:
    readings 100 ms apart that match, at most 1.5 s.
  - Each one is widened to its card (ancestors at most 2.5× its area) and named
    by the card's first line of text.
  - The reply says `Redrawn: the chart «…»` and carries a JPEG of just those
    cards, cut from a plain screen copy (see `screenshot`): typically 5–12 KB.
  - The climb to the card passes through wrappers that have no box of their own
    (`<morva-bar-chart>`). If the card has no text, the title is taken from a
    little higher up.
  - No picture when more than 2 cards or over 40% of the viewport changed (a
    layout change), when the chart is off screen, after a hover that was not
    over that chart, or after a failed step. The text still names them.
  - `act` attaches at most one picture: the last step's. The feed's `tool`
    event carries `drawn` and `shotKb`.
  - Arming and collecting take 5–20 ms when nothing was redrawn, and neither
    changes the page (checked on a real Chrome). A crop takes 80–150 ms.
- Each `tool` event in the feed carries `actMs` (the action, settling included)
  and `lookMs` (reading the page afterwards). When settling ran out its 5 s,
  `settle` says why: the requests still open, or the element that kept
  changing.
- Settling (`__mzSettle`, shared with the test harnesses) ignores requests open
  for over 10 s, and a navigation forgets the requests of the page it
  replaced. After the agent reloaded a dashboard, every later action waited the
  full 5 s, which cost a run over 2 minutes.

**The agent's tools** (`AutoLearnToolbox`, served by `Mcp/AutoLearnMcp.cs` at
`POST /api/autolearn/{runId}/mcp`):
- The endpoint is anonymous at the HTTP level. Every request must carry the
  current agent call's bearer token: 32 random bytes, kept only as a SHA-256
  hash in `AutoLearnLive`, valid only while that call runs, compared in fixed
  time. Without it even `tools/list` is refused.
- The tools are `snapshot begin_section end_section stop_exploring click hover
  type press select drag act screenshot scroll navigate back wait use_function`.
- `act` runs up to 8 actions (click, hover, type, press, select, drag, scroll)
  in one call, each through the same checks and recording as a single tool. It
  stops at the first that fails, and answers with one line per step plus what
  changed. It saves a model turn per step when the agent already has the refs
  (filling a form, then pressing its button).
- `drag` presses the mouse on the item and moves in small steps onto a ref or
  onto visible text (`to_text`). That works for pointer-driven drags (CDK) and
  for HTML5 drag and drop, and the recorder records both.
- `screenshot` (of the viewport or around one ref) only looks: it needs no
  section, takes no snapshot afterwards, so the refs stay valid, and returns an
  MCP image of at most 1024 px wide.
  - Chrome is asked only for a plain PNG copy of the screen
    (`Page.captureScreenshot` with no clip and no scale, on a short-lived CDP
    session).
  - The crop and the shrinking happen in the driver process, with the PNG and
    JPEG codecs Playwright ships (`playwright-core/lib/utilsBundle`), averaging
    pixel blocks.
  - Given a clip or a scale, Chrome re-renders the page under an emulated
    viewport for a moment, and the user saw the whole page shrink. The page's
    own scripts can't detect this.
  - Playwright's screenshot is not used either: it may inject a caret-hiding
    style that the recorder would see.
  - If the codecs cannot be loaded, only whole-screen shots work.
- `DriverSafety` checks each action. The only real rule is origins: `navigate`
  outside the app is refused, and so is acting while the tab is somewhere else.
  The rest catches mistakes: refs must be in the last snapshot, disabled
  controls cannot be used, arguments must be present.

**Functions Mazda already has** (`use_function`). When the signature sits in a
workspace, the run reads its usable functions once at the start
(`WorkspaceNeighbours`, see [Learning reuses what the app already
has](#learning-reuses-what-the-app-already-has)) and the feed says
`functions-available`.
- Each turn's prompt lists them under "Mazda functions you can use": one line
  per function (qualified name, parameters from its schema, reads/acts, the
  first sentence of its description), nearest signature first, about 6k
  characters. Past that the farther signatures keep only their function names,
  then only a count (`UsableCatalogue.Describe`). The system prompt says never
  to learn them again and to use them to get the page ready: create the chart,
  then `begin_section` and configure it.
- Setting up is not exploring, so it is allowed outside the author's focus, and
  the focus block says so when there are functions. Without that, an agent on
  an empty page ("No orders yet") read "make an order" as outside its focus,
  closed its only section with no action and called the scope covered.
- `use_function {name, args}` accepts the qualified name, or a bare name only
  one signature has; an unknown name is answered with that signature's
  functions. Arguments are checked against the schema (`FunctionArgs`). It
  brings the tab to the front and runs the function through
  `IFunctionTester`, the same harness as runtime and Validate's
  `run_function`, then reads the page with `observe` so refs stay stable. The
  answer is Validate's (`RunText`): threw or not, what it returned, what
  changed. It is no section action, needs no section and works until the
  deadline.
- **Never recorded.** Between sections no recorder runs. With a section open,
  `ISectionControl.OutsideRecordingAsync` closes the open part as a split
  (still analyzed if it has actions), runs the function and opens the next
  part, so the harness's input never reaches a recording.
- **Where a recording started.** An action function that ran is noted
  (`NoteSetup`; a function that only reads sets nothing up), and the next
  recording opened gets it in its intent:
  `Order page: Change status Started from what Mazda's existing functions did
  (not recorded): Orders.AddOrder({…}).` The recording analyzer and the
  function generator both read the intent and are told not to look for those
  steps.
- The ledger adds "Existing functions used so far (not recorded): …", and the
  feed has a `function-run` event (function, args, ok, ms, error, returned).
  Validate copies auto-learn's tools by name, so it does not get this one.

**The agent** (`CliBridgeAgent` → bridge `POST /v1/agent` for Claude Code, `POST /v1/codex/agent`
for Codex; the provider in Settings decides). Both routes stream the same NDJSON. For Codex the
bridge runs `codex exec` as for completions, plus `mcp_servers.mazda` (url, `bearer_token_env_var`,
`default_tools_approval_mode="approve"`). It has no turn limit, so the timeout bounds it. The
model, effort and stop percentage come from `CodexAgentModel`, `CodexAgentEffort` and
`CodexAgentStopAtFiveHourPercent`; `ResolvedLlmSettings.Agent*` picks the provider's set. For
Claude Code:
- The bridge runs `claude -p --output-format stream-json --mcp-config
  <temp> --strict-mcp-config --tools "" --allowedTools "mcp__mazda__*"
  --setting-sources "" --no-session-persistence --max-turns N
  [--model M] [--effort E]`. The model and effort come from Settings
  (`ClaudeAgentModel`, which falls back to the Claude generator model, and
  `ClaudeAgentEffort`).
- Claude Code's `rate_limit_event` is forwarded as
  `{type:"rate_limit",fiveHour:{utilization,resetsAt}}`, and `/v1/complete`
  answers carry it as `rateLimit`. Every reading goes into the
  `SubscriptionUsageMonitor` singleton, one reading per provider (the latest reading wins, and it is dropped
  once its window resets). The engine checks it before each turn and on each
  reading during a turn. At `ClaudeAgentStopAtFiveHourPercent` or above, it
  cancels the turn, closes the open section as CutShort and ends exploring
  with stop reason `UsageLimit`. `UnavailableReasonAsync` refuses to start a
  run while the last reading is still over the limit. The bridge advertises
  this as the `agent-usage` capability. Codex's readings come from the app server and use the
  same line; `/health` lists `clis` and adds the `codex` capability when Codex is installed.
- It builds the MCP URL itself, `MAZDA_API_URL` + `/api/autolearn/<GUID>/mcp`,
  so a caller cannot point Claude elsewhere.
- It streams simplified NDJSON (`text`, `tool_use`, `tool_result`, `error`,
  `result` with usage) and kills the process when the request closes.
- Each call is one ledger row of kind `autolearn`, purpose "drive the browser";
  the run sums them in `cost_usd`. The section analyses keep kind
  `recording-analysis` (the queue has its own usage scope, so they never rename
  the agent's).

**Live feed.** `GET /api/autolearn/{id}/stream` (SSE, `requireKnown`) carries
`__MZ_AL__ {type, …}` lines: `run-started`, `call-started`, `section-started`
(with the recording id, so the UI also opens that recording's own feed),
`agent`, `tool`, `rollover`, `limit`, `section-finished`, `covered`,
`call-finished`, `analysis`, `exploring-finished` and `run-finished`.

**Schema.**
- `autolearn_runs` (budget, focus, risk acceptance, stop reason, cost) and
  `autolearn_sections` (no EF navigation from their run).
- `recording_sessions.autolearn_section_id`.
- On boot, sections still open become `CutShort`, queued or running analyses
  `Failed`, and runs still `Running`/`Analyzing` `Failed`.

**Lifecycle.**
- One live run per user. Manual recordings are refused while it explores (not
  while it only analyzes).
- `Stop` cancels the run: the agent, the open section's recording and the
  driver stop, queued analyses are marked not done, and the run ends
  `Stopped`. An API shutdown stops every run.
- A failed run (browser gone, agent never starting) still analyzes what it
  recorded. If the agent fails before any tool call (bridge down, wrong token)
  or opens no section three turns in a row, the run fails instead of retrying.

---

## Validate: test and fix each function on the page

Generated functions can throw while the page is fine, or report ok while
doing something else. **Validate** (wizard step 7, `/signatures/:id/validate`)
checks each function, state and action, on its own: an agent gets the page
ready for it, runs it, looks at what it did, and fixes the body
when it did not do its job. Authoring time only; the runtime path is unchanged.

**Flow** (`Mazda.Application/Modules/Validation`).
1. *Start* (`POST /api/signatures/{id}/validations {functionIds?, hint?,
   acceptRisk, allowedOrigins?}`). It needs what auto-learn needs: a CLI provider
   with the bridge up (`IBrowserAgent.UnavailableReasonAsync`), an attached tab,
   and `acceptRisk: true`, because the functions really run. It is refused while
   a recording, an auto-learn run or another validation is live, and auto-learn
   and manual recordings are refused while it runs. The allowed origins default
   to the tab's origin. One `validation_functions` row per chosen function (all by
   default): state functions first, then actions, in catalogue order.
2. *One agent call per function* (`ValidationEngine`). One driver process serves
   the whole run, as in auto-learn. Each call is a fresh agent with at most 40
   turns and 8 minutes (`PerFunction`). Its prompt carries the function (name,
   kind, description, schemas, preconditions, body), the signature's elements,
   the other functions (names, kinds, schemas, descriptions; no bodies), the
   author's note, a line per function validated earlier in the run, and the page
   as the last call left it. The system prompt includes `FunctionBodyRules.Text`,
   the same body rules the Fix-with-AI repair model gets. The 5-hour usage stop
   works as in auto-learn.
3. *Verdict.* The call ends at `report`, or at its time or turn limit
   (`NotReached`). Then the safety net: a body the agent changed stays only when
   the verdict is `Fixed`; anything else puts the body from before the call back
   and drops its history row (`ValidationEngine.Outcome`, `RevertAsync`).
4. *Done.* `Completed`, `Failed` or `Stopped`. Functions left without a verdict
   become `NotReached`.

**The tab stays in front.** Chrome draws nothing for a tab behind another tab
in its window: `Page.captureScreenshot` on it never answers, and Playwright's
waits for animation frames crawl. So the driver brings the tab to the front when
it starts, before every command, and before each `run_function` (a `front`
command), whenever the tab is hidden; the author watches the Validate page from
another window. A capture waits at most 8 s; a window covered by other windows
may not be drawn though its tab reads `visible`, so the second try brings it
forward anyway. After that (a minimized window is never drawn) the agent is told
to use `snapshot`.

**A lost connection is not the end.** A driver command with no answer in 60 s
stops that driver (`BrowserDriver.SendAsync`). `LiveValidation.EnsureDriverAsync`
then starts a new one on the same tab, at most `MaxDriverRestarts` (5) times per
run: before the next function, or at the agent's next tool call, which is not
run; the agent gets the page as it is now, because its refs belonged to the dead
driver. The feed shows a `reconnected` line.

**A frozen page ends the run, and blames no function.** A page whose main thread
never ends (a script or a layout loop: Chrome shows "Page unresponsive") answers
nothing, so the driver's visibility check gives up after 5 s and says so. A
busy moment is not frozen: `LiveValidation.FrontAsync` asks three times, 2 s
apart, before it counts, and `navigate` still goes through (a new document is
how a stuck page recovers). Then `run_function` does not run the harness, the
engine aborts before the next function, and a failed reconnect (Playwright's `connectOverCDP` times out on such
a tab) is reported as "the app's tab stopped responding: reload it". A call whose
tab failed (`LiveValidationCall.TabProblem`) records a `broken` or `skipped`
report as `NotReached`; a fix that already passed twice stays. The feed shows a
`connection-lost` line.

**The tools** (`ValidationToolbox`). The bridge knows only
`/api/autolearn/{runId}/mcp`, so validation runs are served there too:
`AutoLearnMcp` gives the request to the run whose live call the bearer token
belongs to (`ValidationLive.Authorize` first, then `AutoLearnLive`). Tokens are
`AgentCallToken`s, the same for both: 32 random bytes, kept as a SHA-256 hash,
compared in fixed time, valid only while that call runs.
- The browser tools are auto-learn's (`snapshot click hover type press select
  drag act screenshot scroll navigate back wait`), with the same origin and ref
  checks (`DriverSafety`) and diffs (`SnapshotText`), but no sections and no
  recording. They set up a function's precondition and look at its result.
- `run_function{name, args}` runs any catalogue function through the test
  harness (`IFunctionTester`), after checking the args against its schema
  (`FunctionArgs.Validate`). The driver then reads the page, and the reply says
  whether it threw (with the failure snapshot digest from `ForensicsFormatter`
  and the runner log's end), what a state function returned, and what changed
  on the page. Each run is a span in the run's trace. Runs of other functions
  (for setup) do not count toward the function under test.
- `update_body{body, explanation}` replaces the body of the function under test
  only. It is refused when unchanged or when it breaks `ICatalogueLint`; a
  re-emitted `async (page, args) => {…}` wrapper is taken off. The first change
  stores the old body in `function_body_history` with the run's id as
  `session_id`; later changes keep that row, and going back to the old body
  drops it. A new body starts its passing runs from zero.
- `report{verdict: works|fixed|broken|skipped, summary, problem?}`. **works** and
  **fixed** are accepted only after `RequiredPasses` (2) passing runs in a row of
  the current body: a run that throws starts the count from zero; when the function takes arguments, two
  of them must have different arguments (compared with object keys sorted), so
  a function that ignores its argument or works only once does not pass.
  "works" after a change is recorded as `Fixed`. `skipped` needs the problem.
  After the report no tool answers.
- One tool at a time per turn (`LiveValidationCall.Gate`): `run_function` reads
  the body only once it holds the gate, and `report` waits for a run still
  going, so a pass always belongs to the body that is saved. When the turn ends
  (report, time, stop), `EndTurn` cancels a tool still running and the engine
  waits for the gate before the safety net, which compares the saved body with
  the original rather than trusting the call's state; if the gate never comes
  free, it says it could not put the body back instead of claiming it did.

**Undo.** `POST /api/validations/{id}/revert {resultId}` puts a fixed function's
old body back (from its history row, else `body_before`) and marks the result
`undone`. Not while the run is live, and not when the function has changed
since the fix (edited by hand, or fixed by a later run): that change would be
lost. A start reserves the owner's slot before its checks
(`ValidationLive.TryReserve`), so two starts at once cannot both run on the tab. `POST /api/validations/{id}/stop` ends the
run: an unconfirmed change is undone; a fix already reported stays.

**Live feed.** `GET /api/validations/{id}/stream` (SSE) carries
`__MZ_VAL__ {type, …}` lines: `run-started`, `function-started`, `agent`,
`tool`, `function-run`, `body-updated`, `report`, `body-reverted`,
`function-finished`, `limit`, `reconnected`, `connection-lost`, `run-finished`.

**Usage and trace.** The agent's calls are ledger rows of kind `validation`
("validating functions" on the Usage page); the run's cost is their sum. One
trace per run (kind `validation`), with each function run and its script.

**Schema.** `validation_runs` (status, start url, origins, note, risk
acceptance, cost) and `validation_functions` (verdict, summary, problem, runs,
passing runs, the bodies before and after a fix, undone). On boot, a function
still `Running` gets its old body back from `function_body_history`, open
results become `NotReached`, and runs still `Running` become `Failed`.

**Limits.** The agent judges whether the effect is right from the page (and
pictures); there is no recorded demonstration to compare with. Functions whose
precondition cannot be reached from the app's pages are `skipped`. Bodies only:
names, parameters and schemas never change.

---

## Trace: where the time goes

Every function check, gather + plan, run and validation run records a trace
(`run_traces`, latest 30 per subject). Always on; viewed at `/traces/{id}`,
linked from the check result and the run page.
API: `GET /api/traces/{id}` (trace + summary), `GET /api/traces?subject={id}`.

**Three layers, one tree.**
- *Backend spans* (`Application/Common/Tracing/TraceRecorder`): use cases open
  spans (`trace.Span("plan (LLM)")`, `trace.Span("save", TraceCategory.Db)`); the
  trace of the current async flow is `TraceContext.Current`. Each model call
  inside a span is an `llm` node added by the gateway (`AddLlmCall`) with its
  tokens and cost, so the spans around it are plain operations and nothing is
  counted twice.
- *The runner* (`LocalProcessScriptRunner`): times preparing the run dir,
  spawn → test start (TypeScript + worker) and shut-down, reads the reporter's
  `trace/steps.json` and attaches the script under the open span
  (`ScriptTrace.Build`). The runner is a singleton, so nothing in its result
  types carries the trace, and a run that throws still leaves it behind.
- *Inside the script*: a Playwright reporter (`mz-trace-reporter.mjs`, written
  into every run dir and listed in the config) records every API call and
  `test.step` with start, duration, error and source line. The harness wraps
  each function call in `test.step('fn <name>')`, puts every body between
  `// __MZ_BODY__ <name>` … `// __MZ_BODY_END__` (line mapping survives
  whatever the runner injects above), wraps harness phases in `mz: …` steps
  (connect, settle, screenshot, aria snapshot, pause, forensics, start page),
  and boxes the injected helpers (`__mzClick`…) so their calls count at the
  body line that called them.

**Categories.** network (expected) · page actions (incl. Playwright's wait for
the element) · element waits · page reads · fixed pauses · screenshots ·
harness · start-up · LLM · database · function code (a body's own JS between
calls) · **timed out** (any call that hit its timeout, also when the body
swallowed it with `.catch`). `TraceAnalyzer` counts each node's own time
once, so the buckets add up to the total, and lists the slowest body lines.
A `waitForResponse` is charged to the line that starts the wait, not the
`await`. The summary also totals the trace's model calls (calls, input, cached,
output, cost), shown as one "LLM: …" line on the trace page.

---

## MCP server

A first-class Streamable-HTTP MCP endpoint at `/api/mcp`, authenticated with the
user's MAZDA JWT. Each `McpTool` row targets a specific Signature, or a whole
[workspace](#mcp-tools-on-a-workspace), and carries default prompts.

The tool's input schema is a single `prompt` string. Its description carries
the backing signature's **action catalogue** — function names, descriptions and
parameter schemas — because that is the vocabulary the planner understands. It
deliberately does *not* ship selectors: `IPlanGenerator` never sees one, so an
agent told to think in selectors writes prompts the planner cannot map onto.
State functions are excluded for the same reason they are hidden from the
planner. A tool whose signature has no catalogue yet says so in its description
rather than letting an agent spend a call discovering it.

> The schema was once a `setup_prompt` / `test_prompt` pair, from when a run was
> two LLM calls. The invoke handler had been concatenating them with a blank
> line for some time; the pair is gone from the domain, and the transport
> accepts the old arguments and joins them so existing clients keep working.

When an external agent invokes a tool, the handler runs the same
gather → plan → execute pipeline the wizard uses, **synchronously** (MCP is
request/response, so the caller blocks until the plan finishes). The result
carries the execution envelope so the agent gets structured per-step data, and
the run appears on the Runs page attributed to the tool.

So an external LLM can use MAZDA as a tool: *"drive this UI to accomplish X."*

**When a run fails, the agent can look.** A failed invocation's result carries
its `generation_id` and a failure report: the page state at the failing step,
from the [failure snapshot](#3-execute-deterministic). Three fixed, read-only
debug tools are listed next to the user's tools (`McpDebugUseCases`), all keyed
by that `generation_id` and scoped to the caller's own runs:
- `get_run_failure`: the full report. A run that passed, or is still running,
  says so instead of describing an old failure.
- `get_step_artifact`: one part of the bundle, paged with `offset` / `limit`:
  `meta`, `aria`, `dom`, `network`, `console`, `fields`, `log` (the runner log)
  or `screenshot` (returned as an image).
- `search_run_network`: the network log filtered by `url_contains`, `step_id` and
  `failed_only`.

---

## Frontend

React + TypeScript + Vite, served by nginx in production.

Stack:

- React Router, Zustand for auth state, React Query for fetching.
- `@monaco-editor/react` for JSON / TypeScript editing.
- `@xyflow/react` + `@dagrejs/dagre` for the User-flow and Relationships pages.

Pages:

- **Signature-scoped:** `LibraryPage`, `UploadPage`, `EditorPage` (step 2),
  `InformationalReviewPage` (step 3), `RelationshipsPage` (step 4),
  `UserFlowsPage` (step 5), `FunctionsPage` (step 6), `ValidationPage`
  (step 7), `LearnPage` (`/signatures/:id/learn`, recordings).
- **Run-scoped:** `RunPage` (step 8, with the failure snapshot and the LLM
  usage panel), `RunsPage` (history, with tokens and cost per run).
- `TracePage` (`/traces/:id`), `UsagePage` (`/usage`), `SettingsPage`
  (`/settings`: language model, prices), `McpServerPage`, `StudioPage`,
  `AuthPage`.

Shared pieces worth knowing: `<Select>` (below), `ImageViewer` (click a
picture to open it fitted, click again for real size, ← / → through a gallery,
Esc to close; used for the failure snapshot),
`FailureSnapshot`, and `UsagePanel` (`features/usage`).

`FunctionsPage` shows two panes — state functions above, action functions
below — with a per-row parameter preview parsed from the schema, a
regenerate-all action, and an editor modal carrying Monaco for both JSON
schemas and the body.

`RunPage` walks the whole runtime in one screen: prompt → Plan → review the
state snapshot and the plan → Execute → live step cards driven by the SSE
`__MZ_EVENT__` stream → terminal envelope. It handles both the fresh-run
(`/signatures/:id/run`) and resume (`/runs/:id`) URL shapes.

### Notable design choices

- **Dropdowns use `<Select>` (`shared/components/Select.tsx`), never a native
  `<select>`.**
  - **Why:** a native select's option list is drawn by the OS and ignores CSS,
    so on the dark theme it pops up white.
  - **What `<Select>` does:** it draws its own list in a portal on `<body>`,
    which is never clipped by modals, and flips upward near the viewport
    bottom. Keyboard behaviour and ARIA roles match a native select.
  - **Enforcement:** `scripts/check-ui.mjs` runs first in `npm run build`, and
    so in the web image, and fails on any `<select>`/`<option>` outside that
    file. Run it alone with `npm run check:ui`.
  - **Fallback:** `:root { color-scheme: dark }` keeps any other native
    control dark.
- **Monaco is bundled locally**, not loaded from the CDN — `monaco-editor` is an
  explicit npm dependency and Vite's `?worker` imports wire the workers. Google
  Fonts were likewise dropped from `index.html`; typography falls back through
  the CSS variable chain in `tokens.css`. Both because the network was slow.
- **Zustand v5 needs `useShallow`.** The naive selector pattern (returning a
  fresh object every render) causes an infinite re-render loop → React error
  \#185. `useShallow` from `zustand/react/shallow` is the fix, and the auth
  store uses it.
- **TanStack Query owns all server state.** Mutations call
  `qc.setQueryData(["signature"|"generation", id], data)` on success so the UI
  updates without a refetch round-trip.
- **`.mz-stage` is a flex column.** Any page whose content can grow must claim
  `flex: 1; overflow: auto` on its scroll wrapper, or it silently clips at the
  viewport bottom with no scrollbar. Same reason `.mz-hero` needs
  `flex-shrink: 0` — default shrinking squashes it and clips its own content
  under `overflow: hidden`.
- **The SSE consumer lives in `RunPage`.** It opens an `EventSource` only while
  `executionStatus === "Running"`, parses `__MZ_EVENT__` lines into step cards,
  closes on the `end` event, and refetches the generation to pull the terminal
  envelope.

---

## Persistence

PostgreSQL via Npgsql. Tables:

| Table | Purpose |
|---|---|
| `users` | accounts |
| `signatures` | one row per component analysis |
| `signature_elements` | child rows (interactive + informational) |
| `signature_dependencies` | composite PK `(signature_id, depends_on_signature_id)` |
| `signature_functions` | the catalogue — unique on `(signature_id, name)` |
| `user_settings` | per-user CDP attachment (port + tab `targetId`) |
| `generations` | one row per run (incl. `forensics_json`, the failure snapshot) |
| `mcp_tools` | external-agent tool exposures (one `default_prompt`) |
| `recording_sessions`, `recording_events` | [Learn by watching](#learn-by-watching-recordings) |
| `validation_runs`, `validation_functions`, `function_body_history` | [Validate](#validate-test-and-fix-each-function-on-the-page) (`function_body_history`: bodies replaced by a fix, for undo) |
| `run_traces` | [Traces](#trace-where-the-time-goes), latest 30 per subject |
| `llm_settings` | one installation-wide row: provider, models, keys, prices |
| `llm_calls` | the [LLM usage](#llm-usage) ledger, one row per model call, never pruned |

A `generations` row is a single-shot record of one request, filled in order:
`prompt` → `gathered_state_json` → `plan_json` → `execution_envelope_json`.
Nothing re-executes an old generation, so historical rows stay accurate to what
happened at the time.

### Schema evolution rule

No EF migrations folder; schema is created by `EnsureCreated` and incrementally
patched by idempotent blocks in `Program.cs`. The rule that keeps this working:

> **Never change the EF model and expect a volume drop to fix it.** Always add a
> matching `ADD COLUMN IF NOT EXISTS` (or guarded `ALTER`) so existing databases
> upgrade cleanly *and* fresh ones land in the same shape.

Several `generations` columns from earlier architectures (`setup_prompt`,
`test_prompt`, `setup_script`, `analyze_state_*`, `test_script`, `final_script`)
still exist in the database but are no longer mapped by EF; a follow-up
migration can drop them.

### Replacing a child collection — the only approach that works

`Elements` and `Functions` are field-backed collections mapped with
`HasMany().WithOne()` + `PropertyAccessMode.Field`. With that combination, the
naive `sig.ReplaceElements(newList)` (Clear + AddRange on the backing field)
does **not** reliably trigger EF Core's orphan-cascade DELETEs. It produces
`DbUpdateConcurrencyException` — *"expected 1 row, affected 0"* — because the
parent's navigation snapshot still points at rows that were deleted or are
about to be.

`SignatureRepository.ReplaceElementsAsync` / `ReplaceFunctionsAsync` do this
instead, and any future child collection must follow the same five steps:

1. `db.ChangeTracker.Clear()` — wipe every snapshot so `SaveChanges` can't diff
   against phantom rows.
2. `db.Set<TChild>().Where(x => x.SignatureId == sigId).ExecuteDeleteAsync()` —
   bulk-delete in one SQL statement, bypassing the tracker entirely.
3. `signature.ReplaceX(newChildren)` — rebuild the in-memory navigation.
4. `db.Signatures.Attach(signature)` and set `State = Modified`.
5. `foreach (var child in signature.X) db.Entry(child).State = Added` — force
   `Added`; `Attach` alone would mark them `Unchanged` because their Guid PKs
   are already non-default, and EF would silently skip the inserts.

Anything else is a known dead end.

`ReplaceElementsAsync` additionally content-hashes the collection before and
after, and only calls `InvalidateDerivedCaches()` when something actually
changed — so a rename-and-resave doesn't wipe the relationship graph, flows and
function catalogue for no reason.

---

## Deployment

Docker Compose with three services:

- `api` (.NET 8 SDK build → ASP.NET runtime, with Node + Playwright installed
  for the runner).
- `web` (Node 20 build → nginx serving the SPA bundle).
- `db` (PostgreSQL).

Build notes:

- BuildKit `--mount=type=cache,id=mazda-nuget,target=/root/.nuget/packages` so
  package downloads survive across builds.
- `.dockerignore` excludes host-side `bin/` / `obj/` to avoid `NETSDK1064`.
- `PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD=1`: the API doesn't bundle Chromium; it
  connects to the user's existing browser over CDP via `__mzConnectViaHost`.
- `docker compose down -v` removes the `mazda-pgdata` volume for a clean
  schema rebuild.

---

## Running and operating the stack

```bash
docker compose up -d --build
```

Frontend at <http://localhost:5173>, API at <http://localhost:5080/swagger>,
Postgres on host port **5434** (not 5432 — external tools like pgAdmin must use
the exposed port).

Rebuild only what changed — the two images are independent:

```bash
docker compose up -d --build web    # frontend changes
docker compose up -d --build api    # backend changes
```

Rotating a value in `.env` (an LLM key, the JWT secret) needs the api container
recreated, not just restarted:

```bash
docker compose up -d --build --force-recreate api
```

For fast frontend iteration, skip the container entirely — Vite watches the
filesystem and hot-reloads, while the backend keeps running in Docker:

```bash
cd frontend && npm install && npm run dev     # http://localhost:5173
```

**Unit tests** live in `backend/tests/Mazda.Tests` (standalone, not in
`Mazda.sln`): validation, auto-learn, traces, the body lint, the execute
harness, LLM providers and LLM usage. Without a local .NET SDK:

```bash
docker run --rm -v "$PWD/backend:/src" -w /src/tests/Mazda.Tests \
  mcr.microsoft.com/dotnet/sdk:8.0 dotnet test
```

**The Claude Code bridge** runs on the host, not in Docker
(`node tools/claude-bridge/bridge.mjs`). Restart it after pulling changes to
`tools/claude-bridge/`; each call is logged as one line with its tokens and
cost.

**Introspection recipes**

```bash
docker compose logs api --tail 80
```

```sql
-- What a run captured, planned, and did
SELECT prompt, gathered_state_json, plan_json, execution_envelope_json
FROM generations WHERE "Id" = '<uuid>';

-- A signature's element inventory
SELECT element_selector, category, "ElementType", "ElementDescription",
       element_logic
FROM signature_elements
WHERE "SignatureId" = '<uuid>'
ORDER BY "Order";

-- LLM usage of one run or validation run
SELECT purpose, resolved_model, input_tokens, cache_read_tokens,
       cache_write_tokens, output_tokens, cost_usd, cost_source
FROM llm_calls WHERE subject_id = '<uuid>' ORDER BY "CreatedAt";

-- A signature's function catalogue
SELECT name, kind, description, "order"
FROM signature_functions
WHERE signature_id = '<uuid>'
ORDER BY "order";
```

> Column casing is mixed by design: properties inherited from `Entity`
> (`Id`, `CreatedAt`, `UpdatedAt`) are never explicitly mapped, so EF emits them
> quoted in PascalCase, while everything mapped via `HasColumnName` is
> snake_case. Hand-written SQL must match — and `"order"` needs quoting anyway,
> being a reserved word.

---

## Quirks and gotchas

- **`ExecuteSqlRaw` runs SQL through `string.Format`.** Every literal `{` or `}`
  must be doubled. This bit the JSON `DEFAULT` values on `signature_functions`
  and surfaces as `FormatException: Expected an ASCII digit`.
- **`EnsureCreated` + removed columns.** Dropping a column from an EF mapping
  means fresh databases never create it, so any unrelated `ALTER` still touching
  it fails with `42703`. Guard on `information_schema` — or move to real EF
  migrations, which retires this whole class of bug.
- **The runner's `node_modules` is a symlink** to `/usr/lib/node_modules` (the
  global Playwright install), created on first run in each temp run dir.
  Required because Node's ESM resolution doesn't consult the global store.
- **The frontend bundle is large** — roughly 3.8 MB unminified, ~1 MB gzipped.
  Monaco, ReactFlow and xyflow are the heavy hitters. Vite warns on every build;
  it is functional and the bundle has not been split.
- **Playwright's `selectOption` dispatches an untrusted `change`.** The
  recorder only accepts trusted events, so an auto-learn recording sets
  `RecordingStartSpec.TrustSyntheticSelect`. The page script then accepts an
  untrusted `change` on a native `<select>`, and nothing else.
- **Don't name a `CancellationToken` parameter `_`** in a handler that also does
  `_ = Task.Run(...)` — the parameter shadows the discard and the compiler tries
  to assign a `Task` to a `CancellationToken`.
- Most rules in [Playwright authoring rules](#playwright-authoring-rules) exist
  because a single observed failure got escalated to a hard rule. When a
  generated body fails in a new way, the fix is usually a new rule there rather
  than a patch to one function.

---

## Glossary

| Term | Meaning |
|---|---|
| **Signature** | MAZDA's structured description of one component — elements, relationships, flows, and a function catalogue. |
| **AutoPilot / Manual** | A signature's mode. AutoPilot shows only Learn, Functions, Validate and Run in plain words and learns from each recording by itself; Manual shows every page. See [AutoPilot and Manual](#autopilot-and-manual). |
| **Element** | One selector in a signature, classified Interactive or Informational, with a description and optional structural logic. |
| **Selector** | A Playwright-ready CSS selector. Templated with `{i}` for repeated rows. |
| **Dependency** | When signature A embeds signature B's component; every step unions B's elements, relationships and functions into A's context. |
| **Workspace** | A folder of signatures and other workspaces, usually one part of an app. A workspace run uses every signature beneath it; see [Workspaces](#workspaces-runs-over-many-signatures). |
| **Namespace** | The prefix of a qualified call (`Orders.SetStatus`): a dependency's, or in a workspace run every signature's. |
| **Section picker** | The small LLM call at the start of a workspace run that picks the signatures a request needs. |
| **Usable functions** | The functions of the other signatures under a signature's top-level workspace. Learn automatically sets the page up with them (`use_function`, never recorded), and building functions does not write them again. |
| **User flow** | DFA-shaped graph of UI states + element-anchored transitions. |
| **Relationship graph** | Semantic edges between selectors (labels, grouped-under, controls, refers-to, …) that the DOM tree doesn't reveal. |
| **Function catalogue** | The set of high-level operations on a signature — what the planner composes at runtime. |
| **State function** | A no-argument reader returning structured JSON. Runs during gather; never called by the planner directly. |
| **Action function** | A parameterised, side-effect-producing operation. The planner's building block. |
| **Gather** | The deterministic phase that runs every state function and merges their returns into a state snapshot. |
| **Plan** | A flat, ordered list of `(function, literal args)` steps produced by the runtime LLM. |
| **Interpreter** | The deterministic phase that executes a plan step by step, fail-fast, streaming events. |
| **Execution envelope** | The terminal record of a run: outcome, per-step results, plus the state and plan that produced it. |
| **Harness** | The ephemeral `.spec.ts` that `FunctionHarnessBuilder` stitches from function bodies for one gather or execute pass. |
| **CDP** | Chrome DevTools Protocol. MAZDA connects to an externally-running browser instead of bundling Chromium. |
| **MCP** | Model Context Protocol. The server-side tool exposure that lets external agents call MAZDA. |
| **Failure snapshot** | The forensics bundle captured when a step fails: page, DOM, console, network, screenshot. |
| **Recording** | A session of the user operating the attached tab, captured for learn by watching. |
| **Episode** | One action and its effects (DOM, network, URL), condensed from a recording's events. |
| **Validate** | Wizard step 7: an agent runs each function on its own on the live page, checks what it did, and fixes the body; "works" needs two passing runs in a row. |
| **Trace** | Where the time of a function check, run or validation run went, down to each body line. |
| **LLM call ledger** | `llm_calls`: every model call with its tokens, cost and what it was for. |

---

*This document describes the implemented system and is the single source of
truth for how MAZDA works — architecture, accumulated lessons, and operational
recipes. `FUNCTION_CATALOGUE.md` is its companion: the design reasoning behind
the catalogue architecture and the record of how it was built.*
