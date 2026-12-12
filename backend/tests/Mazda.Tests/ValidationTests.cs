using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Modules.AutoLearn;
using Mazda.Application.Modules.Signatures;
using Mazda.Application.Modules.Validation;
using Mazda.Domain.Modules.Signatures;
using Mazda.Domain.Modules.Validation;
using Mazda.Infrastructure.Runner;
using Xunit;

namespace Mazda.Tests;

/// <summary>"Validate": the tools' pass rules, body updates and their history, the keep-or-revert decision, the tokens.</summary>
public class ValidationTests
{
    private static readonly string[] Origins = { "https://app.example.com" };
    private const string DeleteBody = "await page.locator('.row').nth(index).locator('.delete').click();";
    private const string TasksBody = "return await page.locator('.row').allInnerTexts();";

    // ── Fakes ────────────────────────────────────────────────────────

    /// <summary>An interface whose calls go to one handler; anything it does not answer throws.</summary>
    public class Fake : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = (m, _) => throw new NotSupportedException(m.Name);
        protected override object? Invoke(MethodInfo? m, object?[]? a) => Handler(m!, a);

        public static T Of<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
        {
            var p = Create<T, Fake>();
            ((Fake)(object)p).Handler = handler;
            return p;
        }
    }

    private sealed class FakeDriver : IBrowserDriver
    {
        public bool Alive = true;
        public readonly List<string> Ops = new();
        public bool IsAlive => Alive;
        public PageSnapshot Page = new("https://app.example.com/todos", "Todos", null, Array.Empty<SnapshotRegion>(),
            Array.Empty<SnapshotElement>(), Array.Empty<string>(), Array.Empty<string>(), "", 0);
        /// <summary>When set, every command fails with it (the page does not answer).</summary>
        public string? Frozen;
        /// <summary>How many front checks fail before the page answers again (a busy moment).</summary>
        public int BusyFronts;
        public Task<DriverResult> SendAsync(DriverCommand command, CancellationToken ct = default)
        {
            Ops.Add(command.Op);
            if (command.Op == "front" && BusyFronts > 0) { BusyFronts--; return Task.FromResult(DriverResult.Fail("busy")); }
            return Task.FromResult(Frozen is { } why ? DriverResult.Fail(why) : new DriverResult(true, Page, null, null));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeTester : IFunctionTester
    {
        /// <summary>Whether the next run passes.</summary>
        public bool Pass = true;
        public readonly List<(string Name, string Args)> Calls = new();
        /// <summary>When set, a run never ends by itself: it waits until it is cancelled.</summary>
        public bool Hang;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<FunctionTestOutcome> TestAsync(Signature signature, IReadOnlyList<Signature>? dependencies, string name, string argsJson,
            CdpTarget target, CancellationToken ct = default)
        {
            Calls.Add((name, argsJson));
            Started.TrySetResult();
            if (Hang) await Task.Delay(Timeout.Infinite, ct);
            return (Pass
                ? new FunctionTestOutcome(true, name == "GetTasks" ? "[\"a\"]" : null, null, null, null, 12, "https://app.example.com/todos", "Todos", "")
                : new FunctionTestOutcome(false, null, "RuntimeError", "locator.click: Timeout 5000ms exceeded.", "", 5000, "https://app.example.com/todos", "Todos", "log"));
        }
    }

    /// <summary>A body containing BAD breaks the rules.</summary>
    private sealed class FakeLint : ICatalogueLint
    {
        public IReadOnlyList<string> Issues(SignatureFunction function, string body)
            => body.Contains("BAD", StringComparison.Ordinal) ? new[] { "no BAD allowed" } : Array.Empty<string>();
    }

    private sealed record Kit(ValidationToolbox Box, ValidationLive Live, LiveValidation Run, LiveValidationCall Call, string Token,
        FakeTester Tester, SignatureFunction Fn, List<FunctionBodyRevision> History, int[] Lookups)
    {
        public Task<ToolReply> Tool(string name, JsonObject? args = null) => Box.CallAsync(Run.RunId, Token, name, args);
        public Task<ToolReply> RunFn(JsonObject? args = null, string? name = null)
            => Tool("run_function", new JsonObject { ["name"] = name ?? Fn.Name, ["args"] = args ?? new JsonObject() });
        public Task<ToolReply> Report(string verdict, string? problem = null)
            => Tool("report", new JsonObject { ["verdict"] = verdict, ["summary"] = "ran it", ["problem"] = problem });
        public Task<ToolReply> Update(string body)
            => Tool("update_body", new JsonObject { ["body"] = body, ["explanation"] = "the selector moved" });
    }

    private static Kit Toolbox(bool state = false)
    {
        var owner = Guid.NewGuid();
        var sig = Signature.Create(owner, "todos", null, "list");
        var delete = SignatureFunction.Create("DeleteTask", FunctionKind.Action, "Deletes the task at index.",
            """{"type":"object","properties":{"index":{"type":"integer"}},"required":["index"]}""", """{"type":"null"}""", DeleteBody, 0);
        var tasks = SignatureFunction.Create("GetTasks", FunctionKind.State, "Every task.",
            """{"type":"object","properties":{}}""", """{"type":"array"}""", TasksBody, 1);
        sig.AddFunction(delete);
        sig.AddFunction(tasks);
        var fn = state ? tasks : delete;

        var history = new List<FunctionBodyRevision>();
        var lookups = new int[1];
        var services = new ServiceCollection();
        services.AddScoped(_ => Fake.Of<ISignatureRepository>((m, a) => m.Name switch
        {
            nameof(ISignatureRepository.FindByIdAsync) => Interlocked.Increment(ref lookups[0]) > 0 ? Task.FromResult<Signature?>(sig) : null,
            _ => throw new NotSupportedException(m.Name),
        }));
        services.AddScoped(_ => Fake.Of<IFunctionBodyHistory>((m, a) => m.Name switch
        {
            nameof(IFunctionBodyHistory.AddRevisionAsync) => Add(history, (FunctionBodyRevision)a![0]!),
            nameof(IFunctionBodyHistory.LatestRevisionAsync) => Task.FromResult(history.LastOrDefault(r => r.FunctionId == (Guid)a![0]! && r.SessionId == (Guid?)a[1])),
            nameof(IFunctionBodyHistory.RemoveRevisionAsync) => Remove(history, (FunctionBodyRevision)a![0]!),
            _ => throw new NotSupportedException(m.Name),
        }));
        services.AddScoped(_ => Fake.Of<IUnitOfWork>((m, _) => m.Name == nameof(IUnitOfWork.SaveChangesAsync)
            ? Task.FromResult(0) : throw new NotSupportedException(m.Name)));
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var live = new ValidationLive();
        var feed = new InMemoryExecutionRegistry();
        var run = live.Begin(Guid.NewGuid(), owner, sig.Id, Origins);
        feed.Reset(run.RunId);
        run.Driver = new FakeDriver();
        run.Target = new CdpTarget(9222, "tab-1");
        var (token, call) = live.BeginCall(run, fn, ValidationEngine.TakesArgs(fn.ParametersJsonSchema), Guid.NewGuid());
        var tester = new FakeTester();
        return new Kit(new ValidationToolbox(live, feed, tester, new FakeLint(), scopes), live, run, call, token, tester, fn, history, lookups);
    }

    private static Task Add(List<FunctionBodyRevision> h, FunctionBodyRevision r) { h.Add(r); return Task.CompletedTask; }
    private static Task Remove(List<FunctionBodyRevision> h, FunctionBodyRevision r) { h.Remove(r); return Task.CompletedTask; }

    private static JsonObject Index(int i) => new() { ["index"] = i };

    // ── The tool list ────────────────────────────────────────────────

    [Fact]
    public void Tool_list_has_the_browser_tools_and_the_function_tools_but_no_sections()
    {
        var names = ValidationToolbox.Tools().OfType<JsonObject>().Select(t => t["name"]!.GetValue<string>()).ToList();
        Assert.Contains("snapshot", names);
        Assert.Contains("click", names);
        Assert.Contains("act", names);
        Assert.Equal(new[] { "run_function", "update_body", "report" }, names.TakeLast(3));
        Assert.DoesNotContain("begin_section", names);
        Assert.DoesNotContain("end_section", names);
        Assert.DoesNotContain("stop_exploring", names);
    }

    // ── What "works" needs ───────────────────────────────────────────

    [Fact]
    public async Task Works_is_refused_before_any_run()
    {
        var kit = Toolbox();
        var reply = await kit.Report("works");
        Assert.True(reply.IsError);
        Assert.Contains("Run DeleteTask first", reply.Text);
        Assert.Null(kit.Call.Report);
    }

    [Fact]
    public async Task Works_needs_two_passing_runs_with_different_arguments_when_the_function_takes_any()
    {
        var kit = Toolbox();
        await kit.RunFn(Index(0));
        Assert.Contains("Only 1 passing run", (await kit.Report("works")).Text);

        await kit.RunFn(Index(0));
        var same = await kit.Report("works");
        Assert.True(same.IsError);
        Assert.Contains("same arguments", same.Text);

        // The same values written in another key order are still the same arguments.
        await kit.RunFn(new JsonObject { ["index"] = 0 });
        Assert.True((await kit.Report("works")).IsError);

        await kit.RunFn(Index(1));
        var ok = await kit.Report("works");
        Assert.False(ok.IsError);
        Assert.Equal(FunctionVerdict.Works, kit.Call.Report!.Verdict);
        Assert.True(kit.Call.IsOver);
    }

    [Fact]
    public async Task A_state_function_needs_two_passing_runs()
    {
        var kit = Toolbox(state: true);
        var first = await kit.RunFn();
        Assert.Contains("Returned: [\"a\"]", first.Text);
        Assert.True((await kit.Report("works")).IsError);
        await kit.RunFn();
        Assert.False((await kit.Report("works")).IsError);
        Assert.Equal(FunctionVerdict.Works, kit.Call.Report!.Verdict);
    }

    [Fact]
    public async Task A_failed_last_run_blocks_works()
    {
        var kit = Toolbox();
        await kit.RunFn(Index(0));
        await kit.RunFn(Index(1));
        kit.Tester.Pass = false;
        var failed = await kit.RunFn(Index(2));
        Assert.True(failed.IsError);
        Assert.Contains("threw", failed.Text);
        Assert.Contains("Timeout 5000ms", failed.Text);
        Assert.Contains("last run of DeleteTask threw", (await kit.Report("works")).Text);
    }

    [Fact]
    public async Task A_failed_run_in_between_starts_the_count_again()
    {
        var kit = Toolbox();
        await kit.RunFn(Index(0));
        kit.Tester.Pass = false;
        await kit.RunFn(Index(1));
        kit.Tester.Pass = true;
        await kit.RunFn(Index(2));
        // pass, fail, pass: only the last pass counts.
        var refused = await kit.Report("works");
        Assert.True(refused.IsError);
        Assert.Contains("Only 1 passing run", refused.Text);
        await kit.RunFn(Index(3));
        Assert.False((await kit.Report("works")).IsError);
    }

    [Fact]
    public async Task A_run_reads_the_body_only_once_it_holds_the_gate()
    {
        var kit = Toolbox();
        await kit.Call.Gate.WaitAsync();
        var run = kit.RunFn(Index(0));
        await Task.Delay(150);
        // An update_body holding the gate may still change the body: nothing is read or run before it lets go.
        Assert.Equal(0, kit.Lookups[0]);
        Assert.Empty(kit.Tester.Calls);
        kit.Call.Gate.Release();
        Assert.False((await run).IsError);
        Assert.Equal(1, kit.Lookups[0]);
    }

    [Fact]
    public async Task A_report_waits_for_a_run_still_going()
    {
        var kit = Toolbox();
        await kit.RunFn(Index(0));
        await kit.RunFn(Index(1));
        await kit.Call.Gate.WaitAsync();
        var report = kit.Report("works");
        await Task.Delay(150);
        Assert.False(report.IsCompleted);
        Assert.Null(kit.Call.Report);
        kit.Call.Gate.Release();
        Assert.False((await report).IsError);
    }

    [Fact]
    public async Task A_run_still_going_stops_when_the_turn_ends()
    {
        var kit = Toolbox();
        kit.Tester.Hang = true;
        var run = kit.RunFn(Index(0));
        await kit.Tester.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        kit.Call.EndTurn();
        var reply = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(reply.IsError);
        Assert.Contains("turn is over", reply.Text);
        // The gate is free again, so the engine can go on to the next function.
        Assert.True(await kit.Call.Gate.WaitAsync(0));
    }

    [Fact]
    public async Task A_busy_moment_is_asked_again_before_the_page_counts_as_frozen()
    {
        var busy = new FakeDriver { BusyFronts = 2 };
        Assert.True((await LiveValidation.FrontAsync(busy, CancellationToken.None, tries: 3, pauseMs: 5)).Ok);
        var stuck = new FakeDriver { BusyFronts = 3 };
        Assert.False((await LiveValidation.FrontAsync(stuck, CancellationToken.None, tries: 3, pauseMs: 5)).Ok);
        Assert.Equal(3, stuck.Ops.Count(o => o == "front"));
    }

    [Fact]
    public void One_start_at_a_time_per_owner()
    {
        var live = new ValidationLive();
        var owner = Guid.NewGuid();
        Assert.True(live.TryReserve(owner));
        Assert.False(live.TryReserve(owner));
        Assert.True(live.IsLiveForOwner(owner));
        Assert.True(live.TryReserve(Guid.NewGuid()));
        live.Unreserve(owner);
        Assert.False(live.IsLiveForOwner(owner));
        // A registered run holds the slot too.
        live.Begin(Guid.NewGuid(), owner, Guid.NewGuid(), Origins);
        Assert.False(live.TryReserve(owner));
    }

    [Fact]
    public async Task Undo_refuses_when_the_function_changed_after_the_fix()
    {
        var owner = Guid.NewGuid();
        var sig = Signature.Create(owner, "todos", null, "list");
        var fn = SignatureFunction.Create("DeleteTask", FunctionKind.Action, "d", "{}", "{}", "edited later", 0);
        sig.AddFunction(fn);
        var run = ValidationRun.Start(owner, sig.Id, "https://app.example.com", "[]", null);
        var row = FunctionValidation.Create(run.Id, fn.Id, fn.Name, "action", 0);
        row.Finish(FunctionVerdict.Fixed, "fixed", null, 2, 2, "old body", "fixed body");
        var handler = new RevertValidationFixHandler(
            Fake.Of<IValidationRepository>((m, _) => m.Name switch
            {
                nameof(IValidationRepository.FindAsync) => Task.FromResult<ValidationRun?>(run),
                nameof(IValidationRepository.ListFunctionsAsync) => Task.FromResult<IReadOnlyList<FunctionValidation>>(new[] { row }),
                _ => throw new NotSupportedException(m.Name),
            }),
            Fake.Of<ISignatureRepository>((m, _) => m.Name == nameof(ISignatureRepository.FindByIdAsync) ? Task.FromResult<Signature?>(sig) : throw new NotSupportedException(m.Name)),
            Fake.Of<IFunctionBodyHistory>((m, _) => throw new NotSupportedException(m.Name)),
            new ValidationLive(),
            Fake.Of<ICurrentUser>((m, _) => m.Name == "get_UserId" ? owner : throw new NotSupportedException(m.Name)),
            Fake.Of<IUnitOfWork>((m, _) => throw new NotSupportedException(m.Name)));

        var result = await handler.Handle(new RevertValidationFixCommand(run.Id, row.Id), CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Contains("has changed since this validation fixed it", result.Error.Message);
        Assert.Equal("edited later", fn.Body);
        Assert.False(row.Undone);
    }

    [Fact]
    public async Task Runs_of_other_functions_do_not_count()
    {
        var kit = Toolbox();
        await kit.RunFn(name: "GetTasks");
        await kit.RunFn(name: "GetTasks");
        Assert.Equal(0, kit.Call.Runs);
        Assert.True((await kit.Report("works")).IsError);
    }

    [Fact]
    public async Task Arguments_are_checked_before_the_function_runs()
    {
        var kit = Toolbox();
        var reply = await kit.RunFn(new JsonObject());
        Assert.True(reply.IsError);
        Assert.Contains("was not run", reply.Text);
        Assert.Empty(kit.Tester.Calls);
        Assert.Contains("No function named Nope", (await kit.RunFn(name: "Nope")).Text);
    }

    [Fact]
    public async Task Broken_and_skipped_need_no_runs_but_skipped_needs_a_reason()
    {
        var kit = Toolbox();
        Assert.True((await kit.Report("skipped")).IsError);
        var ok = await kit.Report("skipped", "No task exists and none can be created here.");
        Assert.False(ok.IsError);
        Assert.Equal(FunctionVerdict.Skipped, kit.Call.Report!.Verdict);

        var other = Toolbox();
        Assert.False((await other.Report("broken")).IsError);
        Assert.Equal(FunctionVerdict.Broken, other.Call.Report!.Verdict);
    }

    [Fact]
    public async Task No_tool_answers_after_the_report()
    {
        var kit = Toolbox();
        await kit.Report("broken", "It never finds the row.");
        var late = await kit.RunFn(Index(0));
        Assert.True(late.IsError);
        Assert.Contains("turn is over", late.Text);
        Assert.Empty(kit.Tester.Calls);
    }

    // ── update_body ──────────────────────────────────────────────────

    [Fact]
    public async Task A_new_body_restarts_the_passes_and_keeps_one_revision()
    {
        var kit = Toolbox();
        await kit.RunFn(Index(0));
        await kit.RunFn(Index(1));

        var fixedBody = "await __mzClick(page.locator('.row').nth(index).getByRole('button', { name: 'Delete' }));";
        Assert.False((await kit.Update(fixedBody)).IsError);
        Assert.Equal(fixedBody, kit.Fn.Body);
        Assert.Empty(kit.Call.PassingArgs);
        Assert.Null(kit.Call.LastRunPassed);
        Assert.True((await kit.Report("fixed")).IsError);
        var rev = Assert.Single(kit.History);
        Assert.Equal(DeleteBody, rev.Body);
        Assert.Equal(kit.Run.RunId, rev.SessionId);

        // A second change still undoes to the body from before the check.
        await kit.Update(fixedBody + "\n// v2");
        Assert.Equal(DeleteBody, Assert.Single(kit.History).Body);

        await kit.RunFn(Index(0));
        await kit.RunFn(Index(3));
        // "works" after a change is a fix.
        Assert.False((await kit.Report("works")).IsError);
        Assert.Equal(FunctionVerdict.Fixed, kit.Call.Report!.Verdict);
    }

    [Fact]
    public async Task A_body_that_breaks_the_rules_is_not_saved()
    {
        var kit = Toolbox();
        var reply = await kit.Update("await page.click('BAD');");
        Assert.True(reply.IsError);
        Assert.Contains("no BAD allowed", reply.Text);
        Assert.Equal(DeleteBody, kit.Fn.Body);
        Assert.Empty(kit.History);
    }

    [Fact]
    public async Task An_unchanged_body_is_refused_and_the_wrapper_is_taken_off()
    {
        var kit = Toolbox();
        Assert.True((await kit.Update(DeleteBody)).IsError);
        Assert.True((await kit.Update($"async (page, args) => {{\n{DeleteBody}\n}}")).IsError);
        Assert.Empty(kit.History);
    }

    [Fact]
    public async Task Going_back_to_the_original_body_drops_the_revision()
    {
        var kit = Toolbox();
        await kit.Update("await page.getByRole('button', { name: 'Delete' }).nth(index).click();");
        Assert.Single(kit.History);
        await kit.Update(DeleteBody);
        Assert.Empty(kit.History);
        Assert.False(kit.Call.Changed);
    }

    // ── Keep or revert ───────────────────────────────────────────────

    [Fact]
    public async Task Only_a_fixed_report_keeps_a_changed_body()
    {
        var kit = Toolbox();
        await kit.Update("await page.getByRole('button', { name: 'Delete' }).nth(index).click();");
        Assert.Equal((FunctionVerdict.NotReached, false), ValidationEngine.Outcome(kit.Call, stopped: false));

        await kit.RunFn(Index(0));
        await kit.RunFn(Index(1));
        await kit.Report("fixed");
        Assert.Equal((FunctionVerdict.Fixed, true), ValidationEngine.Outcome(kit.Call, stopped: false));
        // A stop right after the report keeps the confirmed fix.
        Assert.Equal((FunctionVerdict.Fixed, true), ValidationEngine.Outcome(kit.Call, stopped: true));
    }

    [Fact]
    public async Task A_stop_before_the_report_undoes_the_change()
    {
        var kit = Toolbox();
        await kit.Update("await page.getByRole('button', { name: 'Delete' }).nth(index).click();");
        await kit.RunFn(Index(0));
        await kit.RunFn(Index(1));
        Assert.Equal((FunctionVerdict.NotReached, false), ValidationEngine.Outcome(kit.Call, stopped: true));
    }

    [Fact]
    public async Task Broken_after_a_change_does_not_keep_it()
    {
        var kit = Toolbox();
        await kit.Update("await page.getByRole('button', { name: 'Delete' }).nth(index).click();");
        var reply = await kit.Report("broken", "Still finds no row.");
        Assert.Contains("puts the body back", reply.Text);
        Assert.Equal((FunctionVerdict.Broken, false), ValidationEngine.Outcome(kit.Call, stopped: false));
    }

    // ── Tokens ───────────────────────────────────────────────────────

    [Fact]
    public void A_validation_token_works_only_for_its_own_run_and_call()
    {
        var kit = Toolbox();
        Assert.NotNull(kit.Live.Authorize(kit.Run.RunId, kit.Token));
        Assert.Null(kit.Live.Authorize(kit.Run.RunId, "wrong"));
        Assert.Null(kit.Live.Authorize(Guid.NewGuid(), kit.Token));

        // Auto-learn does not know it.
        var autoLearn = new AutoLearnLive();
        var alRun = autoLearn.Begin(kit.Run.RunId, Guid.NewGuid(), Origins);
        var alToken = autoLearn.BeginCall(alRun, Guid.NewGuid());
        Assert.Null(autoLearn.Authorize(kit.Run.RunId, kit.Token));
        Assert.Null(kit.Live.Authorize(kit.Run.RunId, alToken));

        kit.Live.EndCall(kit.Run);
        Assert.Null(kit.Live.Authorize(kit.Run.RunId, kit.Token));
    }

    [Fact]
    public async Task A_revoked_token_gets_no_tools()
    {
        var kit = Toolbox();
        kit.Live.EndCall(kit.Run);
        var reply = await kit.RunFn(Index(0));
        Assert.True(reply.IsError);
        Assert.Empty(kit.Tester.Calls);
    }

    // ── A lost tab connection ────────────────────────────────────────

    [Fact]
    public async Task A_browser_tool_on_a_dead_driver_reconnects_and_shows_the_page_instead_of_running()
    {
        var k = Toolbox();
        var dead = (FakeDriver)k.Run.Driver!;
        dead.Alive = false;
        var fresh = new FakeDriver();
        k.Run.StartDriver = _ => Task.FromResult<IBrowserDriver>(fresh);

        var reply = await k.Tool("scroll", new JsonObject { ["direction"] = "down" });

        Assert.True(reply.IsError);
        Assert.Contains("Mazda reconnected", reply.Text);
        Assert.Contains("Todos", reply.Text);                   // the page as it is now
        Assert.Same(fresh, k.Run.Driver);
        Assert.Equal(new[] { "observe" }, fresh.Ops);           // the scroll itself was not run
        Assert.Equal(1, k.Run.DriverRestarts);

        var next = await k.Tool("scroll", new JsonObject { ["direction"] = "down" });
        Assert.False(next.IsError);
        Assert.Equal(1, k.Run.DriverRestarts);
    }

    [Fact]
    public async Task Run_function_reconnects_a_dead_driver_and_brings_the_tab_to_the_front()
    {
        var k = Toolbox();
        ((FakeDriver)k.Run.Driver!).Alive = false;
        var fresh = new FakeDriver();
        k.Run.StartDriver = _ => Task.FromResult<IBrowserDriver>(fresh);

        var reply = await k.RunFn(Index(0));

        Assert.False(reply.IsError);
        Assert.Single(k.Tester.Calls);
        Assert.Equal(new[] { "front", "observe" }, fresh.Ops);
    }

    [Fact]
    public async Task The_run_gives_up_on_the_tab_after_too_many_lost_connections()
    {
        var k = Toolbox();
        k.Run.StartDriver = _ => Task.FromResult<IBrowserDriver>(new FakeDriver { Alive = false });
        ((FakeDriver)k.Run.Driver!).Alive = false;

        for (var i = 0; i < LiveValidation.MaxDriverRestarts; i++)
            Assert.NotNull((await k.Run.EnsureDriverAsync(default)).Driver);
        var (driver, restarted, error) = await k.Run.EnsureDriverAsync(default);

        Assert.Null(driver);
        Assert.False(restarted);
        Assert.Contains("lost", error);
        var reply = await k.Tool("scroll", new JsonObject { ["direction"] = "down" });
        Assert.True(reply.IsError);
        Assert.Contains("Stop now", reply.Text);
    }

    [Fact]
    public async Task A_frozen_page_is_not_blamed_on_the_function()
    {
        var k = Toolbox();
        ((FakeDriver)k.Run.Driver!).Frozen = "The app's page does not respond.";

        var reply = await k.RunFn(Index(0));

        Assert.True(reply.IsError);
        Assert.Contains("not the function's fault", reply.Text);
        Assert.Empty(k.Tester.Calls);                          // the harness never ran
        Assert.Equal(0, k.Call.Runs);
        Assert.NotNull(k.Call.TabProblem);
        // The agent may still call it broken; Mazda records "not reached".
        await k.Report("broken", "it did not run");
        Assert.Equal((FunctionVerdict.NotReached, false), ValidationEngine.Outcome(k.Call, stopped: false));
    }

    [Fact]
    public async Task A_lost_tab_does_not_undo_a_fix_that_already_passed()
    {
        var k = Toolbox();
        await k.Update("await page.getByRole('button', { name: 'Delete' }).nth(index).click();");
        await k.RunFn(Index(0));
        await k.RunFn(Index(1));
        k.Call.TabProblem = "The connection to the browser tab is gone.";
        await k.Report("fixed");
        Assert.Equal((FunctionVerdict.Fixed, true), ValidationEngine.Outcome(k.Call, stopped: false));
    }

    [Fact]
    public async Task A_failed_reconnect_marks_the_call_and_tells_the_agent_to_stop()
    {
        var k = Toolbox();
        ((FakeDriver)k.Run.Driver!).Alive = false;
        k.Run.StartDriver = _ => throw new InvalidOperationException(
            "The driver did not attach to the tab. TimeoutError: browserType.connectOverCDP: Timeout 30000ms exceeded.");

        var reply = await k.Tool("scroll", new JsonObject { ["direction"] = "down" });

        Assert.True(reply.IsError);
        Assert.Contains("stopped responding", reply.Text);
        Assert.Contains("Reload the tab", reply.Text);
        Assert.NotNull(k.Call.TabProblem);
    }

    [Theory]
    [InlineData("TimeoutError: browserType.connectOverCDP: Timeout 30000ms exceeded.", "stopped responding")]
    [InlineData("ECONNREFUSED 127.0.0.1:9222", "Could not reconnect to the browser tab: ECONNREFUSED")]
    public void Reconnect_errors_say_what_to_do(string detail, string expected)
        => Assert.Contains(expected, LiveValidation.ReconnectError(detail));

    // ── Helpers ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("""{"type":"object","properties":{"index":{"type":"integer"}}}""", true)]
    [InlineData("""{"type":"object","properties":{}}""", false)]
    [InlineData("""{"type":"object"}""", false)]
    [InlineData("not json", false)]
    public void Takes_args_reads_the_parameter_schema(string schema, bool expected)
        => Assert.Equal(expected, ValidationEngine.TakesArgs(schema));

    [Fact]
    public void Canonical_arguments_ignore_key_order()
        => Assert.Equal(
            ValidationToolbox.Canonical(JsonNode.Parse("""{"b":1,"a":{"y":2,"x":[3,{"q":1,"p":2}]}}""")),
            ValidationToolbox.Canonical(JsonNode.Parse("""{"a":{"x":[3,{"p":2,"q":1}],"y":2},"b":1}""")));

    [Fact]
    public void A_function_result_records_the_bodies_only_for_a_fix()
    {
        var row = FunctionValidation.Create(Guid.NewGuid(), Guid.NewGuid(), "DeleteTask", "action", 0);
        row.Finish(FunctionVerdict.Broken, "s", "p", 3, 0, "old", "new");
        Assert.Equal("", row.BodyBefore);
        row.Finish(FunctionVerdict.Fixed, "s", null, 3, 2, "old", "new");
        Assert.Equal(("old", "new"), (row.BodyBefore, row.BodyAfter));
        row.Finish(FunctionVerdict.Running, null, null, 0, 0);
        Assert.Equal(FunctionVerdict.NotReached, row.Verdict);
    }
}
