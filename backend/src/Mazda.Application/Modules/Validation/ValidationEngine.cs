using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Common.Tracing;
using Mazda.Application.Common.Usage;
using Mazda.Application.Modules.AutoLearn;
using Mazda.Application.Modules.Cdp;
using Mazda.Application.Modules.Settings;
using Mazda.Application.Modules.Signatures;
using Mazda.Domain.Common;
using Mazda.Domain.Modules.Signatures;
using Mazda.Domain.Modules.Validation;

namespace Mazda.Application.Modules.Validation;

/// <summary>
/// Runs one validation run in the background: one short agent call per
/// function, state functions first. In each call the agent sets up what the
/// function needs, runs it on the page, checks what it did, fixes the body when
/// it did not do its job, and reports. A body the agent changed is kept only
/// when the verdict is "fixed", which <see cref="ValidationToolbox"/> accepts
/// only after the new body passed twice; anything else puts the old body back.
/// </summary>
public sealed class ValidationEngine(
    IValidationRepository runs,
    IUserSettingsRepository userSettings,
    ICdpClient cdp,
    IBrowserDriverHost drivers,
    IBrowserAgent agent,
    ValidationLive live,
    IExecutionRegistry feed,
    IServiceScopeFactory scopes,
    IUnitOfWork uow,
    ILlmSettingsStore llmSettings,
    SubscriptionUsageMonitor usageMonitor,
    ITraceStore traces,
    ILlmUsageQueries usage)
{
    /// <summary>The time one function may take, setup and fixes included.</summary>
    public static readonly TimeSpan PerFunction = TimeSpan.FromMinutes(8);
    /// <summary>After <c>report</c>, how long the agent may take to end by itself before it is stopped.</summary>
    private static readonly TimeSpan AfterReportGrace = TimeSpan.FromSeconds(10);
    /// <summary>How long a revert waits for a tool call still in flight.</summary>
    private static readonly TimeSpan GateWait = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan FeedRetention = TimeSpan.FromMinutes(10);
    public const int MaxTurnsPerFunction = 40;

    public const string AgentSystemPrompt = """
        You are validating one function of MAZDA's function catalogue on a real web app
        in a real browser tab. A catalogue function is a short Playwright body that
        MAZDA's runtime planner calls by name: an ACTION does something on the page
        (add, delete, set, open…), a STATE function reads the page and returns a value.
        Your job: find out whether this one function really does its job on the page,
        and fix its body when it does not. Your only tools are the mazda tools.

        The author has accepted responsibility for whatever runs here: the functions and
        the browser tools really use the app. Native confirm dialogs are accepted.

        How to validate:
        1. Read the function: its description says what it must do; its parameters and
           return schema are its contract with the planner.
        2. Get the page into a state where the function applies, if it is not already:
           use the browser tools, or run_function on another catalogue function (for
           example create a row before testing the function that deletes one).
        3. Run it with run_function and realistic arguments taken from what is on the
           page. Not throwing is NOT enough:
           - an action must have the effect its description promises: compare what
             changed on the page (run_function shows it; call snapshot or screenshot
             when you need more);
           - a state function's returned value must match what the page shows and its
             return schema (every item, the right fields, no made-up values, nothing
             missing).
        4. If it threw or did the wrong thing, find out why from the error, the page
           when it threw, and the page now. Then call update_body with a corrected body
           and run it again. Put the page back into the needed state first when the
           failed run changed it.
        5. A verdict of works or fixed needs two passing runs of the current body. When
           the function takes arguments, the two runs must use different valid
           arguments (another row, another option, another text), and both must have
           their own right effect. That shows it follows its arguments and does not
           only work once. A run of the current body that throws starts the count
           again from zero: the passing runs must come one after another.
        6. Call report. works: it did its job as it was. fixed: it does after your
           change. broken: you could not make it work (say what is wrong). skipped: it
           cannot be tested here, for example its precondition cannot be reached (say
           why). Then stop.

        Rules for changing a body:
        - Change only the body of the function under test. Never its name, parameters
          or return schema. If the only real fix needs a new parameter, report broken
          and say so.
        - Selectors come from the signature's elements list, byte for byte, or are
          Playwright accessibility locators (getByRole, getByLabel, getByText, …) that
          you have seen work on this page. Never invent a selector.
        - A body must work for every valid argument and every row, not just the ones
          you tested. Never write the value you happened to test with into the body.
        """ + "\n\n" + FunctionBodyRules.Text + """


        Guidelines:
        - Use clearly fake test data (e.g. "Mazda test 3") and prefer changing or
          deleting what you created over what was already there.
        - Refs like e12 are stable while the control stays on the page. Browser tools
          and run_function return what changed; call snapshot for the whole page.
        - If the page reaches a dead end (an error page, signed out), navigate to the
          app's start url; it often recovers. Do not sign out.
        - Keep it short: you have a few minutes for this function.
        """;

    /// <param name="page">The page as the last call left it; its refs work right away.</param>
    public static string AgentPrompt(ValidationRun run, Signature sig, SignatureFunction fn, IReadOnlyList<string> origins,
        PageSnapshot? page, IReadOnlyList<string> done)
    {
        var sb = new StringBuilder();
        sb.Append("App: ").AppendLine(run.StartUrl);
        sb.Append("The app's sites: ").AppendLine(origins.Count == 0 ? "the current site" : string.Join(", ", origins));
        sb.Append("Component (signature): ").Append(sig.Name);
        if (!string.IsNullOrWhiteSpace(sig.HumanDescription)) sb.Append(" — ").Append(sig.HumanDescription.Trim());
        sb.AppendLine().AppendLine();

        sb.Append("Validate this function: ").Append(fn.Name).Append(" (").Append(Kind(fn)).AppendLine(")");
        sb.Append("Description: ").AppendLine(string.IsNullOrWhiteSpace(fn.Description) ? "(none)" : fn.Description.Trim());
        if (!string.IsNullOrWhiteSpace(fn.Preconditions)) sb.Append("Preconditions: ").AppendLine(fn.Preconditions.Trim());
        sb.Append("Parameters (JSON Schema): ").AppendLine(Compact(fn.ParametersJsonSchema));
        sb.Append("Returns (JSON Schema): ").AppendLine(Compact(fn.ReturnsJsonSchema));
        sb.AppendLine("Body:").AppendLine("```ts").AppendLine(fn.Body.TrimEnd()).AppendLine("```").AppendLine();

        sb.AppendLine("The signature's elements (selector — what it is):");
        foreach (var e in sig.Elements.OrderBy(e => e.Order).Take(120))
        {
            sb.Append("- ").Append(e.ElementSelector).Append(" [").Append(e.Category.ToString().ToLowerInvariant())
              .Append(' ').Append(e.ElementType).Append("] — ").Append(SnapshotText.Clip(e.ElementDescription ?? "", 160));
            if (!string.IsNullOrWhiteSpace(e.ElementLogic)) sb.Append(" (").Append(SnapshotText.Clip(e.ElementLogic, 160)).Append(')');
            sb.AppendLine();
        }
        sb.AppendLine();

        var others = sig.Functions.Where(f => f.Id != fn.Id).OrderBy(f => f.Order).ToList();
        if (others.Count > 0)
        {
            sb.AppendLine("Other catalogue functions you may run with run_function (for setup or to read the page):");
            foreach (var f in others)
                sb.Append("- ").Append(f.Name).Append(" (").Append(Kind(f)).Append(") ").Append(Compact(f.ParametersJsonSchema))
                  .Append(" — ").AppendLine(SnapshotText.Clip(f.Description ?? "", 200));
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(run.Hint))
            sb.AppendLine("The author's note (they know the app; trust it):").AppendLine("<note>").AppendLine(run.Hint.Trim()).AppendLine("</note>").AppendLine();

        if (done.Count > 0)
        {
            sb.AppendLine("Functions validated earlier in this run:");
            foreach (var d in done.TakeLast(40)) sb.Append("- ").AppendLine(d);
            sb.AppendLine();
        }

        sb.AppendLine(page is null
            ? "Start with snapshot."
            : "The page now (these refs work right away):\n" + SnapshotText.ForAgent(page, null));
        return sb.ToString().TrimEnd();
    }

    private static string Kind(SignatureFunction f) => f.Kind == FunctionKind.State ? "state" : "action";

    private static string Compact(string json)
    {
        try { return JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement); }
        catch (JsonException) { return json; }
    }

    private sealed class AbortRun(string message) : Exception(message);

    private Guid _runId;
    private PageSnapshot? _last;

    public async Task RunAsync(Guid runId, Guid ownerId, LiveValidation liveRun)
    {
        _runId = runId;
        var ct = liveRun.Cts.Token;
        // Its own usage and trace scope: this runs after the request that started it.
        LlmUsageContext.Begin(ownerId, LlmUsageKinds.Validation, runId, "validate functions");
        var trace = TraceContext.Begin("validation", "validate functions");
        liveRun.Trace = trace;

        var run = await runs.FindAsync(runId, ownerId, CancellationToken.None);
        if (run is null) { live.End(runId); feed.Complete(runId, Done()); return; }
        var rows = (await runs.ListFunctionsAsync(runId, CancellationToken.None)).OrderBy(r => r.Ordinal).ToList();
        var origins = Recordings.RecordingMapper.ParseOrigins(run.AllowedOriginsJson);
        trace.Label = $"validate {rows.Count} function(s)";
        if (LlmUsageContext.Current is { } usageScope) usageScope.SubjectLabel = trace.Label;

        var final = ValidationStatus.Completed;
        string? error = null;
        var done = new List<string>();
        var root = trace.Span("validate functions");
        try
        {
            Write("run-started", new { functions = rows.Select(r => new { id = r.Id, name = r.Name, kind = r.Kind }) });
            var (target, targetError) = await CdpTargetResolver.ResolveValidatedAsync(userSettings, cdp, ownerId, ct);
            if (targetError is not null) throw new AbortRun(targetError);
            if (target.TargetId is null) throw new AbortRun("Attach a browser tab first (browser chip in the top bar).");
            liveRun.Target = target;

            try { liveRun.Driver = await drivers.StartAsync(runId, target, origins, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { throw new AbortRun("Could not attach to the browser tab: " + ExceptionMessage.Describe(ex)); }
            // A later driver gets its own id: the dead one's process may still be cleaning up its command folder.
            liveRun.StartDriver = c => drivers.StartAsync(Guid.NewGuid(), target, origins, c);

            try
            {
                var first = await liveRun.Driver.SendAsync(new DriverCommand("observe"), ct);
                if (first.Snapshot is { } page) _last = page;

                var silent = 0;
                foreach (var row in rows.Where(r => r.IsOpen))
                {
                    ct.ThrowIfCancellationRequested();
                    liveRun.UsageLimitReason ??= await UsageStopReasonAsync(ct);
                    if (liveRun.UsageLimitReason is { } usageStop)
                    {
                        Write("limit", new { message = "Stopped validating: " + usageStop });
                        error = "Stopped: " + usageStop;
                        break;
                    }
                    var (driver, restarted, driverError) = await liveRun.EnsureDriverAsync(ct);
                    if (driver is null) throw new AbortRun(driverError ?? "The connection to the browser tab was lost.");
                    if (restarted)
                    {
                        Write("reconnected", new { message = "The connection to the browser tab was lost; Mazda reconnected." });
                        var look = await driver.SendAsync(new DriverCommand("observe"), ct);
                        if (look.Snapshot is { } now) _last = now;
                    }
                    // A frozen page fails every function the same way, and none of them is at fault.
                    // A busy moment is not frozen: FrontAsync asks again before giving up.
                    var answer = await LiveValidation.FrontAsync(driver, ct);
                    if (!answer.Ok) throw new AbortRun(answer.Error ?? "The app's tab does not answer.");
                    await KeepOnAppAsync(driver, run, origins, ct);

                    var (toolCalls, outcome) = await ValidateOneAsync(run, row, liveRun, origins, done, ct);
                    // An agent that could not even start (bridge down, wrong token) would fail every function the same way.
                    silent = toolCalls == 0 ? silent + 1 : 0;
                    if (toolCalls == 0 && outcome is { Ok: false } && silent >= 2)
                        throw new AbortRun(outcome.Error ?? "The agent could not start.");
                }
            }
            finally
            {
                liveRun.StartDriver = null;
                if (liveRun.Driver is { } d) { liveRun.Driver = null; await d.DisposeAsync(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { final = ValidationStatus.Stopped; }
        catch (AbortRun ex) { final = ValidationStatus.Failed; error = ex.Message; }
        catch (Exception ex) { final = ValidationStatus.Failed; error = ExceptionMessage.Describe(ex); }
        finally
        {
            liveRun.Driver = null;
            var why = final switch
            {
                ValidationStatus.Stopped => "The run was stopped before this function was validated.",
                ValidationStatus.Failed => "The run ended before this function was validated.",
                _ => error ?? "The run ended before this function was validated.",
            };
            foreach (var row in rows.Where(r => r.IsOpen)) row.Finish(FunctionVerdict.NotReached, null, why, 0, 0);
            run.Finish(final, error);
            try { await uow.SaveChangesAsync(CancellationToken.None); } catch { /* the feed still tells the client */ }
            root.Dispose();
            try { await traces.SaveAsync(trace, ownerId, runId, CancellationToken.None); } catch { /* the trace is a nicety */ }
            Write("run-finished", new
            {
                status = final.ToString(), error, costUsd = run.CostUsd,
                verdicts = rows.GroupBy(r => r.Verdict.ToString()).ToDictionary(g => g.Key, g => g.Count()),
            });
            live.End(runId);
            feed.Complete(runId, Done());
            _ = Task.Delay(FeedRetention).ContinueWith(_ => feed.Forget(runId), TaskScheduler.Default);
        }
    }

    /// <summary>One function: one agent call, then the safety net for its body.</summary>
    private async Task<(int ToolCalls, AgentOutcome? Outcome)> ValidateOneAsync(
        ValidationRun run, FunctionValidation row, LiveValidation liveRun, IReadOnlyList<string> origins, List<string> done, CancellationToken ct)
    {
        Signature? sig;
        using (var scope = scopes.CreateScope())
            sig = await scope.ServiceProvider.GetRequiredService<ISignatureRepository>().FindByIdAsync(run.SignatureId, run.OwnerId, ct);
        var fn = sig?.Functions.FirstOrDefault(f => f.Id == row.FunctionId);
        if (sig is null || fn is null)
        {
            row.Finish(FunctionVerdict.Skipped, null, "The function no longer exists.", 0, 0);
            await uow.SaveChangesAsync(CancellationToken.None);
            Write("function-finished", Info(row));
            return (1, null);
        }

        row.Begin();
        await uow.SaveChangesAsync(CancellationToken.None);
        var callId = Guid.NewGuid();
        var (token, call) = live.BeginCall(liveRun, fn, TakesArgs(fn.ParametersJsonSchema), callId);
        call.Last = _last;
        Write("function-started", new { id = row.Id, functionId = fn.Id, name = fn.Name, kind = row.Kind, callId });

        AgentOutcome? outcome = null;
        var ended = "The agent's turn ended without a verdict.";
        var stopped = false;
        try
        {
            using var agentCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var spec = new AgentTaskSpec(run.Id, callId, token, AgentSystemPrompt,
                AgentPrompt(run, sig, fn, origins, _last, done),
                MaxTurns: MaxTurnsPerFunction, TimeoutSec: (int)PerFunction.TotalSeconds + 60);
            var (provider, stopAt) = await UsageLimitAsync(ct);
            var agentRun = agent.RunTaskAsync(spec, e =>
                {
                    if (e.Type != AutoLearnEngine.AgentUsageEvent)
                    {
                        Write("agent", new { callId, function = fn.Name, kind = e.Type, text = SnapshotText.Clip(e.Text, 800), tool = e.Tool, isError = e.IsError });
                        return;
                    }
                    if (liveRun.UsageLimitReason is null && usageMonitor.StopReason(provider, stopAt) is { } over)
                    {
                        liveRun.UsageLimitReason = over;
                        try { agentCts.Cancel(); } catch (ObjectDisposedException) { }
                    }
                },
                agentCts.Token);

            var first = await Task.WhenAny(agentRun, call.Finished.Task, Task.Delay(PerFunction, ct));
            if (first != agentRun && !call.Finished.Task.IsCompleted) ended = $"Out of time: a function gets {(int)PerFunction.TotalMinutes} minutes.";
            if (!agentRun.IsCompleted && await Task.WhenAny(agentRun, Task.Delay(AfterReportGrace, ct)) != agentRun)
                agentCts.Cancel();
            try { outcome = await agentRun; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* we stopped it: it reported, ran out of time, or hit the usage limit */ }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { outcome = new AgentOutcome(false, null, null, 0, ExceptionMessage.Describe(ex)); }
            if (outcome is { Ok: false, Error: { } agentError } && call.Report is null) ended = agentError;
            if (call.Report is null && liveRun.UsageLimitReason is { } usage) ended = "Stopped: " + usage;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { stopped = true; }
        finally
        {
            // No tool may act for this call any more, and one still running is cancelled.
            call.EndTurn();
            live.EndCall(liveRun);
            if (call.Last is not null) _last = call.Last;
            // From the ledger, not the bridge: Codex reports no cost, and the ledger estimates one from the tokens.
            try { run.SetCost((await usage.ForSubjectsAsync(run.OwnerId, new[] { run.Id }, CancellationToken.None)).Sum(c => c.CostUsd ?? 0m)); }
            catch { /* the cost is a nicety */ }
        }

        // Wait for a tool still in flight (cancelled above) to let go: until then it could still save a body,
        // and the next function's agent must not share the tab with it.
        var drained = await call.Gate.WaitAsync(GateWait);
        string? revertNote = null;
        var report = call.Report;
        var (verdict, keep) = Outcome(call, stopped);
        try
        {
            // The safety net: a changed body stays only when it was reported fixed (two passing runs in a row).
            if (!keep)
                revertNote = await RevertAsync(run, call, drained) switch
                {
                    true => " Mazda put the body back to how it was.",
                    false => " Mazda could not put the body back; check it.",
                    null => null,
                };
        }
        finally { if (drained) call.Gate.Release(); }

        var problem = verdict == FunctionVerdict.NotReached && call.TabProblem is { } tab
            ? "The tab could not be used: " + tab + (report?.Problem is { Length: > 0 } p ? " The agent's note: " + p : "")
            : report is not null ? report.Problem
            : stopped ? "The run was stopped while this function was being validated." : ended;
        if (revertNote is not null) problem = (problem ?? "The change did not pass twice.") + revertNote;
        row.Finish(verdict, report?.Summary, problem, Volatile.Read(ref call.Runs), call.PassingArgs.Count,
            bodyBefore: call.OriginalBody, bodyAfter: call.CurrentBody);
        try { await uow.SaveChangesAsync(CancellationToken.None); } catch { /* the feed still tells the client */ }
        done.Add($"{fn.Name} ({row.Kind}): {verdict.ToString().ToLowerInvariant()}" +
                 (report?.Summary is { } s ? " — " + SnapshotText.Clip(s, 200) : ""));
        Write("function-finished", Info(row));
        ct.ThrowIfCancellationRequested();
        return (Volatile.Read(ref call.ToolCalls), outcome);
    }

    /// <summary>
    /// The function's verdict once its call is over, and whether a changed body
    /// stays: only a "fixed" report keeps it (the toolbox accepts that only after
    /// two passing runs of that body). No report means not reached; a stop
    /// after the report changes nothing, since that verdict was already confirmed.
    /// "Broken" or "skipped" after the tab itself failed (lost, page frozen) is
    /// not the function's fault: not reached.
    /// </summary>
    public static (FunctionVerdict Verdict, bool KeepBody) Outcome(LiveValidationCall call, bool stopped)
    {
        if (call.Report is not { } report) return (FunctionVerdict.NotReached, false);
        if (call.TabProblem is not null && report.Verdict is FunctionVerdict.Broken or FunctionVerdict.Skipped)
            return (FunctionVerdict.NotReached, false);
        return (report.Verdict, report.Verdict == FunctionVerdict.Fixed);
    }

    /// <summary>
    /// Puts the body from before this call back, and drops its revision row.
    /// Reads the saved body rather than trusting the call's state: an update
    /// cancelled at the end of the turn may have saved its body anyway. Null
    /// when the saved body is the original already; false when it could not be
    /// put back, including when a tool still held the gate (it could save after us).
    /// </summary>
    private async Task<bool?> RevertAsync(ValidationRun run, LiveValidationCall call, bool gateHeld)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var sp = scope.ServiceProvider;
            var sig = await sp.GetRequiredService<ISignatureRepository>().FindByIdAsync(run.SignatureId, run.OwnerId, CancellationToken.None);
            var fn = sig?.Functions.FirstOrDefault(f => f.Id == call.FunctionId);
            if (fn is null) return call.Changed ? false : null;
            var history = sp.GetRequiredService<IFunctionBodyHistory>();
            var rev = await history.LatestRevisionAsync(fn.Id, run.Id, CancellationToken.None) is { } r && LiveValidationCall.SameBody(r.Body, call.OriginalBody) ? r : null;
            if (LiveValidationCall.SameBody(fn.Body, call.OriginalBody) && rev is null && !call.Changed) return null;
            if (!gateHeld) return false;
            fn.UpdateBody(call.OriginalBody);
            if (rev is not null) await history.RemoveRevisionAsync(rev, CancellationToken.None);
            await sp.GetRequiredService<IUnitOfWork>().SaveChangesAsync(CancellationToken.None);
            call.CurrentBody = call.OriginalBody;
            Write("body-reverted", new { function = call.FunctionName });
            return true;
        }
        catch { return false; }
    }

    /// <summary>Whether a parameter schema declares any property.</summary>
    public static bool TakesArgs(string parametersJsonSchema)
    {
        try
        {
            using var doc = JsonDocument.Parse(parametersJsonSchema);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("properties", out var props)
                   && props.ValueKind == JsonValueKind.Object
                   && props.EnumerateObject().Any();
        }
        catch (JsonException) { return false; }
    }

    public static object Info(FunctionValidation r) => new
    {
        id = r.Id, functionId = r.FunctionId, name = r.Name, kind = r.Kind, verdict = r.Verdict.ToString(),
        summary = r.Summary, problem = r.Problem, runs = r.Runs, passingRuns = r.PassingRuns,
    };

    private async Task<(string Provider, int StopAt)> UsageLimitAsync(CancellationToken ct)
    {
        var s = await llmSettings.GetAsync(ct);
        return (s.Provider, s.AgentStopAtFiveHourPercent);
    }

    private async Task<string?> UsageStopReasonAsync(CancellationToken ct)
    {
        var (provider, stopAt) = await UsageLimitAsync(ct);
        return usageMonitor.StopReason(provider, stopAt);
    }

    /// <summary>Brings the tab back to the app when the last call left it elsewhere.</summary>
    private async Task KeepOnAppAsync(IBrowserDriver driver, ValidationRun run, IReadOnlyList<string> origins, CancellationToken ct)
    {
        if (_last is null || DriverSafety.IsAllowed(_last.Url, origins)) return;
        var back = await driver.SendAsync(new DriverCommand("navigate", Url: run.StartUrl), ct);
        if (back.Snapshot is not null) _last = back.Snapshot;
    }

    private void Write(string type, object data) => ValidationFeed.Write(feed, _runId, type, data);

    private static RunnerCompletion Done() => new(RunnerExitKind.Passed, 0, string.Empty);
}
