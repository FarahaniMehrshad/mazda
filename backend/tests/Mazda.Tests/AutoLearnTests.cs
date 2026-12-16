using System.Text.Json.Nodes;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Modules.AutoLearn;
using Mazda.Application.Modules.Workspaces;
using Mazda.Domain.Modules.Signatures;
using Mazda.Domain.Modules.AutoLearn;
using Mazda.Infrastructure.Llm;
using Mazda.Infrastructure.Runner;
using Xunit;

namespace Mazda.Tests;

/// <summary>"Learn automatically": the origin rule, sections and their size limit, the ledger, the tools, the bridge stream, the driver.</summary>
public class AutoLearnTests
{
    private static readonly string[] Origins = { "https://app.example.com" };

    private static SnapshotElement El(string r, string role, string name, string region = "r1", bool sensitive = false, bool disabled = false)
        => new(r, role, name, role == "textbox" ? "input" : "button", null, null, sensitive, disabled, null, null, region, true, null);

    private static PageSnapshot Page(string url = "https://app.example.com/todos", params SnapshotElement[] els)
        => new(url, "Todos", null, new[] { new SnapshotRegion("r1", "main", "Todos") }, els,
            new[] { "Todos" }, Array.Empty<string>(), "", els.Length);

    private static PageSnapshot Sample() => Page(els: new[]
    {
        El("e1", "button", "Add todo"),
        El("e2", "button", "Delete all"),
        El("e3", "textbox", "Title"),
        El("e4", "textbox", "Password", sensitive: true),
        El("e5", "button", "Save", disabled: true),
        El("e6", "link", "Sign out"),
    });

    // ── DriverSafety: only leaving the app is refused ───────────────

    [Fact]
    public void Destructive_and_sensitive_actions_are_allowed()
    {
        Assert.Null(DriverSafety.Check(new DriverCommand("click", Ref: "e2"), Sample(), Origins));          // "Delete all"
        Assert.Null(DriverSafety.Check(new DriverCommand("click", Ref: "e6"), Sample(), Origins));          // "Sign out"
        Assert.Null(DriverSafety.Check(new DriverCommand("press", Ref: "e6", Key: "Enter"), Sample(), Origins));
        Assert.Null(DriverSafety.Check(new DriverCommand("type", Ref: "e4", Text: "test-password"), Sample(), Origins));
        Assert.Null(DriverSafety.Check(new DriverCommand("type", Ref: "e3", Text: ""), Sample(), Origins));   // clearing a field
    }

    [Fact]
    public void Unknown_or_disabled_refs_and_missing_arguments_are_mistakes()
    {
        Assert.Contains("no e99", DriverSafety.Check(new DriverCommand("click", Ref: "e99"), Sample(), Origins));
        Assert.Contains("disabled", DriverSafety.Check(new DriverCommand("click", Ref: "e5"), Sample(), Origins));
        Assert.NotNull(DriverSafety.Check(new DriverCommand("click"), Sample(), Origins));
        Assert.NotNull(DriverSafety.Check(new DriverCommand("type", Ref: "e3"), Sample(), Origins));
        Assert.NotNull(DriverSafety.Check(new DriverCommand("press"), Sample(), Origins));
    }

    [Fact]
    public void Navigation_stays_on_the_app()
    {
        Assert.Null(DriverSafety.Check(new DriverCommand("navigate", Url: "/todos?done=1"), Sample(), Origins));
        Assert.Null(DriverSafety.Check(new DriverCommand("navigate", Url: "https://app.example.com/x"), Sample(), Origins));
        Assert.NotNull(DriverSafety.Check(new DriverCommand("navigate", Url: "https://elsewhere.example.org/"), Sample(), Origins));
        Assert.NotNull(DriverSafety.Check(new DriverCommand("navigate", Url: "javascript:alert(1)"), Sample(), Origins));
    }

    [Fact]
    public void Outside_the_app_only_looking_and_going_back_work()
    {
        var away = Page("https://elsewhere.example.org/", El("e1", "button", "Continue"));
        Assert.NotNull(DriverSafety.Check(new DriverCommand("click", Ref: "e1"), away, Origins));
        Assert.Null(DriverSafety.Check(new DriverCommand("back"), away, Origins));
        Assert.Null(DriverSafety.Check(new DriverCommand("observe"), away, Origins));
    }

    // ── Domain ──────────────────────────────────────────────────────

    [Fact]
    public void A_run_has_a_deadline_and_ends_exploring_once()
    {
        var run = AutoLearnRun.Start(Guid.NewGuid(), Guid.NewGuid(), "https://app.example.com/", "[]", minutes: 500, focus: " forms ");
        Assert.Equal(AutoLearnRun.MaxMinutes, run.BudgetMinutes);
        Assert.Equal("forms", run.Focus);
        Assert.Equal(run.StartedAt.AddMinutes(AutoLearnRun.MaxMinutes), run.Deadline);
        run.EndExploring(AutoLearnStopReason.Covered);
        run.EndExploring(AutoLearnStopReason.Time);
        Assert.Equal(AutoLearnStatus.Analyzing, run.Status);
        Assert.Equal(AutoLearnStopReason.Covered, run.StopReason);
        run.Finish(AutoLearnStatus.Completed);
        Assert.Equal(AutoLearnStopReason.Covered, run.StopReason);
        Assert.False(run.IsLive);
    }

    [Fact]
    public void A_section_names_its_recording_and_closes_once()
    {
        var s = AutoLearnSection.Open(Guid.NewGuid(), 3, "Edit dialog", "Rename a todo", part: 2);
        Assert.Equal("Edit dialog: Rename a todo (part 2)", s.RecordingIntent);
        s.Close(AutoLearnSectionOutcome.Learned, 4, "Renamed it.", "Save shows a toast.");
        s.Close(AutoLearnSectionOutcome.Failed, 9);
        Assert.Equal(AutoLearnSectionOutcome.Learned, s.Outcome);
        Assert.Equal(4, s.ActionCount);
        Assert.Equal("Edit dialog: Rename a todo", AutoLearnSection.Open(Guid.NewGuid(), 0, "Edit dialog", "Rename a todo").RecordingIntent);
    }

    // ── Section limits ──────────────────────────────────────────────

