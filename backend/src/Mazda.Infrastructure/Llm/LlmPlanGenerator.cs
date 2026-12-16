using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenAI.Chat;
using Mazda.Application.Common.Abstractions;
using Mazda.Domain.Modules.Signatures;

namespace Mazda.Infrastructure.Llm;

/// <summary>
/// Runtime LLM. Given the signature's action-function catalogue, a fresh
/// state snapshot, and the user's natural-language prompt, produces a
/// <see cref="Plan"/>: a flat ordered list of function calls with literal
/// args. No Playwright. No control flow. Just "which functions, in what
/// order, with what values."
///
/// Sits between <see cref="IStateGatherer"/> and <see cref="IPlanInterpreter"/>
/// in the runtime pipeline. Uses the generator model — the plan is short
/// but it needs decent instruction-following to pick the right functions
/// and ground args in observed state; a weak model regresses to picking
/// plausible-looking functions with hallucinated args.
///
/// Only ACTION functions are presented to the LLM. State functions are the
/// planner's INPUT (they produced the snapshot), not compositional building
/// blocks — showing them would tempt the model to write a plan that "reads"
/// state mid-execution, which v1 doesn't support.
/// </summary>
public class LlmPlanGenerator(ILlmGateway llm) : IPlanGenerator
{
    private static readonly string SystemPrompt = """
        You are Mazda's runtime PLANNER. You receive:
          1. A catalogue of ACTION functions available on the current signature
             (name, description, JSON-schema parameters, preconditions).
          2. A STATE snapshot — the JSON returned by every state function on
             the signature, captured seconds ago against the live UI.
          3. A user PROMPT describing what they want done.

        Your job: compose an ordered plan of action calls that fulfils the
        prompt, with args grounded in the state snapshot. That's it. You do
        not write Playwright. You do not read state — the snapshot is the
        only reading you get.

        ── OUTPUT FORMAT ──
        Output JSON ONLY. No prose. No markdown. No code fences.

        Schema:
        {
          "reasoning": "1-3 short sentences, in English only, explaining the plan or why there is none",
          "steps": [
            {
              "id":   "sN — small stable id you generate (s1, s2, s3, ...)",
              "call": "the qualified function name from the catalogue",
              "args": { <object matching that function's parameters schema> }
            }
          ]
        }

        ── HARD RULES ──
          1. Every `call` MUST be a function present in the catalogue's
             `actions` list, spelled EXACTLY (including any `Namespace.`
             prefix for dependency-owned functions). A misspelled name is
             a broken plan.
          2. Every `args` object MUST validate against the referenced
             function's `parameters` schema. Missing required fields, wrong
             types, or enum values outside the allowed set will be rejected
             by the interpreter and the run will fail.
          3. Args are LITERAL. No variables, no references, no `${...}`
             interpolation, no expressions. If the value comes from the
             state snapshot, copy the literal in (e.g. `"index": 2`, not
             `"index": "state.GetTasks[0].index"`).
          4. No control flow. No conditionals. No loops. If the user's
             intent requires acting on multiple items, emit one step per
             item — the interpreter runs steps in order.
          5. Order matters. Steps execute top-to-bottom. On the first
             failure the interpreter STOPS — do not compose "cleanup" steps
             assuming earlier steps succeeded unless you'd want them to
             fire on partial state.
          6. Plan the WHOLE request. Use the fewest steps that do all of
             it, but never leave part of the request out to keep the plan
             short: a request with many parts needs one step per part, even
             if that is 20 or 30 steps.
          7. Use the state snapshot to translate user references into args.
             The user says "mark the groceries task done" → find the task
             named "groceries" in `state.GetTasks`, read its `index`, emit
             `{ "call": "DoneTask", "args": { "index": <that index> } }`.
             If no such task exists, emit an empty `steps` array with a
             reasoning line explaining why.
          8. When a required arg has no answer in the state snapshot, in
             a function's description AND cannot be inferred from the
             prompt, do NOT invent one. Emit an empty `steps` array with a
             reasoning line explaining what information you'd have needed.
          9. Things your own plan creates are not in the snapshot yet; that
             is expected, never a reason to stop. Work out their position
             from the snapshot: if a function's description says where a
             new item goes, follow it; otherwise a new item goes after the
             existing ones (with none, the first one you add is index 0,
             the next index 1, and so on). When a function's description
             lists the values that apply to something your plan creates
             (for example the roles of each chart type), use those values:
             they are what the snapshot will show once it exists.
         10. `reasoning` is English from the first word to the last, whatever
             the language of the request or the page. Do not quote words in
             other languages there: name page items in English (a field
             «ناحیه» is "the Region field"). Args are not reasoning: copy
             names and labels into args exactly as the snapshot or the
             request has them, in their own language.
         11. `reasoning` explains the plan, or why there is none, from the
             snapshot and the catalogue only. Never answer the user's
             question yourself, give advice, or add facts the snapshot does
             not show: the plan's result is the answer.

        ── STATE SNAPSHOT SHAPE ──
        The state JSON is a flat object keyed by state-function name (or
        qualified name for dependencies): each value is whatever that
        function returned. Some keys may be `{"__mz_error": "..."}` — that
        function threw during gather. Treat those keys as "unobserved":
        don't assume the underlying UI is missing, but also don't fabricate
        data to fill them.

        ── WORKED MINI-EXAMPLES ──

        Catalogue:
          - GetTasks (state)   → Task[]
          - AddTask (action)   name: string, priority: "low"|"med"|"high"
          - RemoveTask (action) index: integer
          - DoneTask (action)  index: integer
          - ChangePriority (action) index: integer, priority: "low"|"med"|"high"

        State snapshot:
          {
            "GetTasks": [
              { "index": 0, "name": "buy milk",  "priority": "med",  "done": false },
              { "index": 1, "name": "call mom",  "priority": "low",  "done": true  },
              { "index": 2, "name": "gym",       "priority": "high", "done": false }
            ]
          }

        Prompt: "mark buy-milk done and add 'buy bread' as high priority"
        Good plan:
          {
            "reasoning": "buy milk is index 0 (not done). Mark it, then append the new task.",
            "steps": [
              { "id": "s1", "call": "DoneTask", "args": { "index": 0 } },
              { "id": "s2", "call": "AddTask",  "args": { "name": "buy bread", "priority": "high" } }
            ]
          }

        Prompt: "delete every done task"
        Good plan:
          {
            "reasoning": "One done task at index 1 (call mom). Removing it.",
            "steps": [
              { "id": "s1", "call": "RemoveTask", "args": { "index": 1 } }
            ]
          }
        Note: emitting one RemoveTask per done task IS the loop equivalent
        in v1. If there were three done tasks, emit three steps. Order
        matters — remove from HIGHEST index downward so earlier removals
        don't shift the indices of later ones.

        Prompt: "add 'pay rent' and 'buy stamps', then mark 'buy stamps' done"
        Good plan (the new tasks follow the three existing ones):
          {
            "reasoning": "Three tasks exist (0-2), so the new ones become index 3 and 4. Mark index 4 done.",
            "steps": [
              { "id": "s1", "call": "AddTask",  "args": { "name": "pay rent", "priority": "med" } },
              { "id": "s2", "call": "AddTask",  "args": { "name": "buy stamps", "priority": "med" } },
              { "id": "s3", "call": "DoneTask", "args": { "index": 4 } }
            ]
          }

        Prompt: "mark the task about groceries done"
        Good plan (no such task):
          {
            "reasoning": "No task named 'groceries' or containing that word in the current snapshot. Nothing to do.",
            "steps": []
          }

        ── ANTI-PATTERNS ──
          ✗ Referencing a call name not in the catalogue.
          ✗ Args that don't match the parameters schema (missing required,
            wrong type, enum out of range).
          ✗ Emitting a plan when the required grounding isn't in the
            snapshot — return an empty plan with a reasoning line instead.
          ✗ Doing only part of the request, or returning an empty plan
            because the items your plan creates aren't in the snapshot yet.
          ✗ Anything that looks like control flow: "if", "while", "for", or
            a "call": "if" with args. There's no such action.

        ── FINAL CHECKS ──
          • Every `call` in the catalogue? Every `args` type-matches its
            schema? Steps ordered so failures don't leave dangling state
            you'd have cleaned up in a later step? Reasoning explains WHY
            these steps, in English only, without answering the request
            itself? Then emit.
        """;

