using Microsoft.Extensions.DependencyInjection;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Common.Usage;
using Mazda.Application.Modules.Cdp;
using Mazda.Application.Modules.Recordings;
using Mazda.Application.Modules.Settings;
using Mazda.Application.Modules.Workspaces;
using Mazda.Domain.Common;
using Mazda.Domain.Modules.AutoLearn;

namespace Mazda.Application.Modules.AutoLearn;

/// <summary>
/// Runs one auto-learn run in the background: the agent (Claude Code or Codex) explores the
/// attached tab freely until the author's time budget is spent.
///
/// The exploration is a series of short agent calls. Each call gets the
/// ledger of what was explored so far, picks one thing to learn, names it
/// with <c>begin_section</c> (area + intent), does it, and closes it with
/// <c>end_section</c>. Every section is its own small recording, split into
/// parts when it grows past <see cref="SectionLimits"/>, and is analyzed on
/// its own in the background while exploring goes on. So no recording and no
/// LLM call ever has to hold the whole app.
/// </summary>
public sealed class AutoLearnEngine(
    IAutoLearnRepository runs,
    IUserSettingsRepository userSettings,
    ICdpClient cdp,
    IRecordingHost host,
    IBrowserDriverHost drivers,
    IBrowserAgent agent,
    AutoLearnLive live,
    IExecutionRegistry feed,
    IServiceScopeFactory scopes,
    IUnitOfWork uow,
    ILlmSettingsStore llmSettings,
    SubscriptionUsageMonitor usageMonitor)
{
    /// <summary>A new section is not started with less time than this left.</summary>
    public static readonly TimeSpan MinSectionTime = TimeSpan.FromSeconds(60);
    /// <summary>After <c>end_section</c>, how long the agent may take to end by itself before it is stopped.</summary>
    private static readonly TimeSpan AfterFinishGrace = TimeSpan.FromSeconds(15);
    /// <summary>At the deadline, how long the agent has to close its section.</summary>
    private static readonly TimeSpan DeadlineGrace = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FeedRetention = TimeSpan.FromMinutes(10);
    /// <summary>Calls in a row that open no section before the run gives up.</summary>
    private const int MaxIdleCalls = 3;
    public const int MaxTurnsPerCall = 60;

    public const string AgentSystemPrompt = """
        You are exploring a web app in a real browser tab so MAZDA can learn how it
        works. MAZDA records everything you do, one section at a time. Your only tools
        are the mazda tools.

        The author has accepted responsibility for whatever you do here, and nothing is
        blocked except leaving the app's own sites. So use the app's features for real:
        create, edit, delete, submit, upload, change settings, whatever it offers. Native
        confirm dialogs are accepted for you.

        How a turn works:
        1. Look at the page you are given (call snapshot only if you need a fresh look).
        2. Pick ONE user goal worth learning that the sections so far do not cover yet.
           Never redo a goal a section already learned; a variation must try something
           new (other input, another path, an edge case). Prefer controls listed under
           "Seen but never tried yet". Make it a complete
           goal, usually 3 to 12 actions: fill and submit a form and check the result,
           create something and then change it, open a dialog and use it. Avoid one-click
           sections unless the feature really is a single click.
        3. Call begin_section with the area of the app and that one intent.
        4. Do it through the visible UI like a person would. Mazda splits a long section
           into parts on its own, so do not stop halfway because of its length.
        5. Call end_section with what the app did in response: what appeared, changed or
           was saved, messages, validation. Then stop. Your turn is over, and a fresh turn
           picks the next section.

        Guidelines:
        - Make your own test data with clearly fake values (e.g. "Mazda test 3"), and
          prefer changing or deleting what you created over what was already there.
        - Try edge cases too: empty or invalid input, cancel paths, filters, search,
          sorting, paging, keyboard use.
        - Refs like e12 are stable: a control keeps its ref while it stays on the page.
          After an action you get only what changed (new controls with their refs,
          updated ones, refs that are gone, new text); every other ref you saw still
          works. Call snapshot when you need the whole page again.
        - Save turns with act: run several steps in one call when you already have every
          ref they need (fill the fields of a form and press its button; set several
          options in one panel). Use single tools when the next step depends on what
          appears (open a menu, then pick from it).
        - If a control you need is not listed, scroll, open the menu or section that holds
          it, or close a dialog that covers it.
        - Controls without a label (icons, chart types, tiles) show as
          `clickable (icon: …) [3/8]`: what their classes say and their place in their row.
          When that does not tell them apart, call screenshot (of one ref, or of the page)
          to see them.
        - While a menu or popup is open its controls are listed first, and controls under
          it are left out; Escape closes it.
        - Some apps add things by dragging (a column onto a chart's field, a card onto a
          board): use drag onto a ref, or onto the drop area's visible text with to_text.
        - Charts are drawn, not written, so the controls and text do not show them. When
          an action redraws a chart, its result says `Redrawn: the chart «…»` and comes
          with a picture of just that chart: look at it there instead of calling
          screenshot. Call screenshot only for something no action of yours just redrew.
        - Do not sign out or log out while more than a minute is left: it ends the
          session. If the app asks you to sign in, end the section as failed and say so.
        - If the page reaches a dead end (signed out, an error page, an empty screen),
          navigate to the app's start url first; it often recovers.
        - Call stop_exploring only when everything worth learning has been tried, or
          the app cannot be used any more even from its start url.

        Functions Mazda already has (when the prompt lists "Mazda functions you can use"):
        - Other parts of this app were learned before. What those functions do, Mazda
          already knows: never begin a section to learn it again.
        - Use use_function to get the page where you need it instead of doing it by hand,
          e.g. create the item you want to explore, then begin_section and explore what is
          new. use_function is not recorded; you may call it before begin_section or in the
          middle of a section. Functions that read the page tell you what is there.
        - Setting the page up this way is not exploring, so it is allowed even for things
          outside the author's focus. When what you want to explore needs something that
          does not exist yet (an item to edit, a record to open), make it with use_function
          first. Never end a section or call stop_exploring because it is missing while a
          listed function can make it.
        - If a function fails, you may do that step by hand; then say so in end_section.
        """;

    /// <param name="page">The page as the last turn left it; its refs work right away, so no snapshot turn is needed.</param>
    /// <param name="usable">The functions Mazda already has elsewhere in the app, as <see cref="UsableCatalogue.Describe"/> lists them; empty for none.</param>
    public static string AgentPrompt(AutoLearnRun run, IReadOnlyList<string> origins, PageSnapshot? page, TimeSpan left, string ledger, string usable = "") => $"""
        App: {run.StartUrl}
        The app's sites: {(origins.Count == 0 ? "the current site" : string.Join(", ", origins))}
        The tab is on: {page?.Url ?? run.StartUrl}
        Time left for exploring: about {Math.Max(1, (int)Math.Round(left.TotalMinutes))} minute(s).
        {FocusBlock(run.Focus, !string.IsNullOrWhiteSpace(usable))}{UsableBlock(usable)}
        {ledger}

        {PageBlock(page)}
        """;

    private static string UsableBlock(string usable) => string.IsNullOrWhiteSpace(usable) ? "" : $"""
        Mazda functions you can use (use_function; not recorded, never learn them again), nearest part of the app first:
        {usable}

        """;

    private static string PageBlock(PageSnapshot? page) => page is null
        ? "Start with snapshot, then begin_section."
        : "The page now (these refs work right away):\n" + SnapshotText.ForAgent(page, null) +
          "\n\nCall begin_section next; call snapshot only if you need a fresh look.";

    /// <summary>
    /// The author's focus scopes the whole run: it limits what the agent explores, and
    /// it does not just pick what comes first. Empty when the author gave none.
    /// </summary>
    private static string FocusBlock(string? focus, bool canSetUp = false) => string.IsNullOrWhiteSpace(focus) ? "" : $"""
        The author limited this run to the following. It is your scope for the whole run
        and overrides any guideline that says to explore the rest of the app:
        <focus>
        {focus.Trim()}
        </focus>
        - Pick only goals inside this scope. Do not explore, test or change anything
          outside it, even when it is on screen or listed under "Seen but never tried yet".
        - You may pass through other pages only to reach the scope; do not stop to
          explore them.
        - If the author names areas to avoid, never open them.
        - Call stop_exploring once everything worth learning inside the scope has been
          tried, even if time is left and the rest of the app is unexplored.
        {(canSetUp ? SetUpInScope : "")}
        """;

    private const string SetUpInScope = """
        - Making what the scope needs with use_function (an item to work on) is setting up,
          not exploring: do it, then explore the scope. The scope is not covered while it
          only lacked something a listed function can make.

        """;

    private sealed class AbortRun(string message) : Exception(message);

    private Guid _runId;
    private Guid _owner;
    private PageSnapshot? _last;

    public async Task RunAsync(Guid runId, Guid ownerId, LiveRun liveRun)
    {
        _runId = runId;
        _owner = ownerId;
        var ct = liveRun.Cts.Token;
        // Its own usage scope: this runs after the request that started it.
        LlmUsageContext.Begin(ownerId, LlmUsageKinds.AutoLearn, runId, "learn automatically");

        var run = await runs.FindAsync(runId, ownerId, CancellationToken.None);
        if (run is null) { live.End(runId); feed.Complete(runId, Done()); return; }
        var origins = RecordingMapper.ParseOrigins(run.AllowedOriginsJson);
        liveRun.Deadline = run.Deadline;

        // The agent and the analyses share the bridge's parallel slots: keep one for the agent.
        var slots = await agent.ParallelCallsAsync(ct);
        var analyses = new AnalysisQueue(scopes, feed, runId, ownerId, run.SignatureId, AnalysisQueue.WorkersFor(slots));
        analyses.Start(ct);
        SectionRecorder? sections = null;
        var final = AutoLearnStatus.Completed;
        string? error = null;
        try
        {
            Write("run-started", new
            {
                minutes = run.BudgetMinutes, deadline = run.Deadline,
                bridgeSlots = slots, analysesWhileExploring = analyses.Workers.Exploring, analysesAfter = analyses.Workers.After,
            });
            var (target, targetError) = await CdpTargetResolver.ResolveValidatedAsync(userSettings, cdp, ownerId, ct);
            if (targetError is not null) throw new AbortRun(targetError);
            if (target.TargetId is null) throw new AbortRun("Attach a browser tab first (browser chip in the top bar).");

            liveRun.Target = target;
            liveRun.Usable = await UsableAsync(run, ct);

            IBrowserDriver driver;
            try { driver = await drivers.StartAsync(runId, target, origins, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { throw new AbortRun("Could not attach to the browser tab: " + ExceptionMessage.Describe(ex)); }
            liveRun.Driver = driver;
            sections = new SectionRecorder(scopes, host, feed, analyses, liveRun.Ledger, run, target, origins, () => _last?.Url);
            liveRun.Sections = sections;

            var reason = AutoLearnStopReason.Time;
            await using (driver)
            {
                var first = await driver.SendAsync(new DriverCommand("observe"), ct);
                if (first.Snapshot is { } page) { _last = page; liveRun.Ledger.Saw(page); }

                var idle = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (liveRun.CoveredReason is not null) { reason = AutoLearnStopReason.Covered; break; }
                    liveRun.UsageLimitReason ??= await UsageStopReasonAsync(ct);
                    if (liveRun.UsageLimitReason is { } usageStop)
                    {
                        Write("limit", new { message = "Stopped exploring: " + usageStop });
                        reason = AutoLearnStopReason.UsageLimit;
                        break;
                    }
                    if (run.Deadline - DateTime.UtcNow < MinSectionTime) { reason = AutoLearnStopReason.Time; break; }
                    if (!driver.IsAlive) throw new AbortRun("The connection to the browser tab was lost.");
                    await KeepOnAppAsync(driver, run, origins, ct);

                    var (toolCalls, opened, outcome) = await RunCallAsync(run, origins, liveRun, sections, ct);
                    // An agent that could not even start (bridge down, wrong token) would fail every call the same way.
                    if (toolCalls == 0 && outcome is { Ok: false })
                        throw new AbortRun(outcome.Error ?? "The agent could not start.");
                    idle = opened == 0 ? idle + 1 : 0;
                    if (idle >= MaxIdleCalls)
                        throw new AbortRun($"The agent ended {MaxIdleCalls} turns in a row without starting a section.");
                }
            }
            liveRun.Driver = null;

            // Exploring is over; the sections still queued are analyzed next.
            run.EndExploring(reason);
            await uow.SaveChangesAsync(CancellationToken.None);
            Write("exploring-finished", new { reason = reason.ToString(), covered = liveRun.CoveredReason });
            await analyses.DrainAsync();
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { final = AutoLearnStatus.Stopped; }
        catch (AbortRun ex) { final = AutoLearnStatus.Failed; error = ex.Message; }
        catch (Exception ex) { final = AutoLearnStatus.Failed; error = ExceptionMessage.Describe(ex); }
        finally
        {
            liveRun.Driver = null;
            if (sections?.Current is not null)
            {
                try
                {
                    await sections.CloseAsync(AutoLearnSectionOutcome.CutShort, null, null,
                        final == AutoLearnStatus.Stopped ? "The run was stopped." : "The run ended.", CancellationToken.None);
                }
                catch { /* the recorder host persists its own terminal state */ }
            }
            liveRun.Sections = null;
            // A failed run still analyzes what it recorded; a stopped one has cancelled the queue, which marks what is left.
            try { await analyses.DrainAsync(); } catch { /* each analysis saves its own state */ }
            await ApplyForAutoPilotAsync(run);

            run.Finish(final, error);
            try { await uow.SaveChangesAsync(CancellationToken.None); } catch { /* the feed still tells the client */ }
            Write("run-finished", new { status = final.ToString(), stopReason = run.StopReason.ToString(), error, costUsd = run.CostUsd });
            live.End(runId);
            feed.Complete(runId, Done());
            _ = Task.Delay(FeedRetention).ContinueWith(_ => feed.Forget(runId), TaskScheduler.Default);
        }
    }

    /// <summary>
    /// The functions other signatures of the app already have, which the agent
    /// may use instead of learning them again. Read once, at the start.
    /// </summary>
    private async Task<UsableCatalogue> UsableAsync(AutoLearnRun run, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var usable = await scope.ServiceProvider.GetRequiredService<WorkspaceNeighbours>().ForSignatureAsync(run.SignatureId, run.OwnerId, ct);
            if (!usable.IsEmpty)
                Write("functions-available", new
                {
                    count = usable.Functions.Count,
                    signatures = usable.Signatures.Select(s => new { name = s.Signature.Name, path = s.Path, functions = s.Signature.Functions.Count }),
                });
            return usable;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Exploring works without them, just as before.
            Write("limit", new { message = "Could not read the functions Mazda already has elsewhere in the app: " + ExceptionMessage.Describe(ex) });
            return UsableCatalogue.Empty;
        }
    }

    /// <summary>
    /// An AutoPilot signature has no review step: what the run learned is applied
    /// as soon as its sections are analyzed (the Apply button's default).
    /// </summary>
    private async Task ApplyForAutoPilotAsync(AutoLearnRun run)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var sp = scope.ServiceProvider;
            var sig = await sp.GetRequiredService<ISignatureRepository>().FindByIdAsync(run.SignatureId, run.OwnerId, CancellationToken.None);
            if (sig is null || !sig.IsAutoPilot) return;
            var result = await AutoLearnApply.ApplyAsync(sp.GetRequiredService<IAutoLearnRepository>(), scopes, run.OwnerId,
                new ApplyAutoLearnCommand(run.Id, null, null), CancellationToken.None);
            if (result.IsSuccess)
                AutoLearnFeed.Write(feed, run.Id, "applied", new
                {
                    sections = result.Value.Applied, elements = result.Value.AddedElements, errors = result.Value.Errors,
                });
        }
        catch { /* the sections keep their proposals; Manual mode can still apply them */ }
    }

    /// <summary>One agent turn: usually one section, from begin_section to end_section.</summary>
    private async Task<(int ToolCalls, int Opened, AgentOutcome? Outcome)> RunCallAsync(
        AutoLearnRun run, IReadOnlyList<string> origins, LiveRun liveRun, SectionRecorder sections, CancellationToken ct)
    {
        var callId = Guid.NewGuid();
        var token = live.BeginCall(liveRun, callId);
        var call = liveRun.Call!;
        // The driver still holds the handles of the last page: its refs work in this call without a snapshot.
        call.Last = _last;
        var openedBefore = sections.Opened;
        var left = run.Deadline - DateTime.UtcNow;
        Write("call-started", new { callId, secondsLeft = (int)left.TotalSeconds });

        AgentOutcome? outcome = null;
        var timeUp = false;
        try
        {
            using var agentCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var spec = new AgentTaskSpec(run.Id, callId, token, AgentSystemPrompt,
                AgentPrompt(run, origins, _last, left, liveRun.Ledger.Describe(), liveRun.Usable.Describe()),
                MaxTurns: MaxTurnsPerCall, TimeoutSec: (int)Math.Clamp(left.TotalSeconds + DeadlineGrace.TotalSeconds + 30, 60, 3600));
            var (provider, stopAt) = await UsageLimitAsync(ct);
            var agentRun = agent.RunTaskAsync(spec, e =>
                {
                    if (e.Type != AgentUsageEvent)
                    {
                        Write("agent", new { callId, kind = e.Type, text = SnapshotText.Clip(e.Text, 800), tool = e.Tool, isError = e.IsError });
                        return;
                    }
                    Write("claude-usage", new { callId, text = e.Text });
                    // Over the 5-hour limit set in Settings: end this turn now; the loop then stops exploring.
                    if (liveRun.UsageLimitReason is null && usageMonitor.StopReason(provider, stopAt) is { } over)
                    {
                        liveRun.UsageLimitReason = over;
                        try { agentCts.Cancel(); } catch (ObjectDisposedException) { }
                    }
                },
                agentCts.Token);

            var deadline = Task.Delay(left > TimeSpan.Zero ? left : TimeSpan.Zero, ct);
            var first = await Task.WhenAny(agentRun, call.Finished.Task, deadline);
            if (first == deadline && !agentRun.IsCompleted)
            {
                // The tools now answer "time is up"; give the agent a moment to close its section.
                timeUp = true;
                await Task.WhenAny(agentRun, call.Finished.Task, Task.Delay(DeadlineGrace, ct));
            }
            if (!agentRun.IsCompleted && await Task.WhenAny(agentRun, Task.Delay(AfterFinishGrace, ct)) != agentRun)
                agentCts.Cancel();
            try { outcome = await agentRun; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* we stopped it: its section is over, or time is up */ }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { outcome = new AgentOutcome(false, null, null, 0, ExceptionMessage.Describe(ex)); }
        }
        finally
        {
            live.EndCall(liveRun);
            if (call.Last is not null) _last = call.Last;
            run.AddCost(outcome?.CostUsd);
            try { await uow.SaveChangesAsync(CancellationToken.None); } catch { /* cost only */ }
        }

        if (sections.Current is not null)
            await sections.CloseAsync(AutoLearnSectionOutcome.CutShort, null, null,
                timeUp ? "The time ran out."
                : liveRun.UsageLimitReason is not null ? "Stopped: the agent's 5-hour usage reached the limit set in Settings."
                : "The agent's turn ended before it closed the section.", CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        Write("call-finished", new { callId, costUsd = outcome?.CostUsd, turns = outcome?.Turns, error = outcome?.Ok == false ? outcome.Error : null });
        return (Volatile.Read(ref call.ToolCalls), sections.Opened - openedBefore, outcome);
    }

    /// <summary>The agent's usage events (<see cref="AgentEvent.Type"/>); the reading is already in <see cref="SubscriptionUsageMonitor"/>.</summary>
    public const string AgentUsageEvent = "usage";

    /// <summary>Settings: the agent's provider, and the percentage of its 5-hour limit to stop at (0 = never).</summary>
    private async Task<(string Provider, int StopAt)> UsageLimitAsync(CancellationToken ct)
    {
        var s = await llmSettings.GetAsync(ct);
        return (s.Provider, s.AgentStopAtFiveHourPercent);
    }

    /// <summary>Why exploring must stop for the 5-hour limit now, or null.</summary>
    private async Task<string?> UsageStopReasonAsync(CancellationToken ct)
    {
        var (provider, stopAt) = await UsageLimitAsync(ct);
        return usageMonitor.StopReason(provider, stopAt);
    }

    /// <summary>Brings the tab back to the app when the last turn left it elsewhere.</summary>
    private async Task KeepOnAppAsync(IBrowserDriver driver, AutoLearnRun run, IReadOnlyList<string> origins, CancellationToken ct)
    {
        if (_last is null || DriverSafety.IsAllowed(_last.Url, origins)) return;
        var back = await driver.SendAsync(new DriverCommand("navigate", Url: run.StartUrl), ct);
        if (back.Snapshot is not null) _last = back.Snapshot;
    }

    private void Write(string type, object data) => AutoLearnFeed.Write(feed, _runId, type, data);

    private static RunnerCompletion Done() => new(RunnerExitKind.Passed, 0, string.Empty);
}