    [Fact]
    public void A_section_is_split_by_actions_time_or_recorded_events()
    {
        var limits = new SectionLimits(3, TimeSpan.FromMinutes(2), 100);
        var now = DateTime.UtcNow;
        LiveSection S(int actions, DateTime started) => new()
        {
            SectionId = Guid.NewGuid(), Ordinal = 0, Area = "a", Intent = "i", Part = 1, RecordingId = Guid.NewGuid(),
            StartedAt = started, Actions = actions,
        };
        Assert.Null(limits.Exceeded(S(2, now), 99, now));
        Assert.Contains("actions", limits.Exceeded(S(3, now), 0, now));
        Assert.Contains("minutes", limits.Exceeded(S(0, now.AddMinutes(-3)), 0, now));
        Assert.Contains("events", limits.Exceeded(S(0, now), 100, now));
    }

    // ── Exploration ledger ──────────────────────────────────────────

    [Fact]
    public void The_ledger_lists_sections_and_what_was_never_tried()
    {
        var ledger = new ExplorationLedger();
        ledger.Saw(Sample());
        ledger.Saw(Sample());                    // seen twice, listed once
        ledger.Acted(Sample().Find("e1"));       // "Add todo" was used
        ledger.Finished(0, "Todo list", "Add a todo", 1, "Learned", "The new todo appears at the bottom.", null);
        var text = ledger.Describe();
        Assert.Contains("#1 [Todo list] Add a todo → learned: The new todo appears at the bottom.", text);
        Assert.Contains("button \"Delete all\"", text);
        Assert.DoesNotContain("button \"Add todo\"", text);
        Assert.DoesNotContain("\"Save\"", text);   // disabled controls are not suggested
        Assert.Single(ledger.Untried(), u => u.Contains("Delete all"));
    }

    [Fact]
    public void The_ledger_stays_small()
    {
        var ledger = new ExplorationLedger();
        var many = Enumerable.Range(0, 200).Select(i => El($"e{i}", "button", $"Button {i}")).ToArray();
        ledger.Saw(Page(els: many));
        for (var i = 0; i < 100; i++) ledger.Finished(i, "Area", new string('x', 400), 1, "Learned", new string('y', 400), null);
        Assert.Equal(ExplorationLedger.MaxUntried, ledger.Untried().Count);
        var text = ledger.Describe();
        Assert.Contains("Sections so far (100)", text);
        Assert.True(text.Length < (ExplorationLedger.MaxSectionLines + 2) * ExplorationLedger.LineBudget + ExplorationLedger.MaxUntried * 80,
            $"ledger of {text.Length} chars");
    }

    // ── Agent snapshot text ─────────────────────────────────────────

    [Fact]
    public void Agent_text_lists_refs_and_what_changed()
    {
        var before = Sample();
        var after = before with { Elements = before.Elements.Append(El("e7", "dialog", "New todo")).ToList(), Dialog = "New todo" };
        var text = SnapshotText.ForAgent(after, before);
        Assert.Contains("e1", text);
        Assert.Contains("New todo", text);
    }

    [Fact]
    public void Driver_json_parses_into_a_snapshot()
    {
        var json = JsonNode.Parse("""
            { "url": "https://app.example.com/", "title": "T", "dialog": null,
              "regions": [{ "key": "r1", "kind": "form", "name": "Login" }],
              "elements": [{ "ref": "e1", "role": "textbox", "name": "Email", "tag": "input", "type": "email",
                             "value": "a@b.c", "sensitive": false, "disabled": false, "region": "r1", "inView": true }],
              "headings": ["Welcome"], "alerts": [], "aria": "Welcome", "total": 1 }
            """);
        var s = PageSnapshot.Parse(json)!;
        Assert.Equal("Email", s.Find("e1")!.Name);
        Assert.Equal("email", s.Elements[0].Type);
        Assert.Equal("Welcome", s.Aria);
    }

    // ── Toolbox (the MCP tools) ─────────────────────────────────────

