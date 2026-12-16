<p align="center">
  <img src="docs/mazda-banner.png" alt="Mazda — UI-driven browser automation" width="100%" />
</p>

# Mazda

**Mazda** is an AI browser-automation studio for **UI-driven agents**. Instead of calling backend APIs, an LLM agent drives a real frontend in a real browser — the way a human would.

Hand Mazda your **UI source** — HTML, JavaScript, React, Vue, or any frontend framework — analyze it once, and it produces a structured **Signature** with a **function catalogue** of Playwright operations. At runtime, a plain-English prompt triggers **gather → plan → execute** against your attached Chrome tab via CDP.

---

## Why we built Mazda

Mazda started inside our company. We wanted to bring **AI agents to legacy web applications** — the kind of internal tools that power day-to-day work but were never designed for programmatic access.

The obvious path was **API-driven**: point an agent at the backend and let it call endpoints. That broke down quickly:

- **APIs were poorly documented.** Finding valid request shapes, edge cases, and the right call sequence meant days of archaeology per service.
- **Critical logic lived in the frontend.** Validation rules, multi-step workflows, and state transitions were implemented client-side — not reflected in any API contract.
- **Every agent had to reimplement that logic.** To drive the app correctly via API, we were effectively rewriting the frontend's behavior inside the agent — duplicated effort, fragile, and impossible to keep in sync as the UI changed.

We shifted to a **front-driven approach**: let the agent use the application the way a user does, through the UI. Mazda is the tooling that makes that tractable — heavy LLM work **once at design time** to produce a structured Signature and function catalogue, then cheap, reliable execution at runtime.

**The result:** building an agent for a simple component went from **~50 hours to ~1 hour**.

| Approach | How it works | Where it hurts |
|----------|--------------|----------------|
| **API-driven** | Agent calls backend APIs directly | Undocumented endpoints, client-side logic you must reimplement, poor composability across legacy services |
| **UI-driven (Mazda)** | Agent drives the frontend like a user | Unstable selectors and complex widgets — *unless* you invest in design-time analysis once |

> **Thesis:** A stable, semantic description of the UI — plus pre-built operations over it — is a far better contract for an LLM than the raw DOM *or* an undocumented API surface.

---

## How it works

```
DESIGN-TIME (per component)
    UI source          ─┐
    Manual hints       ─┼─►  LLM analysis  ─►  Signature  ─►  PostgreSQL
                        ┘                      + function catalogue

RUNTIME (per agent request)
    state functions  ─►  gather()  ─►  state snapshot ─┐
                                                       ├─►  LLM  ─►  Plan  ─►  execute
    user prompt  ──────────────────────────────────────┘              (action functions
                                                                       in real browser)
```

**AutoPilot or Manual.** A new signature first asks how you want to build it. **AutoPilot** (recommended) is for people who do not read code: give the app a name, show Mazda how you use it (or let it try the app by itself), press **Build functions**, validate them, and say what you want done. Mazda learns from each recording as soon as it ends, and the pages show only Learn, Functions, Validate and Run, in plain words. **Manual** is every page described below, with elements, flows, code, JSON, logs and traces. You can switch either way at any time without losing anything.