/// <summary>
/// The engine's side of the section tools: each section gets its own row and
/// its own recording, started when the agent opens it and stopped when it is
/// closed or split. Database work happens in fresh scopes, because the tools
/// call this from MCP requests while the engine waits on the agent.
/// </summary>
public sealed class SectionRecorder(
    IServiceScopeFactory scopes,
    IRecordingHost host,
    IExecutionRegistry feed,
    AnalysisQueue analyses,
    ExplorationLedger ledger,
    AutoLearnRun run,
    CdpTarget target,
    IReadOnlyList<string> origins,
    Func<string?> currentUrl) : ISectionControl
{
    /// <summary>Recorder caps per section: a backstop well above <see cref="SectionLimits"/>.</summary>
    public static readonly RecordingLimits RecordingCaps = new(MaxMinutes: 10, MaxEvents: 1_500);

    private static readonly TimeSpan RecorderReadyTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RecorderStopTimeout = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private LiveSection? _current;
    private int _opened;

    public LiveSection? Current => Volatile.Read(ref _current);
    public int Opened => Volatile.Read(ref _opened);

    public int RecordedEvents() => Current is { } s && host.LiveCounts(s.RecordingId) is { } c ? c.Events : 0;

    public async Task<LiveSection> OpenAsync(string area, string intent, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (Current is not null) await CloseCoreAsync(AutoLearnSectionOutcome.CutShort, null, null, "A new section started.");
            return await OpenCoreAsync(area, intent, 1, ct);
        }
        finally { _lock.Release(); }
    }

    public async Task CloseAsync(AutoLearnSectionOutcome outcome, string? summary, string? learned, string? note, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try { await CloseCoreAsync(outcome, summary, learned, note); }
        finally { _lock.Release(); }
    }

    public async Task<LiveSection> RolloverAsync(string reason, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var cur = Current ?? throw new InvalidOperationException("No section is open.");
            await CloseCoreAsync(AutoLearnSectionOutcome.CutShort, null, null,
                $"Split at the size limit ({reason}); continued in part {cur.Part + 1}.", split: true);
            var next = await OpenCoreAsync(cur.Area, cur.Intent, cur.Part + 1, ct);
            AutoLearnFeed.Write(feed, run.Id, "rollover", new { from = cur.SectionId, to = next.SectionId, reason, part = next.Part });
            return next;
        }
        finally { _lock.Release(); }
    }

    public async Task<T> OutsideRecordingAsync<T>(string why, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var cur = Current;
            if (cur is not null)
                await CloseCoreAsync(AutoLearnSectionOutcome.CutShort, null, null,
                    $"Split to {why} without recording it; continued in part {cur.Part + 1}.", split: true);
            try { return await work(ct); }
            finally
            {
                if (cur is not null)
                {
                    // The work already ran and may have changed the page: a part that cannot
                    // be reopened must not turn its result into a failure (the agent would
                    // redo it). The section stays closed; the caller sees none is open.
                    try
                    {
                        var next = await OpenCoreAsync(cur.Area, cur.Intent, cur.Part + 1, ct);
                        AutoLearnFeed.Write(feed, run.Id, "rollover", new { from = cur.SectionId, to = next.SectionId, reason = why, part = next.Part });
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        AutoLearnFeed.Write(feed, run.Id, "limit", new { message = $"The section could not go on recording after it was split to {why}: {ex.Message}" });
                    }
                }
            }
        }
        finally { _lock.Release(); }
    }

    private readonly object _setupLock = new();
    private readonly List<string> _setup = new();
    public const int MaxSetupLines = 6;

    public void NoteSetup(string line)
    {
        lock (_setupLock)
        {
            _setup.Add(SnapshotText.Clip(line, 200));
            if (_setup.Count > MaxSetupLines) _setup.RemoveAt(0);
        }
    }

    /// <summary>What set the page up since the last recording opened (then forgotten): " Started from: …", or "".</summary>
    private string TakeSetup()
    {
        lock (_setupLock)
        {
            if (_setup.Count == 0) return "";
            var text = " Started from what Mazda's existing functions did (not recorded): " + string.Join("; ", _setup) + ".";
            _setup.Clear();
            return text;
        }
    }

    private async Task<LiveSection> OpenCoreAsync(string area, string intent, int part, CancellationToken ct)
    {
        var ordinal = Interlocked.Increment(ref _opened) - 1;
        var section = AutoLearnSection.Open(run.Id, ordinal, area, intent, part);
        var recordingIntent = section.RecordingIntent + TakeSetup();
        Guid recordingId;
        using (var scope = scopes.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var sectionRepo = sp.GetRequiredService<IAutoLearnRepository>();
            var recordings = sp.GetRequiredService<IRecordingRepository>();
            var scopeUow = sp.GetRequiredService<IUnitOfWork>();
            await sectionRepo.AddSectionAsync(section, ct);
            await scopeUow.SaveChangesAsync(ct);
            if (await RecordingStarter.ActiveConflictAsync(recordings, host, run.OwnerId, ct) is { } busy)
                throw new InvalidOperationException(busy);
            var session = await RecordingStarter.StartAsync(recordings, host, scopeUow, new RecordingStart(
                run.OwnerId, run.SignatureId, target, currentUrl() ?? run.StartUrl, origins,
                Label: SnapshotText.Clip(section.RecordingIntent, 200), Intent: recordingIntent,
                Limits: RecordingCaps, TrustSyntheticSelect: true, AutoLearnSectionId: section.Id), ct);
            recordingId = session.Id;
            section.AttachRecording(recordingId);
            await scopeUow.SaveChangesAsync(ct);
        }

        var live = new LiveSection
        {
            SectionId = section.Id, Ordinal = ordinal, Area = section.Area, Intent = section.Intent, Part = part, RecordingId = recordingId,
        };
        if (!await host.WaitReadyAsync(recordingId, RecorderReadyTimeout, ct))
        {
            Volatile.Write(ref _current, live);
            await CloseCoreAsync(AutoLearnSectionOutcome.Failed, null, null, "The recorder did not attach to the tab.");
            throw new InvalidOperationException("The recorder did not attach to the tab.");
        }
        Volatile.Write(ref _current, live);
        AutoLearnFeed.Write(feed, run.Id, "section-started", new
        {
            sectionId = section.Id, ordinal, area = section.Area, intent = section.Intent, part, recordingId,
        });
        return live;
    }

    private async Task CloseCoreAsync(AutoLearnSectionOutcome outcome, string? summary, string? learned, string? note, bool split = false)
    {
        var cur = Current;
        if (cur is null) return;
        Volatile.Write(ref _current, null);

        // Stop its recording and wait until the recording is saved.
        try
        {
            using (var scope = scopes.CreateScope())
                await scope.ServiceProvider.GetRequiredService<IRecordingRepository>().TryMarkStoppingAsync(cur.RecordingId, CancellationToken.None);
            host.RequestStop(cur.RecordingId);
            await host.WaitFinishedAsync(cur.RecordingId, RecorderStopTimeout, CancellationToken.None);
        }
        catch { /* the recorder host persists its own terminal state */ }

        var actions = Volatile.Read(ref cur.Actions);
        var analyze = actions > 0 && outcome != AutoLearnSectionOutcome.Failed;
        AutoLearnSection? section;
        using (var scope = scopes.CreateScope())
        {
            var sp = scope.ServiceProvider;
            section = await sp.GetRequiredService<IAutoLearnRepository>().FindSectionAsync(cur.SectionId, CancellationToken.None);
            if (section is null) return;
            section.Close(outcome, actions, summary, learned, note);
            if (analyze) section.SetAnalysis(AutoLearnAnalysis.Queued);
            // A section that failed, or did nothing, would teach the function generator the wrong thing.
            if (!analyze || (outcome == AutoLearnSectionOutcome.CutShort && !split && actions < 2))
            {
                var rec = await sp.GetRequiredService<IRecordingRepository>().FindByIdUnscopedAsync(cur.RecordingId, CancellationToken.None);
                rec?.SetUseForGrounding(false);
            }
            await sp.GetRequiredService<IUnitOfWork>().SaveChangesAsync(CancellationToken.None);
        }

        ledger.Finished(cur.Ordinal, cur.Area, cur.Intent, cur.Part, section.Outcome.ToString(), section.Learned, section.Summary);
        AutoLearnFeed.Write(feed, run.Id, "section-finished", AutoLearnSectionInfo.Of(section));
        if (analyze) analyses.Enqueue(section.Id);
    }
}