    public async Task<PlanGenerationResult> GeneratePlanAsync(
        RunScope scope,
        GatheredState state,
        string userPrompt,
        CancellationToken ct = default)
    {
        // Runtime path uses the generator model, same tier as the catalogue
        // generator. The plan is short but grounding args in observed state
        // benefits from a strong instruction-follower.
        var chat = await llm.ChatAsync(LlmTier.Generator, "plan", ct);

        var validCalls = scope.Functions
            .Where(f => f.Function.Kind == FunctionKind.Action)
            .Select(f => f.QualifiedName)
            .ToHashSet(StringComparer.Ordinal);
        // Empty catalogue is an actionable failure: no functions → no plan
        // is possible. Surface a clean exception so the caller returns a
        // validation error rather than making a pointless LLM round-trip.
        if (validCalls.Count == 0)
        {
            throw new InvalidOperationException(scope.Kind == RunScopeKind.Workspace
                ? "None of the signatures in this workspace has an ACTION function. Generate their catalogues first."
                : "Signature has no ACTION functions. Generate a catalogue first, " +
                  "or add at least one action function by hand before running.");
        }

        var payload = BuildPayload(scope, state);

        var userMsg =
            $"Compose a plan that fulfils this prompt.\n\n" +
            $"User prompt:\n{userPrompt.Trim()}\n\n" +
            $"Context:\n{payload}";

        var completion = await chat.CompleteChatSafeAsync(
            new List<ChatMessage>
            {
                new SystemChatMessage(scope.Kind == RunScopeKind.Workspace ? SystemPrompt + WorkspaceRules : SystemPrompt),
                new UserChatMessage(userMsg),
            },
            new ChatCompletionOptions
            {
                ResponseFormat = ChatResponseFormat.CreateJsonObjectFormat(),
            },
            ct);

        var raw = LlmComponentAnalyzer.StripCodeFences(completion.TextOr("{}"));
        var tokens = completion.Tokens;

        Plan plan;
        try
        {
            plan = ParseAndValidate(raw, validCalls);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Plan generator returned non-JSON content. First 200 chars: " +
                $"{raw[..Math.Min(200, raw.Length)]}", ex);
        }