**Browser attachment:** Mazda executes against **your** Chrome via [Chrome DevTools Protocol (CDP)](https://chromedevtools.github.io/devtools-protocol/). Start Chrome with remote debugging, attach a tab in the TopBar CDP panel, and runs execute locally.

**External agents:** An [MCP (Model Context Protocol)](https://modelcontextprotocol.io/) server at `/api/mcp` lets external LLM agents invoke Mazda tools.

**No source? Learn by watching.** For components without usable source (third-party libraries, closed bundles), you operate the component in the attached tab while Mazda records it, and it learns elements and flows from what the page did.

**Or let Mazda learn automatically.** You accept responsibility, since Mazda will really use the app (create, edit, delete, submit, accept confirmations), and pick how many minutes it may explore. Claude Code then explores the attached tab on its own, one section at a time: an area of the app and one thing to try there. Each section is its own small recording, split into parts when it grows, and analyzed on its own while exploring goes on. The results come grouped by area; you apply them one by one, per area, or all at once. The agent only gets Mazda's own browser tools, and the only thing Mazda blocks is leaving the app's sites. Use a test account.

**Validate each function on the page.** Wizard step 7 hands the functions to an agent one at a time. It gets the page ready, runs the function in the attached tab, checks that it really did its job (an action's effect, a state function's value), and fixes the body when it did not. A function counts as working only after two passing runs of its final body, with different arguments when it takes any. Fixes are saved right away and can be undone one by one.

**Workspaces: one narrow signature per section.** Mazda learns best on a narrow scope, so an app is better taught as several small signatures, one per section (navigation, customers, orders, settings…), than as one big one. A **workspace** is a folder for them: it holds signatures and other workspaces, and each signature sits in at most one workspace. You can run a whole workspace with one request. Mazda first makes one small LLM call that reads only the names and descriptions of the workspaces, signatures and functions beneath it, and picks the sections the request needs (all of them when there are 3 or fewer). It then gathers state and plans over those sections only, and the planner sees the workspace tree: each workspace's name and description, and each signature's functions with their descriptions. Calls in a workspace plan are qualified by section, as in `Orders.SetStatus`. Write a description for each workspace: Mazda reads it when it picks sections. An MCP tool can run a workspace as well as a signature. A signature learned inside a workspace reuses what the rest of the app already has: **Learn automatically** sets the page up with those functions (for example, creates the chart it then learns to configure) without recording them, and **Build functions** does not write them again.

**See what happened.** A failed run keeps a snapshot of the page at the failing step. Every check, run and validation has a **trace** that shows where the time went. Every LLM call is recorded with its exact tokens and cost.

---

## Tour the UI

Screenshots from a live account. Persian prompts and labels were translated to English for the docs shots (in-browser only — data in the app is unchanged).

### Studio

The landing page after login: create a new Signature, browse the shelf, and see recent runs.

<p align="center">
  <img src="docs/screenshots/02-studio.png" alt="Mazda studio landing page" width="100%" />
</p>

### Signatures (the shelf)

Every saved Signature lives here. Pick one to edit the wizard or start a run. **New workspace** makes a folder for the signatures of one part of the app; open it to add signatures or workspaces inside it, edit its description, see its combined catalogue, or **Run this workspace**. Every card has a *Move to…* picker.

<p align="center">
  <img src="docs/screenshots/03-signatures.png" alt="Signatures library" width="100%" />
</p>

### Upload (wizard step 1)

Drop UI source — a file or a folder of HTML, JS, templates, or any text-based frontend. Optional name, exclude globs, and a human description go to the analyzer as extra context.

<p align="center">
  <img src="docs/screenshots/04-upload.png" alt="New signature upload wizard" width="100%" />
</p>

The rest of the wizard (interactable → informational → relationships → flows → functions → validate → run) is the 8-step pipeline described below.

### Wizard walkthrough: `ManageDataStructureColumnMapping`

A real Signature from the running app — a legacy column-mapping UI (32 elements, dependency on `TermehCheckbox`). Below are the wizard steps after analysis.

#### Interactable (step 2)

22 interactive elements with Playwright selectors, plain-English descriptions, and optional logic notes. Dependencies (here: `TermehCheckbox`) are listed so nested components stay in context.

<p align="center">
  <img src="docs/screenshots/08-sig-interactable.png" alt="Interactable elements for ManageDataStructureColumnMapping" width="100%" />
</p>

#### Informational (step 3)

Read targets — headings, status icons, column names — that state functions snapshot during gather.

<p align="center">
  <img src="docs/screenshots/09-sig-informational.png" alt="Informational elements review" width="100%" />
</p>

#### Relationships (step 4)

Semantic graph of how elements relate (labels, controls, grouped-under, …). This Signature has 37 nodes and 49 edges.

<p align="center">
  <img src="docs/screenshots/10-sig-relationships.png" alt="Element relationship graph" width="100%" />
</p>

#### User flows (step 5)

DFA of plausible UI states and transitions (15 states, 27 transitions) — grounding for the function catalogue.

<p align="center">
  <img src="docs/screenshots/11-sig-flows.png" alt="User flows graph" width="100%" />
</p>

#### Functions (step 6)

Generated catalogue: **4 state** readers (`GetMappingCards`, `GetInputColumns`, …) and **11 actions** (`AssignInputColumnToCard`, `UnassignInputColumn`, `AutoMapColumns`, …). Each function can be tested live against the attached Chrome tab.

<p align="center">
  <img src="docs/screenshots/12-sig-functions.png" alt="Function catalogue for column mapping" width="100%" />
</p>

#### Run (step 7)

Enter a plain-English prompt (Persian or English). Mazda gathers state, plans, and executes.

<p align="center">
  <img src="docs/screenshots/13-sig-run.png" alt="Run prompt for the signature" width="100%" />
</p>

An executed run shows the gathered state snapshot, the plan (`UnassignInputColumn(cardIndex=2)`), and step results:

<p align="center">
  <img src="docs/screenshots/14-sig-run-result.png" alt="Executed run with gather, plan, and result" width="100%" />
</p>

### Runs

History of gather → plan → execute. Each run stores the prompt, state snapshot, plan, and execution result.

<p align="center">
  <img src="docs/screenshots/05-runs.png" alt="Runs history" width="100%" />
</p>

### MCP server

Expose Signatures or whole workspaces as MCP tools. Point a client at `/api/mcp` with your JWT; a tool call runs gather → plan → execute against the attached browser.

<p align="center">
  <img src="docs/screenshots/06-mcp.png" alt="MCP server settings" width="100%" />
</p>

### Browser attachment (CDP)

TopBar panel: pick the Chrome tab Mazda should drive. Gather, function tests, and execute all hit this tab — not whichever page happens to be first in the CDP list.

<p align="center">
  <img src="docs/screenshots/07-cdp.png" alt="CDP browser attachment panel" width="100%" />
</p>

### More pages

These pages have no screenshots yet:

- **Learn** (`/signatures/:id/learn`): record yourself using the component in the attached tab, say what you meant to do, and let Mazda analyze the recordings. Review what it understood, then apply the elements and flows it proposes.
- **Validate** (`/signatures/:id/validate`, wizard step 7): pick the functions (all by default), add an optional note for the agent, accept responsibility, and start. Each function gets its own short agent call; the page shows what the agent does live, then a verdict per function (works, fixed, broken, skipped, not reached). A fixed function shows its change as a diff, with **Undo fix**. Needs the Claude Code or Codex provider and the bridge.
- **Run failure snapshot:** when a step fails, the run page shows the page as it was: a screenshot, console, network and DOM.
- **Trace** (`/traces/:id`): where the time of a function check, run or validation went, down to each line of a function body, plus the LLM calls with their tokens and cost.
- **Usage** (`/usage`): every LLM call with its tokens (input, cache read, cache write, output) and cost, per day, per model and per kind of work. The run page shows its own calls.
- **Settings** (`/settings`): the language model (Claude Code or Codex on this computer, or any OpenAI-compatible API), Test connection, and the prices used to estimate cost.

---

## Example: a to-do list

Suppose you upload a simple to-do UI — an input, an add button, a list of tasks with done / remove / priority controls. Mazda walks the wizard once and produces a **Signature**: elements, relationships, flows, and a **function catalogue**.

### Signature shape

A Signature is Mazda's structured description of one UI surface. After analysis it looks like this (fields match the API DTO):

```json
{
  "id": "…",
  "name": "todo-list",
  "version": "1.2.0",
  "type": "list",
  "humanDescription": "A to-do list: add, complete, remove, and change priority.",
  "elements": [
    {
      "selector": "#task-input",
      "category": "Interactive",
      "elementType": "input",
      "description": "Name of the new task."
    },
    {
      "selector": "#priority-select",
      "category": "Interactive",
      "elementType": "select",
      "description": "Priority for the new task: low, med, or high."
    },
    {
      "selector": "#add-btn",
      "category": "Interactive",
      "elementType": "button",
      "description": "Adds the named task to the list."
    },
    {
      "selector": ".task-row",
      "category": "Informational",
      "elementType": "list-item",
      "description": "One task: name, priority, done checkbox, remove button."
    }
  ],
  "relationshipsJson": "{ \"nodes\": […], \"edges\": [{ \"from\": \"#add-btn\", \"to\": \".task-row\", \"relation\": \"creates\" }] }",
  "userFlowsJson": "{ \"nodes\": […], \"edges\": [{ \"from\": \"idle\", \"to\": \"added\", \"action\": \"AddTask\" }] }",
  "dependencyIds": []
}
```

`elements[].selector` is Playwright-ready CSS. Interactive elements are things the agent can operate; informational elements are read targets for state functions.

### Generated catalogue

```
state:   GetTasks()    → Task[]     // [{ index, name, priority, done }, ...]
         GetFilters()  → { view, sortBy }

action:  AddTask(name, priority)
         RemoveTask(index)
         DoneTask(index)
         ChangePriority(index, priority)
         SetFilter(view)
```

State functions are read-only and run automatically during gather. Action functions are the operations the planner can call — named for user intent (`AddTask`), not DOM clicks (`ClickAddButton`).

A catalogue function is stored as name + kind + JSON Schema + a Playwright body:

```json
{
  "name": "GetTasks",
  "kind": "state",
  "description": "Returns every task currently in the list.",
  "parametersJsonSchema": { "type": "object", "properties": {} },
  "returnsJsonSchema": {
    "type": "array",
    "items": {
      "type": "object",
      "properties": {
        "index": { "type": "integer" },
        "name": { "type": "string" },
        "priority": { "type": "string", "enum": ["low", "med", "high"] },
        "done": { "type": "boolean" }
      }
    }
  }
}
```

```ts
// GetTasks — state. No args; return value is the gather snapshot.
async (page) => {
  return page.$$eval(".task-row", (rows) =>
    rows.map((row, index) => ({
      index,
      name: row.querySelector(".title")?.textContent?.trim() ?? "",
      priority: row.getAttribute("data-priority") ?? "med",
      done: row.querySelector("input[type=checkbox]")?.checked ?? false,
    }))
  );
};
```

```json
{
  "name": "AddTask",
  "kind": "action",
  "description": "Adds a task with the given name and priority.",
  "parametersJsonSchema": {
    "type": "object",
    "required": ["name", "priority"],
    "properties": {
      "name": { "type": "string" },
      "priority": { "type": "string", "enum": ["low", "med", "high"] }
    }
  },
  "returnsJsonSchema": { "type": "null" }
}
```

```ts
// AddTask — action. Args are destructured from the plan step.
async (page, { name, priority }) => {
  await page.fill("#task-input", name);
  await page.selectOption("#priority-select", priority);
  await page.click("#add-btn");
};
```

Bodies run against the attached Chrome tab. The planner never sees the TypeScript — only `name`, `description`, and the schemas.

### Runtime: one prompt

User asks: *"mark buy-milk done and add buy-bread as high priority"*

**1. Gather** — Mazda runs the state functions against the attached browser:

```json
{
  "signature": "todo-list@1.2.0",
  "state": {
    "GetTasks": [
      { "index": 0, "name": "buy milk", "priority": "med", "done": false }
    ],
    "GetFilters": { "view": "all", "sortBy": "created" }
  }
}
```

**2. Plan** — the only runtime LLM call. It picks functions and fills literal args from the snapshot:

```json
{
  "reasoning": "buy milk is index 0 (not done). Mark it, then append the new task.",
  "steps": [
    { "id": "s1", "call": "DoneTask", "args": { "index": 0 } },
    { "id": "s2", "call": "AddTask",  "args": { "name": "buy bread", "priority": "high" } }
  ]
}
```

**3. Execute** — the interpreter runs those Playwright bodies in order. No Playwright is authored at request time; the model never reasons about selectors on the hot path.

---

## Signature wizard (8 steps)

| Step | Route | What happens |
|------|-------|--------------|
| 1. Upload | `/signatures/new` | Paste or upload UI source (HTML, JS, templates, component files); LLM extracts interactive elements |
| 2. Interactable | `/signatures/:id` | Review/edit interactive selectors |
| 3. Informational | `/signatures/:id/informational` | Read-only / status selectors |
| 4. Relationships | `/signatures/:id/relationships` | Semantic element graph |
| 5. User flows | `/signatures/:id/flows` | DFA-shaped flow graph |
| 6. Functions | `/signatures/:id/functions` | Generate & test the function catalogue |
| 7. Validate | `/signatures/:id/validate` | An agent runs each function in the attached tab, checks what it did, and fixes the body |
| 8. Run | `/signatures/:sigId/run` | gather → plan → execute against attached browser |

These are Manual mode's steps. An AutoPilot signature shows four: Learn (`/signatures/:id/learn`), Functions, Validate and Run.

Signatures can **embed other signatures** as dependencies; the effective context merges transitively at generation time.

---

## Quick start

### Prerequisites

- [Docker](https://docs.docker.com/get-docker/) and Docker Compose
- An LLM: either an **OpenAI-compatible** endpoint (OpenAI, Ollama, OpenRouter, Groq, DeepSeek, vLLM, etc.) or the **Claude Code** CLI logged in on your computer (see [LLM provider configuration](#llm-provider-configuration))
- **Google Chrome** with remote debugging enabled (for runs)

### 1. Configure environment

```bash
git clone <your-repo-url>
cd mazda-app
cp .env.example .env
```

Edit `.env`:

```env
JWT_SECRET=change-me-this-must-be-at-least-32-chars-long
LLM_PROVIDER=openai          # or claude-code; the Settings page can change it later
LLM_BASE_URL=https://api.openai.com/v1
LLM_API_KEY=sk-...
LLM_ANALYZER_MODEL=gpt-4o-mini
LLM_GENERATOR_MODEL=gpt-4o
LLM_TIMEOUT_SECONDS=600
```

### 2. Start the stack

```bash
docker compose --env-file .env up --build
```

| Service | URL |
|---------|-----|
| Frontend | http://localhost:5173 |
| API + Swagger | http://localhost:5080/swagger |
| PostgreSQL | `localhost:5434` (user/pass/db: `mazda`) |

The API auto-creates the database schema on first boot.

### 3. Attach Chrome (required for runs)

Start Chrome with remote debugging:

```bash
# Windows
"C:\Program Files\Google\Chrome\Application\chrome.exe" --remote-debugging-port=9222 --remote-debugging-address=0.0.0.0

# macOS
/Applications/Google\ Chrome.app/Contents/MacOS/Google\ Chrome --remote-debugging-port=9222 --remote-debugging-address=0.0.0.0

# Linux
google-chrome --remote-debugging-port=9222 --remote-debugging-address=0.0.0.0
```

In the Mazda UI TopBar, open the **CDP panel**, verify the browser is reachable, and **attach** to the tab you want to automate.

### 4. Create your first Signature

1. Register / sign in at http://localhost:5173
2. **New Signature** → paste or upload UI source (HTML, JS, or any frontend files) → run analysis
3. Walk through the wizard steps (interactable → informational → relationships → flows → functions)
4. Test individual functions in the Functions step against your attached tab
5. **Run** with a plain-English prompt (e.g. *"Add a task called 'Buy milk' with high priority"*)

---

## LLM provider configuration

Choose the provider in **Settings → Language model**. The page's values override `.env`, and an empty field uses `.env`. There are three providers: Claude Code or Codex on this computer, or an API key:

### Claude Code on this computer (no API key)

Mazda can use the [Claude Code](https://claude.com/claude-code) CLI you already have, with your own login (subscription). Mazda runs in Docker, so a small bridge on your computer runs `claude -p` for it:

```bash
# once: a shared token for the bridge and the API (both read .env)
echo "CLAUDE_BRIDGE_TOKEN=$(node -e "console.log(require('crypto').randomBytes(32).toString('hex'))")" >> .env
docker compose up -d api

# keep this running while you use Mazda
node tools/claude-bridge/bridge.mjs
```

Then choose **Claude Code on this computer** in Settings and click **Test connection**. The defaults are `sonnet` for analysis and `opus` for code, plans and fixes. You can use any alias or full model id. Each call is isolated from your own Claude Code setup: no tools, MCP servers, hooks or CLAUDE.md are used, and no session is saved.

**Learn automatically** also uses the bridge, on its `/v1/agent` route. Claude Code gets only Mazda's browser tools for the task, at `MAZDA_API_URL/api/autolearn/<run>/mcp` with a one-time token. `MAZDA_API_URL` defaults to `http://127.0.0.1:5080`, the API's published port; set it in `.env` if you changed that port. Restart an older bridge so it offers the agent route. Learning automatically needs the Claude Code provider.

Settings has a **Learning automatically** block under Claude Code with three fields:
- **Model**: the model that explores. It defaults to the generator model.
- **Effort**: Claude Code's `--effort` level, from `low` to `max`.
- **Stop at 5-hour usage**: a percentage. Claude Code reports how much of your subscription's 5-hour window is used after each model call. Once that reaches your percentage, exploring stops right away with the stop reason "UsageLimit", and a new run won't start until the window resets. Sections already recorded are still analyzed.

The effort level and the usage stop need a bridge from this version.

### Codex on this computer (no API key)

The same bridge also runs the [Codex](https://developers.openai.com/codex) CLI with your own login (ChatGPT subscription). Install Codex, sign in once with `codex login`, start the bridge as above, then choose **Codex on this computer** in Settings. The bridge finds whichever CLIs are installed and needs at least one; set `CODEX_BIN` (or `CLAUDE_BIN`) in `.env` if one isn't on `PATH`.

- **Models**: an empty model field uses the model your Codex is set to. Otherwise use any name `codex -m` accepts.
- **Learning automatically** has the same three fields as for Claude Code. Effort is Codex's `model_reasoning_effort`, from `minimal` to `xhigh`. The 5-hour usage comes from Codex's app server, read at the start of each agent turn, at most every 20 s during it, and after it.
- **Isolation**: each call runs `codex exec` in an empty temporary folder with `--ignore-user-config`, `--ignore-rules` and `--ephemeral`, in a read-only sandbox with approvals off. Codex's own tools are switched off (shell, web search, apps, plugins, browser and computer use, image tools, hooks), so while exploring its only working tools are Mazda's browser tools. Your login is the only thing used from your Codex setup.
- **Cost**: Codex reports tokens but no cost. Its calls are priced from **Settings → Prices** when their model has a price there; on a subscription you are not billed per token anyway.

### LLM usage

Every LLM call is recorded with its exact token counts: uncached input, cache reads, cache writes, output and reasoning. Each call also gets its cost. Claude Code and OpenRouter report it; for Codex and other API-key models it is estimated from the price list in **Settings → Prices**. You can see it on each run's page, in the runs list, and on the **Usage** page, with totals per day, model and kind of work.

### Any OpenAI-compatible API

Mazda speaks the **OpenAI Chat Completions API**. Set four env vars, or use the Settings page, to point at any compatible endpoint:

| Provider | `LLM_BASE_URL` | Notes |
|----------|----------------|-------|
| OpenAI | `https://api.openai.com/v1` | Default. `gpt-4o-mini` + `gpt-4o` recommended |
| Ollama | `http://host.docker.internal:11434/v1` | `LLM_API_KEY=ollama` (any non-empty string) |
| OpenRouter | `https://openrouter.ai/api/v1` | Models namespaced, e.g. `openai/gpt-4o` |
| DeepSeek | `https://api.deepseek.com/v1` | `deepseek-chat`, `deepseek-coder` |
| Groq | `https://api.groq.com/openai/v1` | Fast inference; Llama family |
| Together | `https://api.together.xyz/v1` | Open-weight models |
| vLLM / LM Studio | `http://host.docker.internal:8000/v1` | Use your served model name |

**Docker note:** Local LLM servers are reached from the API container at `host.docker.internal`. On Linux, `extra_hosts: ["host.docker.internal:host-gateway"]` is already configured in `docker-compose.yml`.

**Compatibility notes:**
- The analyzer uses `response_format=json_object`. OpenAI, OpenRouter, DeepSeek, Groq, and Together support this; older Ollama builds may not.
- Model quality matters: the analyzer reads frontend source (HTML, JS, JSX, templates); the planner/generator need reliable structured output. Local 7–8B models work for analysis but may produce weaker plans.

---

## Development

### Frontend only (hot reload)

With the API running in Docker:

```bash
cd frontend
npm install
npm run dev    # http://localhost:5173 — proxies /api → localhost:5080
```

### Rebuild after backend changes

```bash
docker compose --env-file .env up --build api
```

### Rebuild after frontend changes (production container)

```bash
docker compose --env-file .env up --build web
```

---

## API reference

All authenticated routes require `Authorization: Bearer <jwt>`. Full routing: [`backend/src/Mazda.Api/Endpoints/Endpoints.cs`](backend/src/Mazda.Api/Endpoints/Endpoints.cs).

### Meta

| Method | Path | Auth | Purpose |
|--------|------|:----:|---------|
| GET | `/health` | – | Health check |
| GET | `/api/meta` | – | The LLM in effect (provider, models, ready) |
| GET / PUT | `/api/settings/llm` | ✓ | LLM settings (API keys are write-only) |
| POST | `/api/settings/llm/test` | ✓ | Send "Reply with OK" through the settings in effect |

### Auth

| Method | Path | Purpose |
|--------|------|---------|
| POST | `/api/auth/register` | Create account |
| POST | `/api/auth/login` | Sign in, receive JWT |

### Signatures

| Method | Path | Purpose |
|--------|------|---------|
| GET | `/api/signatures/` | List signatures |
| POST | `/api/signatures/` | Create signature |
| GET | `/api/signatures/{id}` | Get signature |
| PUT | `/api/signatures/{id}` | Update signature |
| DELETE | `/api/signatures/{id}` | Delete signature |
| PUT | `/api/signatures/{id}/description` | Update human description |
| POST | `/api/signatures/analyze` | LLM extract from component source |
| POST | `/api/signatures/{id}/reanalyze-interactive` | Re-run interactive analysis |
| POST | `/api/signatures/{id}/analyze-informational` | Informational element pass |
| POST | `/api/signatures/{id}/analyze-relationships` | Generate relationship graph |
| PUT | `/api/signatures/{id}/relationships` | Save relationship graph |
| POST | `/api/signatures/{id}/flows/generate` | Generate user flows |
| PUT | `/api/signatures/{id}/flows` | Save user flows |
| GET/POST/DELETE | `/api/signatures/{id}/dependencies[...]` | Manage signature dependencies |
| GET | `/api/signatures/{id}/functions` | List function catalogue |
| POST | `/api/signatures/{id}/functions/generate` | LLM generate catalogue |
| POST/PUT/DELETE | `/api/signatures/{id}/functions[...]` | CRUD functions |
| POST | `/api/signatures/{id}/functions/{fid}/test` | Test function against browser |
| POST | `/api/signatures/{id}/functions/{fid}/fix` | AI-propose body fix |

### Generations (runs)

| Method | Path | Purpose |
|--------|------|---------|
| GET | `/api/generations/recent` | List recent runs |
| GET | `/api/generations/{id}` | Get run (state, plan, result) |
| POST | `/api/generations/plan` | Create run: gather state + LLM plan (sync) |
| POST | `/api/generations/plan/stop?signature={id}` | Stop the planning in progress (the run becomes `Stopped`); `?workspace={id}` for a workspace run |
| POST | `/api/generations/{id}/execute` | Execute plan (async) |
| POST | `/api/generations/{id}/stop` | Stop a run in the browser (execution becomes `Cancelled`) |
| GET | `/api/generations/{id}/execution/stream` | SSE live step events |
| GET | `/api/generations/{id}/forensics` | Page snapshot of the step that failed |
| GET | `/api/generations/{id}/forensics/network` | Network log around the failure (`urlContains`, `step`, `failedOnly`) |

`POST /api/generations/plan` takes `signatureId` or `workspaceId` (exactly one) and `prompt`. A workspace run records the sections it used in `scopeJson`.

### Workspaces

| Method | Path | Purpose |
|--------|------|---------|
| GET | `/api/workspaces` | All your workspaces, flat, with `parentId`, signature and function counts |
| POST | `/api/workspaces` | Create one (`name`, `description`, `parentId`) |
| PUT | `/api/workspaces/{id}` | Rename it and change its description |
| PATCH | `/api/workspaces/{id}/parent` | Move it under another workspace, or to the top (`parentId: null`) |
| DELETE | `/api/workspaces/{id}` | Delete it; its signatures and workspaces move up to its parent |
| GET | `/api/workspaces/{id}/catalogue` | Every function a run of it can use, by workspace and signature |
| PATCH | `/api/signatures/{id}/workspace` | Move a signature into a workspace, or to the top (`workspaceId: null`) |
| GET | `/api/signatures/{id}/usable-functions` | The functions the rest of its app already has (every other signature under its top-level workspace, nearest first), which learning reuses |

### Recordings (learn by watching)

| Method | Path | Purpose |
|--------|------|---------|
| GET / POST | `/api/signatures/{id}/recordings` | List recordings / start one on the attached tab |
| POST | `/api/signatures/{id}/recordings/analyze` | Analyze several recordings together (`fresh` to replace learned elements) |
| GET / PATCH / DELETE | `/api/recordings/{rid}` | Get; rename, set the intent or "use for grounding"; delete |
| POST | `/api/recordings/{rid}/stop` | Stop recording |
| GET | `/api/recordings/{rid}/events`, `/episodes`, `/stream` | Raw events, condensed episodes, SSE live feed |
| POST | `/api/recordings/{rid}/analyze`, `/apply` | Analyze one recording; apply a proposal |
| GET | `/api/recordings/{rid}/proposal` | The proposal stored by the recording's last analysis |

### Learn automatically

| Method | Path | Purpose |
|--------|------|---------|
| GET / POST | `/api/signatures/{id}/autolearn` | List runs / start exploring the attached tab (`minutes`, `acceptRisk: true`, `focus`, `allowedOrigins`; needs Claude Code) |
| GET / DELETE | `/api/autolearn/{rid}` | Get a run with its sections; delete it (its recordings stay) |
| POST | `/api/autolearn/{rid}/stop` | Stop the run |
| POST | `/api/autolearn/{rid}/apply` | Apply the sections' proposals in order (all, one `area`, or `sectionIds`) |
| GET | `/api/autolearn/{rid}/stream` | SSE progress: sections, agent actions, analyses |
| POST | `/api/autolearn/{rid}/mcp` | The agent's browser and section tools (MCP; bearer = the current call's one-time token, used by the bridge) |

### Validation

| Method | Path | Purpose |
|--------|------|---------|
| GET / POST | `/api/signatures/{id}/validations` | List runs / start validating functions in the attached tab (`functionIds`, `hint`, `acceptRisk: true`, `allowedOrigins`; needs Claude Code or Codex) |
| GET / DELETE | `/api/validations/{vid}` | Get a run with its per-function results; delete it |
| POST | `/api/validations/{vid}/stop` | Stop the run (an unconfirmed change is undone) |
| POST | `/api/validations/{vid}/revert` | Undo one fix (`resultId`) |
| GET | `/api/validations/{vid}/stream` | SSE progress: functions, agent actions, runs, body changes |

### Traces and usage

| Method | Path | Purpose |
|--------|------|---------|
| GET | `/api/traces/{id}` | One trace with its summary |
| GET | `/api/traces?subject={id}` | Traces of a run, validation run or function |
| GET | `/api/usage/calls?subject={id}` | LLM calls and totals of a run or validation run |
| GET | `/api/usage/subjects?ids=a,b` | LLM totals per run (for lists) |
| GET | `/api/usage/summary?from&to&tz` | Totals per day, model and kind of work, plus the latest calls |

### CDP (browser attachment)

| Method | Path | Purpose |
|--------|------|---------|
| GET | `/api/cdp/status` | Probe browser, list tabs |
| POST | `/api/cdp/attach` | Attach to tab by `targetId` |
| POST | `/api/cdp/detach` | Detach |
| PUT | `/api/cdp/port` | Set CDP port |

### MCP

| Method | Path | Purpose |
|--------|------|---------|
| GET/POST | `/api/mcp` | Streamable HTTP + legacy SSE transport. Besides your tools it lists `get_run_failure`, `get_step_artifact` and `search_run_network` for debugging a failed run |
| POST | `/api/mcp/messages` | Legacy SSE message channel |
| GET/POST/PUT/DELETE | `/api/mcp-tools[...]` | CRUD exposed MCP tools |

---

## Tech stack

| Layer | Technologies |
|-------|-------------|
| Frontend | React 18, TypeScript, Vite 5, React Router 6, TanStack Query, Zustand, Monaco Editor, React Flow |
| Backend | ASP.NET Core 8, Minimal APIs, MediatR, FluentValidation, JWT Bearer |
| Database | PostgreSQL 16, EF Core 8 |
| LLM | OpenAI SDK (any OpenAI-compatible endpoint), or the Claude Code CLI through a host bridge (`tools/claude-bridge`) |
| Browser | Playwright, CDP attach |
| Protocol | MCP (Model Context Protocol) |
| Deploy | Docker Compose (api + web + db), nginx SPA |

---

## How Mazda compares

### Measured: Mazda vs Claude driving the browser

We gave one prompt to Mazda and to Claude driving the browser itself, on the same live BI dashboard: *"Build some charts to examine discount, profit, dollar sales and unit sales by country, state and order number."* Both used the same model, claude-opus-5-5, and every run ended with the same three clustered column charts.

<p align="center">
  <img src="docs/mazda-vs-claude.png" alt="Mazda vs Claude driving the browser: 8.7× cheaper and 2.1× faster" width="100%" />
</p>

| | Mazda | Claude + Playwright MCP (3 runs) |
|---|---|---|
| LLM cost per request | **$0.083** | $0.525 – $0.740 |
| Wall time | **2:12** | 3:06 – 6:24 |
| LLM calls | **1** (the plan) | 33 – 42 turns |
| Tokens processed | **8.0k** | 562k – 831k |

How it was measured:
- **Cost** is the API list price that Claude Code reports.
- **Mazda's time** is gather + plan plus execute, taken from its traces. The author's review pause between them isn't counted.
- **Claude** ran as `claude -p` with Playwright MCP, attached over CDP to the same logged-in tab. It got a short system prompt and no hints about the app, and the dashboard was emptied before each run.
- **Not included:** Mazda's one-time cost to analyse the component and generate its catalogue. It is paid once per component and shared by every later request.

### Comparison table

Mazda sits in a different architectural bucket from most "AI browser agent" tools. The table below compares the main alternatives by **when** LLM work happens and **what** gets reused across runs.

| Tool | Type | When LLM runs | What gets cached / reused | Best for | Weak at |
|------|------|---------------|---------------------------|----------|---------|
| **[Mazda](MAZDA.md)** | Design-time analyser + runtime planner | Heavy once per UI component (wizard); light LLM call per agent request (plan only) | **Function catalogue** — pre-authored Playwright ops + semantic Signature stored in DB | Legacy internal web apps you control; repeatable agent tasks on known components; **50h → 1h** agent dev | One-off exploration of arbitrary sites; apps you can't inspect source for; fully dynamic third-party UIs |
| **[Stagehand](https://docs.stagehand.dev/)** | Playwright + `act()` / `observe()` / `extract()` | LLM on every uncached action | **[Server-side cache](https://docs.stagehand.dev/v3/best-practices/caching)** (Browserbase): instruction + page content → action replay; **[local `cacheDir`](https://docs.stagehand.dev/v3/best-practices/caching)** for filesystem persistence | General-purpose web automation; self-healing when layout shifts slightly; quick scripts without upfront analysis | Deep frontend logic you must encode in agent code; multi-component internal apps where you want a stable API-like contract |
| **[browser-use](https://github.com/browser-use/browser-use)** | Autonomous agent loop (Python) | LLM **every step** (observe → reason → act) | Optional custom tooling; no built-in semantic catalogue | Open-ended tasks ("find cheapest flight"); research/scraping; embed in Python products | Predictable production workflows on legacy apps; cost/latency at scale; reproducing exact business logic |
| **[Skyvern](https://github.com/Skyvern-AI/skyvern)** | Vision + LLM agent (APA) | LLM **every step**; reads page visually at runtime | Workflow definitions; no design-time source analysis | Third-party portals with no API, MFA/SSO, layout changes | Apps where you have source access and want deterministic ops; non-web desktop (SAP GUI, etc.) |
| **[LaVague](https://github.com/lavague-ai/LaVague)** | World Model + Action Engine | LLM per instruction; generates Playwright/Selenium **at runtime** | Test runner / token tracking; no action cache | QA automation from Gherkin; experimentation | Production agent contracts; legacy apps with complex client-side state machines |
| **[Playwright MCP](https://github.com/microsoft/playwright-mcp)** | Low-level MCP browser tools | LLM decides tool calls each turn; no caching layer | None — raw accessibility-tree snapshots | Coding agents (Cursor, Claude) exploring any page ad hoc | Stable high-level ops for a known component; reducing token burn on repeat tasks |
| **[Anthropic Browser Use](https://platform.claude.com/docs/en/agents-and-tools/tool-use/browser-use-tool)** | Client toolset (27 browser primitives) | LLM every turn in your agent loop | None built-in — you implement executor + session | Claude-native agents with structured a11y tree + screenshots | Pre-built semantic catalogue; legacy app onboarding at scale |
| **Traditional RPA** (UiPath, etc.) | Record & replay selectors | No LLM (unless added) | Recorded scripts | Stable internal ERP with dedicated RPA team | Poorly documented APIs + frontend logic; layout changes break selectors |

### Mazda vs Stagehand caching — the key difference

Both tools reduce LLM cost on repeat work, but they cache **different layers**:

```
Stagehand (runtime action cache)
    "click the Sign in button" + current page snapshot
        → LLM (on MISS) → cached Playwright action
        → replay on HIT (no tokens)

Mazda (design-time catalogue)
    UI source analyzed once
        → Signature + GetTasks(), AddTask(name), …
        → runtime: gather(state) + plan(function names + args)
        → execute pre-validated Playwright bodies (no Playwright generation at runtime)
```

| Dimension | Stagehand cache | Mazda function catalogue |
|-----------|-----------------|--------------------------|
| **Cache key** | Natural-language instruction + live page content ([docs](https://docs.stagehand.dev/v3/best-practices/caching)) | Component identity + curated function schemas |
| **What's stored** | Resolved low-level action (selector, method, args) | High-level **State** + **Action** functions with JSON Schema |
| **LLM on repeat run** | Zero on cache HIT; full inference on MISS | Planner only (~pick `AddTask` + args); never writes Playwright |
| **Invalidation** | Page structure/content change → cache MISS → re-infer | Element/selector change → `InvalidateDerivedCaches()` → re-run wizard |
| **Abstraction level** | Still DOM/instruction-oriented (`act("click Sign in")`) | Semantic/app-oriented (`AddTask(name, priority)`) |
| **Variables** | `%email%` placeholders share one cache entry across values ([docs](https://docs.stagehand.dev/v3/best-practices/caching)) | Function parameters with JSON Schema validation |
| **Setup cost** | Low — point at URL and go | Higher — 8-step wizard per component |
| **Payoff** | Faster/cheaper **repeat identical actions** on similar pages | Faster/cheaper **repeat business operations** on known components forever |

**Analogy:** Stagehand caching is like memoizing SQL query plans. Mazda's catalogue is like defining stored procedures upfront.

### Mazda — pros and cons

**Pros**
- **Amortised LLM cost:** Playwright authoring happens once per component, not per agent request ([FUNCTION_CATALOGUE.md](FUNCTION_CATALOGUE.md))
- **Stable agent contract:** Agents call `AddTask(name)` not `"click the third button in the modal"` — schema-validated before browser touch
- **Legacy-app fit:** Built for poorly documented APIs + frontend-held logic (the 50h → 1h origin story)
- **Framework-agnostic:** Works with HTML/JS, React, Vue, or any text-based UI source
- **Inspectable & editable:** 8-step wizard, live function testing, AI-assisted fix, hand-edited bodies, agent validation of each function
- **Observable:** failure snapshots, per-line traces, and exact LLM tokens and cost for every call
- **MCP integration:** Expose curated tools to external agents via `/api/mcp`
- **Self-hosted:** Docker Compose, your LLM, your Chrome via CDP — no vendor browser lock-in

**Cons**
- **Upfront investment:** Each component needs the wizard pipeline before runtime pays off
- **Source access helps:** Analyser works best when you can upload/paste UI source. Without it, learn by watching needs you to demonstrate the component; arbitrary black-box sites are harder
- **UI change maintenance:** Selector/body updates require re-analysis or manual edits (like any selector-based approach, but with clearer invalidation)
- **No runtime vision fallback:** Relies on DOM/selectors + state functions, not computer-vision re-read of the page (unlike Skyvern)
- **Browser-only:** Web tab via CDP — no native desktop apps (SAP GUI, Citrix, etc.)
- **No built-in action cache:** Unlike [Stagehand's Browserbase/local cache](https://docs.stagehand.dev/v3/best-practices/caching), Mazda doesn't memoize raw `act()` results — the catalogue *is* the cache, but it must be built first

### When to pick Mazda vs alternatives

| Your situation | Pick |
|----------------|------|
| Internal legacy web app, you have (or can get) UI source, same operations repeated by agents | **Mazda** |
| Quick one-off automation on a site you've never seen; no source access | **Stagehand**, **browser-use**, or **Skyvern** |
| Claude/Cursor agent exploring pages during development | **Playwright MCP** |
| Third-party portal with MFA, frequent layout changes, no source | **Skyvern** |
| Already invested in RPA team + stable SAP/Oracle selectors | **UiPath** / traditional RPA |
| Python product embedding a general web agent | **browser-use** |

---

## Documentation

| Document | Contents |
|----------|----------|
| [MAZDA.md](MAZDA.md) | Full architecture, runtime pipeline, LLM providers and usage, CDP stack, learn by watching, validation, traces, MCP server, persistence, ops, glossary |
| [FUNCTION_CATALOGUE.md](FUNCTION_CATALOGUE.md) | Function catalogue design, live testing, browser attachment, AI fix |

---

## Project structure

```
mazda-app/
├── backend/
│   ├── src/
│   │   ├── Mazda.Domain/          # Entities
│   │   ├── Mazda.Application/     # Use cases
│   │   ├── Mazda.Infrastructure/  # EF Core, LLM, Playwright, CDP
│   │   └── Mazda.Api/             # HTTP endpoints, MCP
│   └── tests/Mazda.Tests/         # Unit tests (dotnet test)
├── frontend/
│   └── src/
│       ├── app/                   # Router, auth guard
│       ├── shared/                # API client, components, tokens
│       └── features/              # auth, studio, signatures, generation, recordings,
│                                  # validation, traces, usage, settings, cdp, mcp
├── tools/claude-bridge/           # Host bridge for Claude Code (node bridge.mjs)
├── docker-compose.yml
├── .env.example
├── MAZDA.md
└── FUNCTION_CATALOGUE.md
```

---

## License

Apache License 2.0. See [LICENSE](LICENSE) for details.
