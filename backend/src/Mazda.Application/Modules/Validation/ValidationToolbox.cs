using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Mazda.Application.Common;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Common.Tracing;
using Mazda.Application.Modules.AutoLearn;
using Mazda.Application.Modules.Generations;
using Mazda.Application.Modules.Signatures;
using Mazda.Domain.Common;
using Mazda.Domain.Modules.Signatures;
using Mazda.Domain.Modules.Validation;

namespace Mazda.Application.Modules.Validation;

/// <summary>Lines on a validation run's live feed: <c>__MZ_VAL__ {json}</c>.</summary>
public static class ValidationFeed
{
    public const string Prefix = "__MZ_VAL__ ";

    public static void Write(IExecutionRegistry feed, Guid runId, string type, object data)
    {
        var node = JsonSerializer.SerializeToNode(data, Json) as JsonObject ?? new JsonObject();
        node["type"] = type;
        node["at"] = DateTime.UtcNow.ToString("O");
        feed.Append(runId, Prefix + node.ToJsonString());
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
}

/// <summary>
/// The tools the validation agent gets for one function, served from the same
/// MCP endpoint as auto-learn (the bridge only knows that one). The browser
/// tools are auto-learn's, without sections or recording: they set up the
/// function's precondition and look at what it did. On top of them:
/// <c>run_function</c> runs any catalogue function through the test harness,
/// <c>update_body</c> changes the body of the function under test, and
/// <c>report</c> gives the verdict, which Mazda accepts only when the runs
/// back it up.
/// </summary>
public sealed class ValidationToolbox(
    ValidationLive live,
    IExecutionRegistry feed,
    IFunctionTester tester,
    ICatalogueLint lint,
    IServiceScopeFactory scopes)
{
    /// <summary>Passing runs of the final body before "works" or "fixed" is accepted.</summary>
    public const int RequiredPasses = 2;
    private const int ReturnedCap = 3_000;
    private const int FailureCap = 5_000;
    private const int LogCap = 1_500;

    /// <summary>The browser tools taken from auto-learn as they are.</summary>
    private static readonly HashSet<string> BrowserTools = new(StringComparer.Ordinal)
    {
        "snapshot", "click", "hover", "type", "press", "select", "drag", "act", "screenshot", "scroll", "navigate", "back", "wait",
    };

    private static JsonObject Str(string description) => new() { ["type"] = "string", ["description"] = description };

    private static JsonObject Schema(JsonObject props, params string[] required) => new()
    {
        ["type"] = "object",
        ["properties"] = props,
        ["required"] = new JsonArray(required.Select(r => (JsonNode?)r).ToArray()),
        ["additionalProperties"] = false,
    };

    private static JsonObject Tool(string name, string description, JsonObject schema) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = schema,
    };

    /// <summary>The MCP <c>tools/list</c> entries.</summary>
    public static JsonArray Tools()
    {
        var tools = new JsonArray();
        foreach (var t in AutoLearnToolbox.Tools().OfType<JsonObject>())
        {
            var name = t["name"]?.GetValue<string>();
            if (name is null || !BrowserTools.Contains(name)) continue;
            var copy = (JsonObject)t.DeepClone();
            if (name == "act")
                copy["description"] = "Run several browser actions in order in one call, when you already have every ref they need " +
                                      "(fill a form and press its button). Stops at the first that fails. Returns one line per step and what changed on the page.";
            tools.Add(copy);
        }
        tools.Add(Tool("run_function", "Run one catalogue function on the page, exactly as Mazda runs it at runtime. Use it for the function " +
                                       "under test, or for another function to set up the page first. Returns whether it threw, what it " +
                                       "returned (state functions), and what changed on the page.",
            Schema(new JsonObject
            {
                ["name"] = Str("The function's name, as listed in the catalogue."),
                ["args"] = new JsonObject { ["type"] = "object", ["description"] = "Its arguments, matching its parameter schema. {} when it takes none." },
            }, "name")));
        tools.Add(Tool("update_body", "Replace the body of the function under test (only that one) and save it. The passing runs start " +
                                      "again from zero: run it again afterwards.",
            Schema(new JsonObject
            {
                ["body"] = Str("The complete new body: statements only, no function wrapper, no imports."),
                ["explanation"] = Str("One or two sentences: what was wrong and what the change does."),
            }, "body", "explanation")));
        tools.Add(Tool("report", "Give the verdict for the function under test. Your turn ends after this. works and fixed are accepted only " +
                                 $"after {RequiredPasses} passing runs in a row of the current body (with different arguments when it takes any).",
            Schema(new JsonObject
            {
                ["verdict"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray("works", "fixed", "broken", "skipped"),
                    ["description"] = "works: it did its job unchanged. fixed: it does after your change. broken: you could not make it work. " +
                                      "skipped: it cannot be tested here (say why).",
                },
                ["summary"] = Str("What you ran and what you saw on the page."),
                ["problem"] = Str("broken / skipped: what is wrong, or why it cannot be tested. fixed: what was wrong."),
            }, "verdict", "summary")));
        return tools;
    }