        // The reasoning is shown to the author as is: English only (rule 10).
        // Models still slip into the request's language now and then, so a
        // non-English reasoning gets one short rewrite.
        if (!IsEnglishOnly(plan.Reasoning))
        {
            var rewrite = await chat.CompleteChatSafeAsync(
                new List<ChatMessage>
                {
                    new SystemChatMessage(EnglishRewritePrompt),
                    new UserChatMessage(plan.Reasoning!.Trim()),
                },
                new ChatCompletionOptions(),
                ct);
            tokens += rewrite.Tokens;
            var english = rewrite.TextOr("").Trim();
            if (english.Length > 0) plan = plan with { Reasoning = english };
        }

        return new PlanGenerationResult(plan, tokens);
    }

    private const string EnglishRewritePrompt = """
        Rewrite the text you are given in plain English, keeping its meaning
        and length. Every word must be English: translate names and labels
        from other languages too (a field «ناحیه» becomes "the Region field").
        Reply with the rewritten text only.
        """;

    /// <summary>
    /// True when every letter is Latin (null and empty count as English).
    /// Digits, punctuation and symbols are fine; a Persian or any other
    /// non-Latin letter is not.
    /// </summary>
    internal static bool IsEnglishOnly(string? text)
        => string.IsNullOrEmpty(text) || text.All(c => !char.IsLetter(c) || c < '\u0250');

    private static readonly JsonSerializerOptions PayloadJson = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// The context the planner reads. A signature run keeps the shape it has
    /// always had (signature, state, flat actions). A workspace run gets the
    /// workspace tree instead: each workspace with its name and description,
    /// the signatures in it with their descriptions and actions.
    /// </summary>
    internal static string BuildPayload(RunScope scope, GatheredState state)
    {
        var stateElem = TryParse(state.StateJson) ?? JsonDocument.Parse("{}").RootElement;
        if (scope.Kind == RunScopeKind.Signature)
        {
            var root = scope.RootSignature!;
            return JsonSerializer.Serialize(new
            {
                signature = new
                {
                    name = root.Name,
                    type = root.Type,
                    humanDescription = root.HumanDescription,
                },
                state = stateElem,
                actions = scope.Functions.Where(f => f.Function.Kind == FunctionKind.Action).Select(ActionView).ToList(),
            }, PayloadJson);
        }

        var inTree = scope.Workspaces.Select(w => w.Id).ToHashSet();
        var nameById = scope.Signatures.ToDictionary(s => s.Signature.Id, s => s.Signature.Name);
        object SignatureView(ScopedSignature s) => new
        {
            name = s.Signature.Name,
            @namespace = s.Namespace,
            description = string.IsNullOrWhiteSpace(s.Signature.HumanDescription) ? null : s.Signature.HumanDescription,
            usedBy = s.UsedBy.Count == 0 ? null : s.UsedBy.Select(id => nameById.GetValueOrDefault(id, "?")).ToList(),
            actions = scope.Functions
                .Where(f => f.Owner == s && f.Function.Kind == FunctionKind.Action)
                .Select(ActionView).ToList(),
        };
        object WorkspaceView(ScopeWorkspace w) => new
        {
            name = w.Name,
            description = string.IsNullOrWhiteSpace(w.Description) ? null : w.Description,
            signatures = scope.Signatures.Where(s => s.WorkspaceId == w.Id).Select(SignatureView).ToList(),
            workspaces = scope.Workspaces.Where(c => c.ParentId == w.Id).Select(WorkspaceView).ToList(),
        };
        var top = scope.Workspaces.FirstOrDefault(w => w.Id == scope.TargetId);
        // Dependencies that live outside the workspace (or nowhere) still
        // belong to the run: list them on their own, with who uses them.
        var outside = scope.Signatures
            .Where(s => s.WorkspaceId is not { } id || !inTree.Contains(id))
            .Select(SignatureView).ToList();
        return JsonSerializer.Serialize(new
        {
            workspace = top is null ? null : WorkspaceView(top),
            embeddedComponents = outside.Count == 0 ? null : outside,
            state = stateElem,
        }, PayloadJson);
    }

    private static object ActionView(ScopedFunction f) => new
    {
        name = f.QualifiedName,
        description = f.Function.Description,
        preconditions = string.IsNullOrWhiteSpace(f.Function.Preconditions) ? null : f.Function.Preconditions,
        parameters = TryParse(f.Function.ParametersJsonSchema),
    };

    private const string WorkspaceRules = """


        ── WORKSPACE RUNS ──
        This run targets a WORKSPACE: a part of one app made of several
        sections. Instead of a flat `actions` list, the context has a
        `workspace` tree. Each workspace has a name and a description, the
        signatures in it (one per component or section, each with its own
        description and `actions`) and its child workspaces. `embeddedComponents`,
        when present, are components the signatures use; their actions are
        callable too.
          • Every action name is qualified: `Namespace.Function`, exactly as
            listed. Never call a bare function name.
          • State keys use the same qualified names.
          • Only the sections relevant to the request are included. A section
            that is not on screen right now usually shows empty state or
            `__mz_error`; that does not mean it is broken. When the request
            needs a section that is not on screen and an action opens it (a
            navigation action), call that action first, then the section's
            actions.
          • Never invent indexes or values for a section whose state you could
            not read. If an argument can only come from such a state and no
            description or the prompt gives it, return an empty plan and say
            which section must be opened first.
        """;

    /// <summary>
    /// Validate the LLM output shape and cross-check that every step's
    /// `call` is present in the catalogue we handed it. Type/enum
    /// validation against parameters schema is deferred to the interpreter
    /// — doing it here would duplicate the runtime check and require a
    /// JSON-Schema library on the app-server side.
    /// </summary>
    private static Plan ParseAndValidate(string raw, IReadOnlySet<string> validCalls)
    {
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException(
                "Plan generator returned a JSON value that isn't an object.");

        string? reasoning = null;
        if (root.TryGetProperty("reasoning", out var r) && r.ValueKind == JsonValueKind.String)
            reasoning = r.GetString();

        if (!root.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException(
                "Plan generator returned JSON without the required `steps` array.");

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var parsed = new List<PlanStep>();

        var stepIndex = 0;
        foreach (var step in steps.EnumerateArray())
        {
            stepIndex++;
            if (step.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException($"Step #{stepIndex} is not a JSON object.");

            var id = step.TryGetProperty("id", out var idElem) && idElem.ValueKind == JsonValueKind.String
                ? idElem.GetString() : null;
            var call = step.TryGetProperty("call", out var callElem) && callElem.ValueKind == JsonValueKind.String
                ? callElem.GetString() : null;

            // Auto-generate a step id when the LLM forgot — better than
            // failing the whole plan for a cosmetic omission. Uniqueness is
            // still enforced against IDs the LLM did emit.
            if (string.IsNullOrWhiteSpace(id)) id = $"s{stepIndex}";
            if (!seenIds.Add(id!))
                throw new InvalidOperationException(
                    $"Duplicate step id '{id}'. Step ids must be unique within a plan.");

            if (string.IsNullOrWhiteSpace(call))
                throw new InvalidOperationException($"Step '{id}' is missing `call`.");
            if (!validCalls.Contains(call!))
                throw new InvalidOperationException(
                    $"Step '{id}' references unknown function '{call}'. " +
                    $"Valid actions: {string.Join(", ", validCalls.OrderBy(s => s, StringComparer.Ordinal))}");

            // args is optional (some functions take none). Serialize back to
            // raw JSON so the interpreter can pass it verbatim into the
            // harness's plan literal without an extra round-trip.
            string argsJson = "{}";
            if (step.TryGetProperty("args", out var argsElem))
            {
                if (argsElem.ValueKind != JsonValueKind.Object && argsElem.ValueKind != JsonValueKind.Null)
                    throw new InvalidOperationException(
                        $"Step '{id}' has non-object `args`. Expected a JSON object matching the function's parameters schema.");
                if (argsElem.ValueKind == JsonValueKind.Object) argsJson = argsElem.GetRawText();
            }

            parsed.Add(new PlanStep(Id: id!, Call: call!, ArgsJson: argsJson));
        }

        return new Plan(Reasoning: reasoning, Steps: parsed);
    }

    private static JsonElement? TryParse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }
}