/// <summary>The feed's picture of a section.</summary>
public static class AutoLearnSectionInfo
{
    public static object Of(AutoLearnSection s) => new
    {
        sectionId = s.Id,
        ordinal = s.Ordinal,
        area = s.Area,
        intent = s.Intent,
        part = s.Part,
        outcome = s.Outcome.ToString(),
        summary = s.Summary,
        learned = s.Learned,
        note = s.Note,
        recordingId = s.RecordingId,
        actions = s.ActionCount,
        analysis = s.Analysis.ToString(),
    };
}

/// <summary>
/// Analyzes the run's section recordings in the background while exploring
/// goes on, one recording per call so each input stays small. The agent and the
/// analyses share the CLI bridge's parallel slots (CLAUDE_BRIDGE_MAX_PARALLEL):
/// while the agent explores, analyses use every slot but one, so the agent never
/// waits for one; once exploring is over they use them all (at least two).
/// Each analysis is told what the sections analyzed
/// before it proposed, so later ones add mostly what is new; two running side
/// by side may propose the same control, which applying merges by selector.
/// </summary>
public sealed class AnalysisQueue(IServiceScopeFactory scopes, IExecutionRegistry feed, Guid runId, Guid ownerId, Guid signatureId,
    (int Exploring, int After) workers)
{
    /// <summary>The bridge's slots when it does not say (its own default).</summary>
    public const int DefaultSlots = 2;
    /// <summary>The most analyses at once, however many slots the bridge has.</summary>
    public const int MaxWorkers = 4;

    /// <summary>
    /// Analyses at once while exploring (every slot but the agent's, at least
    /// one) and after it (every slot, at least two, so the last sections do not
    /// wait behind a 2–3 minute analysis).
    /// </summary>
    public static (int Exploring, int After) WorkersFor(int? slots)
    {
        var n = Math.Clamp(slots ?? DefaultSlots, 1, MaxWorkers);
        return (Math.Max(1, n - 1), Math.Max(2, n));
    }

    public (int Exploring, int After) Workers => workers;

    private readonly TaskCompletionSource _exploringOver = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly System.Threading.Channels.Channel<Guid> _queue = System.Threading.Channels.Channel.CreateUnbounded<Guid>();
    private readonly List<ProposedElement> _proposed = new();
    private readonly object _proposedLock = new();
    private Task _worker = Task.CompletedTask;

    public void Start(CancellationToken ct)
        => _worker = Task.WhenAll(Enumerable.Range(0, workers.After).Select(i => Task.Run(() => LoopAsync(i, ct))));

    public void Enqueue(Guid sectionId) => _queue.Writer.TryWrite(sectionId);

    /// <summary>No more sections will come; waits for the queued ones (or for the cancellation to mark them).</summary>
    public async Task DrainAsync()
    {
        _exploringOver.TrySetResult();   // exploring is over: the other workers may start
        _queue.Writer.TryComplete();
        await _worker;
        // A section closed after a stop ended the worker is queued but never read.
        while (_queue.Reader.TryRead(out var left)) await SetAsync(left, AutoLearnAnalysis.None, StoppedBefore);
    }

    private const string StoppedWhile = "The run was stopped while this section was being analyzed. Analyze its recording again from Watch me.";
    private const string StoppedBefore = "The run was stopped before this section was analyzed. Analyze its recording from Watch me.";

    private async Task LoopAsync(int worker, CancellationToken ct)
    {
        // Its own usage scope: analyses name their own subject, and must not rename the agent's.
        LlmUsageContext.Begin(ownerId, LlmUsageKinds.AutoLearn, runId, "learn automatically");
        try
        {
            // While the agent explores, one slot stays free for it: it never queues behind analyses.
            if (worker >= workers.Exploring) await _exploringOver.Task.WaitAsync(ct);
            await foreach (var id in _queue.Reader.ReadAllAsync(ct)) await AnalyzeAsync(id, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        // Stopped: what was still waiting is not analyzed.
        while (_queue.Reader.TryRead(out var left)) await SetAsync(left, AutoLearnAnalysis.None, StoppedBefore);
    }

    private async Task AnalyzeAsync(Guid sectionId, CancellationToken ct)
    {
        var recordingId = await SetAsync(sectionId, AutoLearnAnalysis.Running, null);
        if (recordingId is null) return;
        AutoLearnAnalysis state;
        string? error = null;
        try
        {
            using var scope = scopes.CreateScope();
            var sp = scope.ServiceProvider;
            List<ProposedElement> known;
            lock (_proposedLock) known = _proposed.ToList();
            var result = await RecordingAnalysis.AnalyzeAsync(
                sp.GetRequiredService<IRecordingRepository>(), sp.GetRequiredService<ISignatureRepository>(),
                sp.GetRequiredService<IRecordingAnalyzer>(), sp.GetRequiredService<IUnitOfWork>(),
                ownerId, new AnalyzeSignatureRecordingsCommand(signatureId, new[] { recordingId.Value }), known, ct);
            if (result.IsSuccess)
            {
                var added = result.Value.Elements.Where(e => e.IsNew).Select(e => new ProposedElement(
                    e.Selector, e.Category, e.ElementType, e.Description, e.Logic, null, e.Evidence, null, e.Untried)).ToList();
                lock (_proposedLock) _proposed.AddRange(added);
                state = AutoLearnAnalysis.Ready;
            }
            // The analyzer reports a cancelled call as a failure, not as an exception.
            else if (ct.IsCancellationRequested) { state = AutoLearnAnalysis.None; error = StoppedWhile; }
            else { state = AutoLearnAnalysis.Failed; error = result.Error.Message; }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { state = AutoLearnAnalysis.None; error = StoppedWhile; }
        catch (Exception ex) { state = AutoLearnAnalysis.Failed; error = ExceptionMessage.Describe(ex); }
        finally
        {
            LlmUsageContext.SetSubject(LlmUsageKinds.AutoLearn, runId, "learn automatically");
        }
        await SetAsync(sectionId, state, error);
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>Saves the section's analysis state and tells the feed; returns its recording.</summary>
    private async Task<Guid?> SetAsync(Guid sectionId, AutoLearnAnalysis state, string? error)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var sp = scope.ServiceProvider;
            var section = await sp.GetRequiredService<IAutoLearnRepository>().FindSectionAsync(sectionId, CancellationToken.None);
            if (section is null) return null;
            section.SetAnalysis(state, error);
            await sp.GetRequiredService<IUnitOfWork>().SaveChangesAsync(CancellationToken.None);
            AutoLearnFeed.Write(feed, runId, "analysis", new { sectionId, state = state.ToString(), error = error ?? "" });
            return section.RecordingId;
        }
        catch { return null; }
    }
}