    /// <summary>Runs one <c>tools/call</c>. Never throws for the model's mistakes: they come back as error replies.</summary>
    public async Task<ToolReply> CallAsync(Guid runId, string? bearer, string name, JsonObject? args, CancellationToken ct = default)
    {
        var auth = live.Authorize(runId, bearer);
        if (auth is null) return new ToolReply("This turn is over. Stop now.", true);
        var (run, call) = auth.Value;
        if (call.IsOver) return new ToolReply("This turn is over. Stop now.", true);
        Interlocked.Increment(ref call.ToolCalls);
        args ??= new JsonObject();
        // The turn's token too: when the turn ends (reported, out of time, stopped), a tool still running stops.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, run.Cts.Token, call.TurnCts.Token);
        try
        {
            return name switch
            {
                "run_function" => await RunFunctionAsync(run, call, args, linked.Token),
                "update_body" => await UpdateBodyAsync(run, call, args, linked.Token),
                "report" => await ReportAsync(run, call, args, linked.Token),
                "act" => await ActAsync(run, call, args, linked.Token),
                _ when BrowserTools.Contains(name) && AutoLearnToolbox.ToCommand(name, args) is { } cmd
                    => await BrowserAsync(run, call, name, args, cmd, linked.Token),
                _ => new ToolReply($"Unknown tool {name}.", true),
            };
        }
        catch (ObjectDisposedException) { return new ToolReply("This turn is over. Stop now.", true); }
        catch (OperationCanceledException) when (call.TurnCts.IsCancellationRequested && !ct.IsCancellationRequested)
        { return new ToolReply("This turn is over. Stop now.", true); }
    }

    // ── run_function ─────────────────────────────────────────────────

    private async Task<ToolReply> RunFunctionAsync(LiveValidation run, LiveValidationCall call, JsonObject args, CancellationToken ct)
    {
        var name = Text(args["name"]);
        if (name is null) return new ToolReply("run_function needs the function's name.", true);
        var argsNode = args["args"] switch
        {
            JsonObject o => o,
            JsonValue v when v.TryGetValue<string>(out var s) && TryParseObject(s) is { } parsed => parsed,
            null => new JsonObject(),
            _ => null,
        };
        if (argsNode is null) return new ToolReply("args must be an object, like {\"index\": 0}.", true);
        var argsJson = argsNode.ToJsonString();

        // The gate first: update_body changes the body under it, and the body read below is the one that runs,
        // so a pass is only ever counted for the body CurrentBody names.
        await call.Gate.WaitAsync(ct);
        try
        {
            if (call.IsOver) return new ToolReply("This turn is over. Stop now.", true);
            return await RunFunctionLockedAsync(run, call, name, argsNode, argsJson, ct);
        }
        finally { call.Gate.Release(); }
    }