    private sealed class FakeDriver : IBrowserDriver
    {
        public readonly List<DriverCommand> Sent = new();
        /// <summary>The page after each action; the sample page when null.</summary>
        public PageSnapshot? After;
        /// <summary>An action on this ref fails, as a covered control would.</summary>
        public string? FailOn;
        /// <summary>An action on one of these refs redraws the named chart; with a picture when the bytes are set.</summary>
        public readonly Dictionary<string, (string Label, byte[]? Picture)> Redraws = new();
        public bool IsAlive => true;
        public Task<DriverResult> SendAsync(DriverCommand command, CancellationToken ct = default)
        {
            Sent.Add(command);
            if (FailOn is not null && command.Ref == FailOn)
                return Task.FromResult(new DriverResult(false, After ?? Sample(), null, "The element did not respond in time."));
            if (command.Op == "screenshot") return Task.FromResult(new DriverResult(true, null, null, null, new byte[] { 0xFF, 0xD8, 0xFF }));
            if (command.Ref is { } r && Redraws.TryGetValue(r, out var rd))
                return Task.FromResult(new DriverResult(true, After ?? Sample(), null, null, rd.Picture,
                    Drawn: new DrawnChange(new[] { new DrawnArea(rd.Label, true) }, rd.Picture is null ? "many" : null)));
            return Task.FromResult(new DriverResult(true, After ?? Sample(), null, null));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Sections without recordings: what the tools asked for, in order.</summary>
    private sealed class FakeSections : ISectionControl
    {
        public readonly List<string> Log = new();
        public int Events;
        private int _next;
        public LiveSection? Current { get; private set; }
        public int RecordedEvents() => Events;

        public Task<LiveSection> OpenAsync(string area, string intent, CancellationToken ct) => Task.FromResult(Open(area, intent, 1));

        public Task CloseAsync(AutoLearnSectionOutcome outcome, string? summary, string? learned, string? note, CancellationToken ct)
        {
            if (Current is { } c) Log.Add($"close {c.Area}: {c.Intent} #{c.Part} {outcome} actions={c.Actions}");
            Current = null;
            return Task.CompletedTask;
        }

        public async Task<LiveSection> RolloverAsync(string reason, CancellationToken ct)
        {
            var c = Current!;
            await CloseAsync(AutoLearnSectionOutcome.CutShort, null, null, reason, ct);
            Events = 0;
            return Open(c.Area, c.Intent, c.Part + 1);
        }

        public async Task<T> OutsideRecordingAsync<T>(string why, Func<CancellationToken, Task<T>> work, CancellationToken ct)
        {
            var cur = Current;
            if (cur is not null) await CloseAsync(AutoLearnSectionOutcome.CutShort, null, null, why, ct);
            Log.Add($"outside {why}");
            try { return await work(ct); }
            finally { if (cur is not null && !ReopenFails) Open(cur.Area, cur.Intent, cur.Part + 1); }
        }

        /// <summary>The next part cannot be opened after the work (the real recorder then leaves the section closed).</summary>
        public bool ReopenFails;

        public void NoteSetup(string line) => Log.Add($"setup {line}");

        private LiveSection Open(string area, string intent, int part)
        {
            Log.Add($"open {area}: {intent} #{part}");
            Current = new LiveSection { SectionId = Guid.NewGuid(), Ordinal = _next++, Area = area, Intent = intent, Part = part, RecordingId = Guid.NewGuid() };
            return Current;
        }
    }

    /// <summary>Runs functions without a browser; notes whether a section was recording at the time.</summary>
    private sealed class FakeTester(FakeSections sections) : IFunctionTester
    {
        public bool Pass = true;
        public readonly List<(string Signature, string Name, string Args, bool Recording)> Runs = new();
        public Task<FunctionTestOutcome> TestAsync(Signature signature, IReadOnlyList<Signature>? dependencies, string name, string argsJson,
            CdpTarget target, CancellationToken ct = default)
        {
            Runs.Add((signature.Name, name, argsJson, sections.Current is not null));
            return Task.FromResult(Pass
                ? new FunctionTestOutcome(true, name.StartsWith("Get") ? "[\"order 1\"]" : null, null, null, null, 40, "https://app.example.com/todos", "Todos", "")
                : new FunctionTestOutcome(false, null, "RuntimeError", "locator.click: Timeout 5000ms exceeded.", "", 5000, "https://app.example.com/todos", "Todos", ""));
        }
    }

    private sealed record Kit(AutoLearnToolbox Box, LiveRun Run, string Token, FakeDriver Driver, FakeSections Sections, InMemoryExecutionRegistry Feed, FakeTester Tester)
    {
        public Task<ToolReply> Call(string tool, JsonObject? args = null) => Box.CallAsync(Run.RunId, Token, tool, args);
        public Task<ToolReply> Click(string r) => Call("click", new JsonObject { ["ref"] = r });
        public Task<ToolReply> Begin(string area = "Todo list", string intent = "Add a todo")
            => Call("begin_section", new JsonObject { ["area"] = area, ["intent"] = intent });
    }

    private static async Task<Kit> Toolbox(SectionLimits? limits = null, bool looked = true)
    {
        var live = new AutoLearnLive();
        var feed = new InMemoryExecutionRegistry();
        var run = live.Begin(Guid.NewGuid(), Guid.NewGuid(), Origins);
        run.Deadline = DateTime.UtcNow.AddMinutes(10);
        var driver = new FakeDriver();
        var sections = new FakeSections();
        run.Driver = driver;
        run.Sections = sections;
        if (limits is not null) run.Limits = limits;
        var token = live.BeginCall(run, Guid.NewGuid());
        feed.Reset(run.RunId);
        var tester = new FakeTester(sections);
        var kit = new Kit(new AutoLearnToolbox(live, feed, tester), run, token, driver, sections, feed, tester);
        if (looked) { await kit.Call("snapshot"); driver.Sent.Clear(); }
        return kit;
    }

    [Fact]
    public void Tool_list_has_the_browser_and_section_tools()
    {
        var names = AutoLearnToolbox.Tools().OfType<JsonObject>().Select(t => t["name"]!.GetValue<string>()).ToList();
        Assert.Equal(new[] { "snapshot", "begin_section", "end_section", "stop_exploring", "click", "hover", "type", "press",
                             "select", "drag", "act", "screenshot", "scroll", "navigate", "back", "wait", "use_function" }, names);
        Assert.DoesNotContain("finish", names);
        Assert.All(AutoLearnToolbox.Tools().OfType<JsonObject>(), t => Assert.Equal("object", t["inputSchema"]!["type"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_wrong_token_gets_nothing()
    {
        var k = await Toolbox();
        var r = await k.Box.CallAsync(k.Run.RunId, "not-the-token", "click", new JsonObject { ["ref"] = "e1" });
        Assert.True(r.IsError);
        Assert.Empty(k.Driver.Sent);
    }

    [Fact]
    public async Task Looking_works_any_time_but_acting_needs_a_section()
    {
        var k = await Toolbox(looked: false);
        Assert.False((await k.Call("snapshot")).IsError);
        var r = await k.Click("e1");
        Assert.True(r.IsError);
        Assert.Contains("begin_section", r.Text);
        Assert.Equal(new[] { "observe" }, k.Driver.Sent.Select(c => c.Op));
    }

    [Fact]
    public async Task A_destructive_click_runs_inside_its_section()
    {
        var k = await Toolbox();
        Assert.False((await k.Begin("Todo list", "Delete everything")).IsError);
        var r = await k.Click("e2");   // "Delete all"
        Assert.False(r.IsError);
        Assert.Equal(new[] { "click" }, k.Driver.Sent.Select(c => c.Op));
        Assert.Equal(1, k.Sections.Current!.Actions);
    }

    [Fact]
    public async Task A_section_past_its_size_limit_continues_in_a_new_part()
    {
        var k = await Toolbox(new SectionLimits(2, TimeSpan.FromMinutes(5), 1_000));
        await k.Begin();
        Assert.False((await k.Click("e1")).IsError);
        Assert.False((await k.Click("e1")).IsError);
        var third = await k.Click("e1");   // over the limit: split first, then act
        Assert.False(third.IsError);
        Assert.Contains("part 2", third.Text);
        Assert.Equal(3, k.Driver.Sent.Count);
        Assert.Equal(new[] { "open Todo list: Add a todo #1", "close Todo list: Add a todo #1 CutShort actions=2", "open Todo list: Add a todo #2" },
            k.Sections.Log);
        Assert.Equal(1, k.Sections.Current!.Actions);
    }

    [Fact]
    public async Task Many_recorded_events_split_a_section_too()
    {
        var k = await Toolbox(new SectionLimits(50, TimeSpan.FromMinutes(5), 100));
        await k.Begin();
        k.Sections.Events = 150;
        await k.Click("e1");
        Assert.Equal(2, k.Sections.Current!.Part);
    }

    [Fact]
    public async Task Ending_a_section_ends_the_turn()
    {
        var k = await Toolbox();
        await k.Begin();
        await k.Click("e1");
        var r = await k.Call("end_section", new JsonObject { ["outcome"] = "learned", ["summary"] = "Added it.", ["learned"] = "A toast shows." });
        Assert.False(r.IsError);
        Assert.True(k.Run.Call!.Finished.Task.IsCompleted);
        Assert.Null(k.Sections.Current);
        Assert.Contains("close Todo list: Add a todo #1 Learned actions=1", k.Sections.Log);
        Assert.True((await k.Click("e1")).IsError);
        Assert.Single(k.Driver.Sent);
    }

    [Fact]
    public async Task Starting_a_section_closes_the_open_one()
    {
        var k = await Toolbox();
        await k.Begin("Todo list", "Add a todo");
        await k.Begin("Filters", "Show completed only");
        Assert.Equal("close Todo list: Add a todo #1 CutShort actions=0", k.Sections.Log[1]);
        Assert.Equal("Filters", k.Sections.Current!.Area);
    }

    [Fact]
    public async Task Stop_exploring_ends_the_run_early()
    {
        var k = await Toolbox();
        await k.Begin();
        var r = await k.Call("stop_exploring", new JsonObject { ["reason"] = "Everything is tried." });
        Assert.False(r.IsError);
        Assert.Equal("Everything is tried.", k.Run.CoveredReason);
        Assert.Null(k.Sections.Current);
        Assert.True(k.Run.Call!.Finished.Task.IsCompleted);
    }

    [Fact]
    public async Task After_the_deadline_nothing_new_starts()
    {
        var k = await Toolbox();
        await k.Begin();
        k.Run.Deadline = DateTime.UtcNow.AddSeconds(-1);
        Assert.Contains("time", (await k.Click("e1")).Text);
        Assert.True((await k.Begin("Filters", "Show completed")).IsError);
        Assert.Empty(k.Driver.Sent);
        // Looking and closing still work, so the agent can say what it learned.
        Assert.False((await k.Call("snapshot")).IsError);
        Assert.False((await k.Call("end_section", new JsonObject { ["outcome"] = "partial", ["summary"] = "s", ["learned"] = "l" })).IsError);
    }

    [Fact]
    public async Task The_ledger_learns_from_the_tools()
    {
        var k = await Toolbox();
        await k.Begin();
        await k.Click("e1");
        Assert.DoesNotContain(k.Run.Ledger.Untried(), u => u.Contains("Add todo"));
        Assert.Contains(k.Run.Ledger.Untried(), u => u.Contains("Delete all"));
    }

    [Fact]
    public async Task The_feed_names_the_control_the_agent_acted_on()
    {
        var k = await Toolbox();
        await k.Begin();
        // After the click the refs mean other controls (a dialog closed, the page re-rendered).
        k.Driver.After = Page(els: new[] { El("e1", "link", "Stats") });
        await k.Click("e1");
        var line = Assert.Single(k.Feed.GetLog(k.Run.RunId), l => l.Contains("\"type\":\"tool\"") && l.Contains("\"tool\":\"click\""));
        var args = JsonNode.Parse(line[AutoLearnFeed.Prefix.Length..])!["args"]!.GetValue<string>();
        Assert.Equal("button \"Add todo\"", args);
    }

    [Fact]
    public void The_agent_prompt_carries_the_ledger_and_the_time_left()
    {
        var run = AutoLearnRun.Start(Guid.NewGuid(), Guid.NewGuid(), "https://app.example.com/", "[]", 10, "the settings page");
        var text = AutoLearnEngine.AgentPrompt(run, Origins, Sample(), TimeSpan.FromMinutes(7.4), "Sections so far: none yet.");
        Assert.Contains("about 7 minute(s)", text);
        Assert.Contains("e1 button \"Add todo\"", text);          // the page comes with the prompt: no snapshot turn
        Assert.Contains("Call begin_section next", text);
        Assert.Contains("Start with snapshot", AutoLearnEngine.AgentPrompt(run, Origins, null, TimeSpan.FromMinutes(3), ""));
        Assert.Contains("the settings page", text);
        Assert.Contains("https://app.example.com/todos", text);
        Assert.Contains("Sections so far: none yet.", text);
        Assert.DoesNotContain("unsafe", AutoLearnEngine.AgentSystemPrompt);
        Assert.Contains("begin_section", AutoLearnEngine.AgentSystemPrompt);
    }

    // ── Bridge agent stream ─────────────────────────────────────────

    [Fact]
    public void Bridge_stream_maps_events_and_the_final_usage()
    {
        var st = new AgentStreamState();
        var events = new[]
        {
            """{"type":"text","text":"Taking a snapshot."}""",
            """{"type":"tool_use","name":"mcp__mazda__click","input":{"ref":"e1"}}""",
            """{"type":"tool_result","text":"Page: …","isError":false}""",
            """{"type":"result","ok":true,"isError":false,"subtype":"success","text":"Done.","turns":7,"usage":{"inputTokens":10,"cacheReadTokens":200,"cacheWriteTokens":30,"outputTokens":40,"thinkingTokens":0,"costUsd":0.0123,"models":[{"id":"claude-sonnet-5-5","outputTokens":40}]}}""",
        }.SelectMany(l => AgentStream.Read(l, st)).ToList();

        Assert.Equal(new[] { "text", "tool", "tool_result" }, events.Select(e => e.Type));
        Assert.Equal("click", events[1].Tool);
        Assert.True(st.Ok);
        Assert.Equal(7, st.Turns);
        Assert.Equal(0.0123m, st.Usage!.ReportedCostUsd);
        Assert.Equal(200, st.Usage.CacheReadTokens);
        Assert.Equal("claude-sonnet-5-5", st.Usage.ResolvedModel);
    }

    [Fact]
    public void Bridge_stream_reports_running_out_of_turns()
    {
        var st = new AgentStreamState();
        _ = AgentStream.Read("""{"type":"result","ok":false,"isError":true,"subtype":"error_max_turns","turns":50}""", st).ToList();
        Assert.False(st.Ok);
        Assert.Contains("turns", st.Error);
    }

    // ── Driver spec ─────────────────────────────────────────────────

    [Fact]
    public void Driver_spec_attaches_to_the_tab_and_reads_commands()
    {
        var spec = DriverScriptBuilder.Build(new Mazda.Application.Common.Abstractions.CdpTarget(9222, "ABC123"), Origins);
        Assert.Contains("__mzPickPage(browser, ", spec);
        Assert.Contains("ABC123", spec);
        Assert.Contains("MZ_CMD_DIR", spec);
        Assert.Contains("MAZDA_STOP_FILE", spec);
        Assert.Contains("'cmd-' + next + '.json'", spec);
        Assert.Contains("__MZ_DRV__ ", spec);
        Assert.Contains("__mzSettle", spec);
        Assert.Contains("mzDriverObserve", spec);
        Assert.DoesNotContain("setAttribute", spec);   // the driver never marks the page
    }

    [Fact]
    public void Driver_spec_accepts_dialogs_and_keeps_the_tab_on_the_app()
    {
        var spec = DriverScriptBuilder.Build(new Mazda.Application.Common.Abstractions.CdpTarget(9222, "ABC123"), new[] { "https://App.example.com/" });
        Assert.Contains("const ALLOWED: string[] = [\"https://app.example.com\"];", spec);
        Assert.Contains("d.accept(d.defaultValue())", spec);
        Assert.DoesNotContain("d.dismiss()", spec);
        Assert.Contains("Mazda brought the tab back", spec);
        // The page source starts with comments: a bare "return " + source would return undefined.
        Assert.Contains("new Function('return (\\n' + \"", spec);
        Assert.Contains("prev: withPrev ? prev : []", spec);
        // The chart watch: compiled like the page function, and not used for scroll or navigation.
        Assert.Contains("const WATCH: any = new Function('return (\\n' + \"", spec);
        Assert.Contains("mzWatchArm", spec);
        // Screenshots are plain copies of the screen, cropped in Node: a clip or a scale makes Chrome
        // re-render the page under an emulated viewport, which the user sees as the page shrinking.
        Assert.DoesNotContain("clip:", spec);
        Assert.Contains("__mzImg.PNG.sync.read", spec);
        Assert.Contains("const WATCHED = ['click', 'hover', 'type', 'press', 'select', 'drag'];", spec);
        Assert.DoesNotContain("getContext('2d')", DriverScriptBuilder.WatchSource.Replace("o.getContext('2d'", ""));   // only on its own canvas
        Assert.Contains("p.close()", spec);
    }

    [Fact]
    public void Driver_answers_parse()
    {
        var ok = BrowserDriver.ParseAnswer(JsonNode.Parse("""{"n":3,"ok":true,"snapshot":{"url":"https://a.b/","elements":[]},"note":null}""")!.AsObject());
        Assert.Equal(3, ok!.Value.N);
        Assert.True(ok.Value.Result.Ok);
        Assert.Equal("https://a.b/", ok.Value.Result.Snapshot!.Url);
        var bad = BrowserDriver.ParseAnswer(JsonNode.Parse("""{"n":4,"ok":false,"error":"Unknown ref"}""")!.AsObject());
        Assert.False(bad!.Value.Result.Ok);
        Assert.Equal("Unknown ref", bad.Value.Result.Error);
        var shot = BrowserDriver.ParseAnswer(JsonNode.Parse("""{"n":5,"ok":true,"shot":"/tmp/x/shot-5.jpg"}""")!.AsObject());
        Assert.True(shot!.Value.Result.Ok);
        Assert.Null(shot.Value.Result.Snapshot);
        Assert.Equal("/tmp/x/shot-5.jpg", shot.Value.Shot);
    }

    [Fact]
    public void Drag_and_drop_commands_carry_both_ends()
    {
        var cmd = BrowserDriver.ToJson(new DriverCommand("drag", Ref: "e1", To: "e3"));
        Assert.Equal("e3", cmd["to"]!.GetValue<string>());
        var byText = AutoLearnToolbox.ToCommand("drag", new JsonObject { ["ref"] = "e1", ["to_text"] = "Drop a column here" })!;
        Assert.Equal("Drop a column here", byText.ToText);
        Assert.Equal("Drop a column here", BrowserDriver.ToJson(byText)["toText"]!.GetValue<string>());
    }

    [Fact]
    public void A_drag_needs_a_known_place_to_drop()
    {
        Assert.Null(DriverSafety.Check(new DriverCommand("drag", Ref: "e1", To: "e3"), Sample(), Origins));
        Assert.Null(DriverSafety.Check(new DriverCommand("drag", Ref: "e1", ToText: "Dimensions"), Sample(), Origins));
        Assert.Contains("where to drop", DriverSafety.Check(new DriverCommand("drag", Ref: "e1"), Sample(), Origins));
        Assert.Contains("no e99", DriverSafety.Check(new DriverCommand("drag", Ref: "e1", To: "e99"), Sample(), Origins));
        Assert.NotNull(DriverSafety.Check(new DriverCommand("drag", Ref: "e1", To: "e1"), Sample(), Origins));
        Assert.NotNull(DriverSafety.Check(new DriverCommand("drag", To: "e3"), Sample(), Origins));
    }

    [Fact]
    public void Icon_only_controls_popups_and_covered_ones_reach_the_agent()
    {
        var json = JsonNode.Parse("""
            { "url": "https://app.example.com/", "title": "T", "popup": "Add card", "covered": 41,
              "regions": [{ "key": "r1", "kind": "menu", "name": "Add card" }],
              "elements": [
                { "ref": "e1", "role": "clickable", "name": "", "tag": "morva-icons", "region": "r1", "inView": true,
                  "hint": "morva icons, chart icon", "pos": "2/5" },
                { "ref": "e2", "role": "item", "name": "Product group", "tag": "div", "region": "r1", "inView": true, "draggable": true }],
              "headings": [], "alerts": [], "aria": "", "total": 2 }
            """);
        var s = PageSnapshot.Parse(json)!;
        Assert.Equal("Add card", s.Popup);
        Assert.Equal(41, s.Covered);
        Assert.Equal("e1 clickable (icon: morva icons, chart icon) [2/5]", SnapshotText.Line(s.Elements[0]));
        Assert.Equal("e2 item \"Product group\" (draggable)", SnapshotText.Line(s.Elements[1]));
        var text = SnapshotText.ForAgent(s, null);
        Assert.Contains("A menu or popup is open: \"Add card\"", text);
        Assert.Contains("41 controls are not listed", text);
        Assert.Contains("menu \"Add card\" opened", SnapshotText.Diff(s with { Popup = null }, s));
    }

    [Fact]
    public async Task A_screenshot_is_an_image_that_needs_no_section_and_keeps_the_refs()
    {
        var k = await Toolbox();
        var r = await k.Call("screenshot", new JsonObject { ["ref"] = "e1" });
        Assert.False(r.IsError);
        Assert.NotNull(r.Image);
        Assert.Contains("button \"Add todo\"", r.Text);
        Assert.Null(k.Sections.Current);
        // The refs of the snapshot before still work.
        Assert.False((await k.Begin()).IsError);
        Assert.False((await k.Click("e1")).IsError);
        Assert.Equal(new[] { "screenshot", "click" }, k.Driver.Sent.Select(c => c.Op));
    }

    // ── Compact results and act ─────────────────────────────────────

    [Fact]
    public void After_an_action_only_what_changed_is_shown()
    {
        var before = Sample() with { Aria = "Todos\nBuy milk" };
        var els = before.Elements.Where(e => e.Ref != "e2").Select(e => e.Ref == "e3" ? e with { Value = "Mazda test 1" } : e)
            .Append(El("e7", "button", "Undo")).ToList();
        var after = before with { Elements = els, Aria = "Todos\nBuy milk\nMazda test 1 added" };
        var text = SnapshotText.AfterAction(after, before);
        Assert.Contains("New controls:", text);
        Assert.Contains("e7 button \"Undo\"", text);
        Assert.Contains("Updated:", text);
        Assert.Contains("e3 textbox \"Title\" value=\"Mazda test 1\"", text);
        Assert.Contains("Gone: e2", text);
        Assert.Contains("Mazda test 1 added", text);
        Assert.DoesNotContain("Buy milk", text);                 // old text is not repeated
        Assert.DoesNotContain("e6 link", text);                  // unchanged controls are not repeated
        Assert.DoesNotContain("Page:", text);                    // same page
        Assert.Contains("Nothing else changed", SnapshotText.AfterAction(before, before));
    }

    [Fact]
    public void A_new_page_gets_the_whole_listing()
    {
        var before = Sample();
        var moved = before with { Url = "https://app.example.com/settings" };
        Assert.Contains("e6 link \"Sign out\"", SnapshotText.AfterAction(moved, before));
        var filtered = before with { Url = "https://app.example.com/todos?done=1" };
        Assert.DoesNotContain("e6 link", SnapshotText.AfterAction(filtered, before));   // a query is the same page
        var many = before with { Elements = Enumerable.Range(100, SnapshotText.AfterNewCap + 1).Select(i => El("e" + i, "button", "B" + i)).ToList() };
        Assert.Contains("e100 button", SnapshotText.AfterAction(many, before));
        Assert.Contains("Page:", SnapshotText.AfterAction(many, before));
    }

    [Fact]
    public async Task Act_runs_its_steps_in_order_inside_the_section()
    {
        var k = await Toolbox();
        Assert.False((await k.Begin("Todo list", "Add a todo")).IsError);
        var r = await k.Call("act", new JsonObject
        {
            ["steps"] = new JsonArray(
                new JsonObject { ["action"] = "type", ["ref"] = "e3", ["text"] = "Mazda test 1" },
                new JsonObject { ["action"] = "click", ["ref"] = "e1" }),
        });
        Assert.False(r.IsError);
        Assert.Contains("1. type textbox \"Title\" ← \"Mazda test 1\": done.", r.Text);
        Assert.Contains("2. click button \"Add todo\": done.", r.Text);
        Assert.Equal(new[] { "type", "click" }, k.Driver.Sent.Select(c => c.Op));
        Assert.Equal(2, k.Sections.Current!.Actions);
    }

    [Fact]
    public async Task Act_stops_at_the_first_failed_step()
    {
        var k = await Toolbox();
        await k.Begin();
        k.Driver.FailOn = "e1";
        var r = await k.Call("act", new JsonObject
        {
            ["steps"] = new JsonArray(
                new JsonObject { ["action"] = "click", ["ref"] = "e1" },
                new JsonObject { ["action"] = "click", ["ref"] = "e2" },
                new JsonObject { ["action"] = "click", ["ref"] = "e6" }),
        });
        Assert.True(r.IsError);
        Assert.Contains("1. click button \"Add todo\": failed.", r.Text);
        Assert.Contains("The other 2 step(s) were not run.", r.Text);
        Assert.Equal(new[] { "click" }, k.Driver.Sent.Select(c => c.Op));
    }

    [Fact]
    public async Task Act_needs_a_section_and_known_actions()
    {
        var k = await Toolbox();
        var noSection = await k.Call("act", new JsonObject { ["steps"] = new JsonArray(new JsonObject { ["action"] = "click", ["ref"] = "e1" }) });
        Assert.True(noSection.IsError);
        Assert.Contains("begin_section", noSection.Text);
        await k.Begin();
        var nav = await k.Call("act", new JsonObject { ["steps"] = new JsonArray(new JsonObject { ["action"] = "navigate" }) });
        Assert.True(nav.IsError);
        Assert.True((await k.Call("act", new JsonObject { ["steps"] = new JsonArray() })).IsError);
        Assert.Empty(k.Driver.Sent);
    }

    [Fact]
    public async Task A_turn_that_starts_on_a_known_page_can_act_without_a_snapshot()
    {
        var k = await Toolbox(looked: false);
        k.Run.Call!.Last = Sample();    // what the engine does when it starts a turn
        await k.Begin();
        Assert.False((await k.Click("e1")).IsError);
        Assert.Equal(new[] { "click" }, k.Driver.Sent.Select(c => c.Op));
    }

    [Theory]
    [InlineData(null, 1, 2)]   // an older bridge: its default of 2 slots
    [InlineData(1, 1, 2)]
    [InlineData(2, 1, 2)]
    [InlineData(3, 2, 3)]
    [InlineData(4, 3, 4)]
    [InlineData(16, 3, 4)]     // capped
    public void Analyses_leave_one_bridge_slot_for_the_agent_while_exploring(int? slots, int exploring, int after)
        => Assert.Equal((exploring, after), AnalysisQueue.WorkersFor(slots));

    // ── Charts an action redrew ─────────────────────────────────────

    [Fact]
    public void After_action_names_the_redrawn_chart()
    {
        var page = Sample();
        var one = SnapshotText.AfterAction(page, page, null, new DrawnChange(new[] { new DrawnArea("Sales by city", true) }, null), picture: true);
        Assert.Contains("Changed: only what is drawn (below)", one);
        Assert.Contains("Redrawn: the chart «Sales by city» (a picture of just that is attached).", one);
        Assert.DoesNotContain("nothing visible", one);
        var many = SnapshotText.AfterAction(page, page, null,
            new DrawnChange(new[] { new DrawnArea("A", true), new DrawnArea("B", true), new DrawnArea(null, true) }, "many"));
        Assert.Contains("Redrawn: 3 charts: «A», «B», (untitled) (a layout change, so no picture", many);
        var far = SnapshotText.Redrawn(new DrawnChange(new[] { new DrawnArea("Far", false) }, "offscreen"), false);
        Assert.Contains("off screen", far);
        Assert.Null(SnapshotText.Redrawn(null, false));
    }

    [Fact]
    public async Task An_action_that_redraws_a_chart_returns_its_picture()
    {
        var k = await Toolbox();
        await k.Begin();
        k.Driver.Redraws["e1"] = ("Sales by city", new byte[] { 0xFF, 0xD8, 1 });
        var r = await k.Click("e1");
        Assert.False(r.IsError);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 1 }, r.Image);
        Assert.Contains("Redrawn: the chart «Sales by city»", r.Text);
        var plain = await k.Click("e2");
        Assert.Null(plain.Image);
        Assert.DoesNotContain("Redrawn", plain.Text);
    }

    [Fact]
    public async Task Act_returns_one_picture_from_the_last_redraw()
    {
        var k = await Toolbox();
        await k.Begin();
        k.Driver.Redraws["e1"] = ("First", new byte[] { 1 });
        k.Driver.Redraws["e2"] = ("Second", new byte[] { 2 });
        var r = await k.Call("act", new JsonObject
        {
            ["steps"] = new JsonArray(
                new JsonObject { ["action"] = "click", ["ref"] = "e1" },
                new JsonObject { ["action"] = "click", ["ref"] = "e2" },
                new JsonObject { ["action"] = "click", ["ref"] = "e6" }),
        });
        Assert.False(r.IsError);
        Assert.Equal(new byte[] { 2 }, r.Image);
        Assert.Contains("Redrawn: 2 charts: «First», «Second»", r.Text);
    }

    [Fact]
    public void Driver_answers_carry_redrawn_charts()
    {
        var a = BrowserDriver.ParseAnswer(JsonNode.Parse("""
            {"n":7,"ok":true,"snapshot":{"url":"https://a.b/","elements":[]},
             "drawn":{"areas":[{"label":"Sales","on":true},{"label":"","on":false}],"why":"many"},"shot":"/tmp/x/shot-7.jpg"}
            """)!.AsObject());
        var d = a!.Value.Result.Drawn!;
        Assert.Equal(2, d.Areas.Count);
        Assert.Equal(new DrawnArea("Sales", true), d.Areas[0]);
        Assert.Equal(new DrawnArea(null, false), d.Areas[1]);
        Assert.Equal("many", d.Why);
        Assert.Equal("/tmp/x/shot-7.jpg", a.Value.Shot);
        Assert.Null(BrowserDriver.ParseAnswer(JsonNode.Parse("""{"n":8,"ok":true,"drawn":null}""")!.AsObject())!.Value.Result.Drawn);
    }

    // ── use_function: the functions Mazda already has elsewhere in the app ──

    private static async Task<(Kit Kit, FakeTester Tester)> WithFunctions()
    {
        var k = await Toolbox();
        var orders = WorkspaceTests.Sig("Orders", null, "AddOrder", "GetOrders");
        var customers = WorkspaceTests.Sig("Customers", null, "AddCustomer");
        k.Run.Usable = new UsableCatalogue(new[]
        {
            new UsableSignature(orders, Array.Empty<Signature>(), "Orders", "Shop › Sales", 0),
            new UsableSignature(customers, Array.Empty<Signature>(), "Customers", "Shop › Sales", 0),
        });
        k.Run.Target = new CdpTarget(9222, "tab-1");
        return (k, k.Tester);
    }

    private static JsonObject Use(string name, JsonObject? args = null)
        => new() { ["name"] = name, ["args"] = args ?? new JsonObject() };

    [Fact]
    public async Task A_function_runs_without_a_section_and_is_not_recorded()
    {
        var (k, tester) = await WithFunctions();
        var r = await k.Call("use_function", Use("Orders.AddOrder", new JsonObject { ["index"] = 2 }));

        Assert.False(r.IsError, r.Text);
        Assert.Equal(("Orders", "AddOrder", "{\"index\":2}", false), Assert.Single(tester.Runs));
        Assert.Contains("Orders.AddOrder", r.Text);
        Assert.Contains("Not recorded.", r.Text);
        // No section was opened for it, and the next recording will say where it started from.
        Assert.Equal(new[] { "outside run Orders.AddOrder", "setup Orders.AddOrder({\"index\":2})" }, k.Sections.Log);
        Assert.Equal(new[] { "front", "observe" }, k.Driver.Sent.Select(c => c.Op));
        Assert.Contains("Existing functions used so far (not recorded): Orders.AddOrder", k.Run.Ledger.Describe());
        Assert.Contains("\"type\":\"function-run\"", string.Join("\n", k.Feed.GetLog(k.Run.RunId)));
    }

    [Fact]
    public async Task An_open_section_is_split_around_the_function()
    {
        var (k, tester) = await WithFunctions();
        await k.Begin("Order page", "Change an order's status");
        await k.Click("e1");
        var r = await k.Call("use_function", Use("AddOrder"));   // a bare name that only one signature has

        Assert.False(r.IsError, r.Text);
        Assert.False(Assert.Single(tester.Runs).Recording);
        Assert.Contains("part 2", r.Text);
        Assert.Equal(new[]
        {
            "open Order page: Change an order's status #1",
            "close Order page: Change an order's status #1 CutShort actions=1",
            "outside run Orders.AddOrder",
            "setup Orders.AddOrder({})",
            "open Order page: Change an order's status #2",
        }, k.Sections.Log);
    }

    [Fact]
    public async Task A_section_that_cannot_go_on_still_reports_what_the_function_did()
    {
        var (k, tester) = await WithFunctions();
        k.Sections.ReopenFails = true;
        await k.Begin("Order page", "Change an order's status");
        var r = await k.Call("use_function", Use("AddOrder"));

        Assert.False(r.IsError, r.Text);
        Assert.Single(tester.Runs);
        Assert.Contains("begin a new one", r.Text);
        Assert.Null(k.Sections.Current);
    }

    [Fact]
    public async Task A_function_that_only_reads_sets_nothing_up()
    {
        var (k, tester) = await WithFunctions();
        var r = await k.Call("use_function", Use("Orders.GetOrders"));
        Assert.False(r.IsError, r.Text);
        Assert.Contains("Returned: [\"order 1\"]", r.Text);
        Assert.Equal(new[] { "outside run Orders.GetOrders" }, k.Sections.Log);
    }

    [Fact]
    public async Task Unknown_names_and_bad_arguments_run_nothing()
    {
        var (k, tester) = await WithFunctions();

        var unknown = await k.Call("use_function", Use("Orders.DeleteOrder"));
        Assert.True(unknown.IsError);
        Assert.Contains("Orders has no function named DeleteOrder. It has: Orders.AddOrder, Orders.GetOrders.", unknown.Text);

        var bad = await k.Call("use_function", Use("Orders.AddOrder", new JsonObject { ["colour"] = "red" }));
        Assert.True(bad.IsError);
        Assert.Contains("was not run", bad.Text);

        Assert.Empty(tester.Runs);
        Assert.Empty(k.Sections.Log);
    }

    [Fact]
    public async Task A_function_that_throws_says_so_and_sets_nothing_up()
    {
        var (k, tester) = await WithFunctions();
        tester.Pass = false;
        var r = await k.Call("use_function", Use("Orders.AddOrder"));
        Assert.True(r.IsError);
        Assert.Contains("threw", r.Text);
        Assert.DoesNotContain(k.Sections.Log, l => l.StartsWith("setup"));
        Assert.DoesNotContain("Existing functions used", k.Run.Ledger.Describe());
    }

    [Fact]
    public async Task No_functions_after_the_deadline_or_when_the_app_has_none()
    {
        var (k, tester) = await WithFunctions();
        k.Run.Deadline = DateTime.UtcNow.AddSeconds(-1);
        Assert.Contains("time for exploring is up", (await k.Call("use_function", Use("Orders.AddOrder"))).Text);

        var plain = await Toolbox();
        Assert.Contains("no functions elsewhere", (await plain.Call("use_function", Use("Orders.AddOrder"))).Text);
        Assert.Empty(tester.Runs);
    }

    [Fact]
    public void The_prompt_lists_usable_functions_nearest_first_within_its_budget()
    {
        var near = WorkspaceTests.Sig("Orders", null, "AddOrder", "GetOrders");
        var far = WorkspaceTests.Sig("Settings", null, "SaveSettings", "GetSettings");
        var usable = new UsableCatalogue(new[]
        {
            new UsableSignature(near, Array.Empty<Signature>(), "Orders", "Shop › Sales", 0),
            new UsableSignature(far, Array.Empty<Signature>(), "Settings", "Shop › Admin", 2),
        });

        var full = usable.Describe();
        Assert.Contains("Orders (in Shop › Sales):", full);
        Assert.Contains("- Orders.AddOrder(index?: integer) — acts: AddOrder on Orders.", full);
        Assert.Contains("- Orders.GetOrders(index?: integer) — reads: GetOrders on Orders.", full);
        Assert.True(full.IndexOf("Orders.AddOrder", StringComparison.Ordinal) < full.IndexOf("Settings.SaveSettings", StringComparison.Ordinal));

        // Too small for both: the far one keeps only its names, then only a count.
        var tight = usable.Describe(full.IndexOf("Settings (in", StringComparison.Ordinal) + 70);
        Assert.Contains("Orders.AddOrder(", tight);
        Assert.Contains("Settings (in Shop › Admin): SaveSettings, GetSettings", tight);
        Assert.Contains("1 more signature", usable.Describe(full.IndexOf("Settings (in", StringComparison.Ordinal) + 5));

        var run = AutoLearnRun.Start(Guid.NewGuid(), Guid.NewGuid(), "https://app.example.com/", "[]", 5, null);
        var prompt = AutoLearnEngine.AgentPrompt(run, Origins, Sample(), TimeSpan.FromMinutes(5), "Sections so far: none yet.", full);
        Assert.Contains("Mazda functions you can use", prompt);
        Assert.DoesNotContain("Mazda functions you can use", AutoLearnEngine.AgentPrompt(run, Origins, Sample(), TimeSpan.FromMinutes(5), ""));

        // A focus does not forbid making what it needs with those functions.
        var focused = AutoLearnRun.Start(Guid.NewGuid(), Guid.NewGuid(), "https://app.example.com/", "[]", 5, "Order details only");
        Assert.Contains("is setting up,\n  not exploring", AutoLearnEngine.AgentPrompt(focused, Origins, Sample(), TimeSpan.FromMinutes(5), "", full).Replace("\r", ""));
        Assert.DoesNotContain("is setting up", AutoLearnEngine.AgentPrompt(focused, Origins, Sample(), TimeSpan.FromMinutes(5), ""));
    }
}