    private async Task<ToolReply> RunFunctionLockedAsync(LiveValidation run, LiveValidationCall call, string name, JsonObject argsNode, string argsJson, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var sig = await sp.GetRequiredService<ISignatureRepository>().FindByIdAsync(run.SignatureId, run.OwnerId, ct);
        if (sig is null) return new ToolReply("The signature no longer exists. Stop now.", true);
        var fn = sig.Functions.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal));
        if (fn is null)
            return new ToolReply($"No function named {name}. The catalogue has: {string.Join(", ", sig.Functions.OrderBy(f => f.Order).Select(f => f.Name))}.", true);
        if (FunctionArgs.Validate(fn.ParametersJsonSchema, argsJson) is { } argError)
            return new ToolReply($"{fn.Name} was not run: {argError}", true);
        IReadOnlyList<Signature>? deps = null;
        if (sig.DependencyIds.Count > 0)
            deps = (await sp.GetRequiredService<IEffectiveSignatureResolver>().ResolveAsync(sig.Id, run.OwnerId, ct))?
                .Where(s => s.Id != sig.Id).ToList();
        if (run.Target is not { } target) return new ToolReply("The browser connection is gone. Stop now.", true);
        var (driver, restarted, driverError) = await run.EnsureDriverAsync(ct);
        if (driver is null) return Lost(run, driverError);
        if (restarted) Write(run, "reconnected", new { message = "The connection to the browser tab was lost; Mazda reconnected." });

        var underTest = fn.Id == call.FunctionId;
        {
            var before = call.Last;
            // The harness drives the same tab: it must be in front, or Chrome draws nothing and its waits crawl.
            // A page that does not answer would only make the run fail slowly, and wrongly blame the function.
            var front = await LiveValidation.FrontAsync(driver, ct);
            if (!front.Ok)
            {
                call.TabProblem ??= front.Error ?? "The tab did not answer.";
                Write(run, "function-run", new { function = fn.Name, args = Clip(argsJson, 300), ok = false, underTest = false, error = Clip(front.Error ?? "The tab did not answer.", 300) });
                return new ToolReply($"{fn.Name} was not run: {front.Error ?? "the tab did not answer."} This is not the function's fault. Stop now.", true);
            }
            FunctionTestOutcome outcome;
            if (run.Trace is { } trace) TraceContext.Attach(trace);
            try
            {
                using (TraceContext.Span($"run {fn.Name} {Clip(argsJson, 80)}"))
                    outcome = await tester.TestAsync(sig, deps, fn.Name, argsJson, target, ct);
            }
            catch (HarnessException ex)
            {
                if (underTest) { Interlocked.Increment(ref call.Runs); call.LastRunPassed = false; call.PassingArgs.Clear(); }
                Write(run, "function-run", new { function = fn.Name, args = Clip(argsJson, 300), ok = false, underTest, error = Clip(ex.Message, 300) });
                return new ToolReply($"{fn.Name} could not be run at all: {Clip(ExceptionMessage.Describe(ex), 2_000)}", true);
            }

            var after = await driver.SendAsync(new DriverCommand("observe"), ct);
            if (after.Snapshot is { } page) call.Last = page;
            if (underTest)
            {
                Interlocked.Increment(ref call.Runs);
                call.LastRunPassed = outcome.Ok;
                // Passing runs must follow one another: a body that fails for some valid arguments does not work.
                if (outcome.Ok) call.PassingArgs.Add(Canonical(argsNode));
                else call.PassingArgs.Clear();
            }
            Write(run, "function-run", new
            {
                function = fn.Name, args = Clip(argsJson, 300), ok = outcome.Ok, underTest, ms = outcome.DurationMs,
                error = outcome.Ok ? null : Clip(outcome.ErrorMessage ?? "", 300),
                returned = outcome.ReturnedJson is null ? null : Clip(outcome.ReturnedJson, 300),
                passes = underTest ? call.PassingArgs.Count : (int?)null,
            });
            return new ToolReply(RunText(fn, argsJson, outcome, before, after.Snapshot, underTest ? call : null), !outcome.Ok);
        }
    }

    /// <summary>A function run as the agent reads it; auto-learn's use_function answers the same way.</summary>
    internal static string RunText(SignatureFunction fn, string argsJson, FunctionTestOutcome o, PageSnapshot? before, PageSnapshot? after,
        LiveValidationCall? call, string? displayName = null)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(displayName ?? fn.Name).Append('(').Append(Clip(argsJson, 300)).Append(')');
        if (o.Ok) sb.Append(": ran without error in ").Append(o.DurationMs).AppendLine(" ms.");
        else
        {
            sb.Append(": threw after ").Append(o.DurationMs).AppendLine(" ms.");
            sb.Append("Error: ").AppendLine(Clip(o.ErrorMessage ?? "(no message)", 2_000));
            if (o.ForensicsJson is { } forensics)
                sb.AppendLine().AppendLine("The page when it threw:").AppendLine(Clip(ForensicsFormatter.Report(forensics), FailureCap));
            if (!string.IsNullOrWhiteSpace(o.LogTail))
                sb.AppendLine().AppendLine("Runner log (end):").AppendLine(Tail(o.LogTail, LogCap));
        }
        if (fn.Kind == FunctionKind.State)
            sb.AppendLine().Append("Returned: ").AppendLine(o.ReturnedJson is null ? "nothing (null)" : Clip(o.ReturnedJson, ReturnedCap));
        if (call is not null)
        {
            var distinct = call.PassingArgs.Distinct(StringComparer.Ordinal).Count();
            sb.AppendLine().Append("Passing runs of the current body: ").Append(call.PassingArgs.Count)
              .Append(call.TakesArgs ? $" ({distinct} different argument set(s))" : "").AppendLine(".");
        }
        if (after is not null)
            sb.AppendLine().AppendLine("The page now:").AppendLine(SnapshotText.AfterAction(after, before));
        return sb.ToString().TrimEnd();
    }

    // ── update_body ──────────────────────────────────────────────────

    private async Task<ToolReply> UpdateBodyAsync(LiveValidation run, LiveValidationCall call, JsonObject args, CancellationToken ct)
    {
        var raw = args["body"] is JsonValue bv && bv.TryGetValue<string>(out var b) ? b : null;
        if (string.IsNullOrWhiteSpace(raw)) return new ToolReply("update_body needs the complete new body.", true);
        var body = FunctionBodyRules.StripFunctionWrapper(raw).Trim('\r', '\n');
        var explanation = Text(args["explanation"]) ?? "";

        await call.Gate.WaitAsync(ct);
        try
        {
            if (call.IsOver) return new ToolReply("This turn is over. Stop now.", true);
            if (LiveValidationCall.SameBody(body, call.CurrentBody))
                return new ToolReply("That is the body already saved; nothing changed.", true);

            using var scope = scopes.CreateScope();
            var sp = scope.ServiceProvider;
            var sig = await sp.GetRequiredService<ISignatureRepository>().FindByIdAsync(run.SignatureId, run.OwnerId, ct);
            var fn = sig?.Functions.FirstOrDefault(f => f.Id == call.FunctionId);
            if (sig is null || fn is null) return new ToolReply("The function no longer exists. Stop now.", true);
            if (lint.Issues(fn, body) is { Count: > 0 } issues)
                return new ToolReply("Not saved: it breaks the body rules.\n- " + string.Join("\n- ", issues.Take(5)), true);

            var history = sp.GetRequiredService<IFunctionBodyHistory>();
            var wasChanged = call.Changed;
            var backToOriginal = LiveValidationCall.SameBody(body, call.OriginalBody);
            if (!wasChanged && !backToOriginal)
                await history.AddRevisionAsync(new FunctionBodyRevision(fn.Id, sig.Id, run.RunId, call.OriginalBody,
                    Clip("Validation: " + explanation, 2_000)), ct);
            else if (wasChanged && backToOriginal
                     && await history.LatestRevisionAsync(fn.Id, run.RunId, ct) is { } rev && LiveValidationCall.SameBody(rev.Body, call.OriginalBody))
                await history.RemoveRevisionAsync(rev, ct);
            fn.UpdateBody(body);
            await sp.GetRequiredService<IUnitOfWork>().SaveChangesAsync(ct);

            call.CurrentBody = body;
            call.PassingArgs.Clear();
            call.LastRunPassed = null;
            Write(run, "body-updated", new { function = fn.Name, explanation = Clip(explanation, 500), original = backToOriginal });
            return new ToolReply(backToOriginal
                ? "Saved: the body is back to how it was before this check. The passing runs start again from zero."
                : $"Saved. The passing runs start again from zero: run {fn.Name} again, {RequiredPasses} times" +
                  (call.TakesArgs ? " with different arguments" : "") + ", and check the page each time.");
        }
        finally { call.Gate.Release(); }
    }

    // ── report ───────────────────────────────────────────────────────

    private async Task<ToolReply> ReportAsync(LiveValidation run, LiveValidationCall call, JsonObject args, CancellationToken ct)
    {
        // Under the gate: a run still going could change what the verdict rests on.
        await call.Gate.WaitAsync(ct);
        try
        {
            if (call.IsOver) return new ToolReply("This turn is over. Stop now.", true);
            return Report(run, call, args);
        }
        finally { call.Gate.Release(); }
    }

    private ToolReply Report(LiveValidation run, LiveValidationCall call, JsonObject args)
    {
        var verdict = Text(args["verdict"])?.ToLowerInvariant();
        var summary = Text(args["summary"]);
        var problem = Text(args["problem"]);
        if (summary is null) return new ToolReply("report needs a summary of what you ran and saw.", true);

        FunctionVerdict final;
        switch (verdict)
        {
            case "works" or "fixed":
                if (PassProblem(call) is { } missing) return new ToolReply(missing, true);
                final = call.Changed ? FunctionVerdict.Fixed : FunctionVerdict.Works;
                break;
            case "broken":
                final = FunctionVerdict.Broken;
                problem ??= summary;
                break;
            case "skipped":
                if (problem is null) return new ToolReply("skipped needs the problem: why the function cannot be tested here.", true);
                final = FunctionVerdict.Skipped;
                break;
            default:
                return new ToolReply("verdict must be works, fixed, broken or skipped.", true);
        }

        call.Report = new ValidationReport(final, summary, problem);
        call.Finished.TrySetResult(true);
        Write(run, "report", new { function = call.FunctionName, verdict = final.ToString(), summary = Clip(summary, 500) });
        var tail = final is FunctionVerdict.Broken or FunctionVerdict.Skipped && call.Changed
            ? " Mazda puts the body back to how it was."
            : "";
        return new ToolReply($"Saved: {call.FunctionName} is {final.ToString().ToLowerInvariant()}.{tail} Your turn is over: do not call any more tools.");
    }

    /// <summary>Why "works"/"fixed" cannot be accepted yet, or null.</summary>
    public static string? PassProblem(LiveValidationCall call)
    {
        if (call.LastRunPassed != true)
            return call.LastRunPassed is null
                ? $"Run {call.FunctionName} first: a verdict of works or fixed needs {RequiredPasses} passing runs of the current body."
                : $"The last run of {call.FunctionName} threw. Fix it, or report broken.";
        if (call.PassingArgs.Count < RequiredPasses)
            return $"Only {call.PassingArgs.Count} passing run(s) of the current body. Run it again" +
                   (call.TakesArgs ? " with other arguments" : "") + $" ({RequiredPasses} needed), and check the page each time.";
        if (call.TakesArgs && call.PassingArgs.Distinct(StringComparer.Ordinal).Count() < 2)
            return $"Every passing run used the same arguments. Run {call.FunctionName} again with other valid arguments, " +
                   "to show it follows them and is not tied to one value.";
        return null;
    }

    // ── Browser tools ────────────────────────────────────────────────

    private async Task<ToolReply> BrowserAsync(LiveValidation run, LiveValidationCall call, string name, JsonObject args, DriverCommand cmd, CancellationToken ct)
    {
        await call.Gate.WaitAsync(ct);
        try
        {
            if (call.IsOver) return new ToolReply("This turn is over. Stop now.", true);
            var (stop, result, before) = await StepAsync(run, call, cmd, ct);
            Write(run, "tool", new { tool = name, args = Clip(args.ToJsonString(), 200), ok = stop is null && result is { Ok: true }, detail = Clip(stop?.Text ?? result?.Error ?? "", 200) });
            if (stop is not null) return stop;
            var r = result!;
            if (cmd.Op == "screenshot")
                return r.Ok && r.Image is not null
                    ? new ToolReply("Screenshot. The refs from the latest snapshot still apply.", Image: r.Image)
                    : new ToolReply(r.Error ?? "The screenshot failed.", true);
            if (!r.Ok || r.Snapshot is null)
            {
                var error = r.Error ?? "The action failed.";
                return new ToolReply(r.Snapshot is null ? error : error + "\n\n" + SnapshotText.AfterAction(r.Snapshot, before), true);
            }
            if (cmd.Op == "observe") return new ToolReply(SnapshotText.ForAgent(r.Snapshot, null, r.Note));
            return new ToolReply(SnapshotText.AfterAction(r.Snapshot, before, r.Note, r.Drawn, r.Image is not null), Image: r.Image);
        }
        finally { call.Gate.Release(); }
    }

    private const int MaxActSteps = AutoLearnToolbox.MaxActSteps;
    private static readonly HashSet<string> ActActions = new(StringComparer.Ordinal) { "click", "hover", "type", "press", "select", "drag", "scroll" };

    private async Task<ToolReply> ActAsync(LiveValidation run, LiveValidationCall call, JsonObject args, CancellationToken ct)
    {
        var steps = (args["steps"] as JsonArray)?.OfType<JsonObject>().ToList();
        if (steps is null || steps.Count == 0) return new ToolReply("act needs steps: a list like [{\"action\":\"click\",\"ref\":\"e4\"}].", true);
        if (steps.Count > MaxActSteps) return new ToolReply($"act runs at most {MaxActSteps} steps at a time.", true);

        await call.Gate.WaitAsync(ct);
        try
        {
            if (call.IsOver) return new ToolReply("This turn is over. Stop now.", true);
            var first = call.Last;
            var lines = new List<string>();
            var failed = false;
            for (var i = 0; i < steps.Count && !failed; i++)
            {
                var action = Text(steps[i]["action"]);
                var cmd = action is not null && ActActions.Contains(action) ? AutoLearnToolbox.ToCommand(action, steps[i]) : null;
                if (cmd is null) { lines.Add($"{i + 1}. {action ?? "(no action)"}: act runs only {string.Join(", ", ActActions)}."); failed = true; break; }
                var (stop, result, _) = await StepAsync(run, call, cmd, ct);
                if (stop is not null) { lines.Add($"{i + 1}. {action}: not run. {stop.Text}"); failed = true; }
                else if (result is { Ok: false } r) { lines.Add($"{i + 1}. {action}: failed. {r.Error ?? "The action failed."}"); failed = true; }
                else lines.Add($"{i + 1}. {action}: done.");
            }
            if (failed && lines.Count < steps.Count) lines.Add($"The other {steps.Count - lines.Count} step(s) were not run.");
            Write(run, "tool", new { tool = "act", args = $"{steps.Count} step(s)", ok = !failed, detail = Clip(lines.LastOrDefault() ?? "", 200) });
            var text = string.Join("\n", lines);
            if (call.Last is { } after && !ReferenceEquals(after, first)) text += "\n\n" + SnapshotText.AfterAction(after, first);
            return new ToolReply(text, failed);
        }
        finally { call.Gate.Release(); }
    }

    /// <summary>
    /// One browser command with the origin and ref checks. The caller holds the gate.
    /// When the driver died, a new one is started and the command is not run: its refs
    /// belonged to the old one, so the agent gets the page as it is now instead.
    /// </summary>
    private async Task<(ToolReply? Stop, DriverResult? Result, PageSnapshot? Before)> StepAsync(
        LiveValidation run, LiveValidationCall call, DriverCommand cmd, CancellationToken ct)
    {
        var before = call.Last;
        if (DriverSafety.Check(cmd, before, run.AllowedOrigins) is { } refusal) return (new ToolReply(refusal, true), null, before);
        var (driver, restarted, driverError) = await run.EnsureDriverAsync(ct);
        if (driver is null) return (Lost(run, driverError), null, before);
        if (restarted)
        {
            Write(run, "reconnected", new { message = "The connection to the browser tab was lost; Mazda reconnected." });
            var look = await driver.SendAsync(new DriverCommand("observe"), ct);
            if (look.Snapshot is not { } now)
                return (new ToolReply("The connection to the browser tab was lost. Mazda reconnected but could not read the page: " + (look.Error ?? "no answer") + " Stop now.", true), null, before);
            call.Last = now;
            return (new ToolReply(
                $"Not run: the connection to the browser tab was lost (the last command got no answer), and Mazda reconnected. The refs from before are gone; use the ones below.\n\n{SnapshotText.ForAgent(now, null, null)}",
                true), null, before);
        }
        var result = await driver.SendAsync(cmd, ct);
        if (cmd.Op != "screenshot" && result.Snapshot is { } page) call.Last = page;
        return (null, result, before);
    }

    // ── Helpers ──────────────────────────────────────────────────────

    private void Write(LiveValidation run, string type, object data) => ValidationFeed.Write(feed, run.RunId, type, data);

    /// <summary>The tab cannot be reached any more: said in the feed, and to the agent.</summary>
    private ToolReply Lost(LiveValidation run, string? error)
    {
        var why = error ?? "The connection to the browser tab is gone.";
        if (run.Call is { } call) call.TabProblem ??= why;
        Write(run, "connection-lost", new { message = why });
        return new ToolReply(why + " This is not the function's fault. Stop now.", true);
    }

    /// <summary>The arguments with object keys sorted, so the same values compare equal however they were written.</summary>
    public static string Canonical(JsonNode? node) => Sort(node)?.ToJsonString() ?? "null";

    private static JsonNode? Sort(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => new KeyValuePair<string, JsonNode?>(p.Key, Sort(p.Value)))),
        JsonArray a => new JsonArray(a.Select(Sort).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };

    private static JsonObject? TryParseObject(string s)
    {
        try { return JsonNode.Parse(s) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static string Clip(string s, int max) => SnapshotText.Clip(s, max);

    private static string Tail(string s, int max) => s.Length <= max ? s : "…" + s[^max..];
}
