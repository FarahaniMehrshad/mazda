using System.Text.Json;
using System.Text.Json.Nodes;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Common;
using Mazda.Application.Modules.Workspaces;
using Mazda.Domain.Common;
using Mazda.Domain.Modules.AutoLearn;

namespace Mazda.Application.Modules.AutoLearn;

/// <summary>A tool call's answer: text for the model, whether it is an error, and an optional JPEG image.</summary>
public sealed record ToolReply(string Text, bool IsError = false, byte[]? Image = null);

/// <summary>Lines on a run's live feed: <c>__MZ_AL__ {json}</c>.</summary>
public static class AutoLearnFeed
{
    public const string Prefix = "__MZ_AL__ ";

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
/// The tools Claude Code gets while it explores, served from the run's own MCP
/// endpoint: browser actions plus the section tools that divide the
/// exploration into areas and intents. Each call is authorized by the current
/// agent call's token, checked by <see cref="DriverSafety"/> (staying on the
/// app is the only rule), and answered with the page as it is afterwards.
///
/// Every action is recorded inside the open section. A section that reaches
/// its size limit continues in a new part (a new, small recording) before the
/// action runs, so nothing is refused for size and no recording grows large.
/// </summary>
public sealed class AutoLearnToolbox(AutoLearnLive live, IExecutionRegistry feed, IFunctionTester tester)
{
    public const string ServerName = "mazda";

    private static JsonObject Schema(JsonObject props, params string[] required) => new()
    {
        ["type"] = "object",
        ["properties"] = props,
        ["required"] = new JsonArray(required.Select(r => (JsonNode?)r).ToArray()),
        ["additionalProperties"] = false,
    };

    private static JsonObject Str(string description) => new() { ["type"] = "string", ["description"] = description };

    private static JsonObject Tool(string name, string description, JsonObject schema) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = schema,
    };

    private static JsonObject RefProp() => Str("The control's ref from the latest snapshot, like \"e12\".");

    /// <summary>Operations that only look; everything else is an action and needs an open section.</summary>
    private static readonly HashSet<string> LookOnly = new(StringComparer.Ordinal) { "observe", "wait", "screenshot" };

    /// <summary>The MCP <c>tools/list</c> entries.</summary>
    public static JsonArray Tools() => new()
    {
        Tool("snapshot", "Show the whole page: its controls (with refs) by region, any messages and the page text. Works any time. " +
                         "Actions return only what changed, so call this when you need a full fresh look.",
            Schema(new JsonObject())),
        Tool("begin_section", "Start a section before acting: name the area of the app and the one thing you will try there. " +
                              "Mazda records each section on its own. Starting a new one closes the open one.",
            Schema(new JsonObject
            {
                ["area"] = Str("The part of the app, short, e.g. \"Todo list\", \"Edit dialog\", \"Settings page\". Reuse the same name for the same part."),
                ["intent"] = Str("The one thing you are about to try, as a user goal, e.g. \"Delete a todo I created\"."),
            }, "area", "intent")),
        Tool("end_section", "Close the open section and say what you learned. Your turn ends after this.",
            Schema(new JsonObject
            {
                ["outcome"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("learned", "partial", "failed") },
                ["summary"] = Str("One sentence: what you did."),
                ["learned"] = Str("What the app did in response: what appeared, changed, or was saved; messages shown; anything surprising."),
            }, "outcome", "summary", "learned")),
        Tool("stop_exploring", "Say that everything worth learning on this app has been tried. Closes the open section and ends the run early.",
            Schema(new JsonObject { ["reason"] = Str("Why nothing is left to try.") }, "reason")),
        Tool("click", "Click a control. Returns what changed on the page.",
            Schema(new JsonObject { ["ref"] = RefProp() }, "ref")),
        Tool("hover", "Move the pointer over a control (for menus or tooltips that open on hover).",
            Schema(new JsonObject { ["ref"] = RefProp() }, "ref")),
        Tool("type", "Replace the text of a field with this text. Set submit to press Enter afterwards.",
            Schema(new JsonObject
            {
                ["ref"] = RefProp(),
                ["text"] = Str("The text to put in the field."),
                ["submit"] = new JsonObject { ["type"] = "boolean", ["description"] = "Press Enter after typing." },
            }, "ref", "text")),
        Tool("press", "Press a key (Enter, Escape, Tab, ArrowDown, …), on a control when ref is given, else on the page.",
            Schema(new JsonObject { ["key"] = Str("Key name as Playwright knows it."), ["ref"] = RefProp() }, "key")),
        Tool("select", "Choose an option of a native <select> by its label. For custom dropdowns, click them and click the option instead.",
            Schema(new JsonObject { ["ref"] = RefProp(), ["option"] = Str("The option's visible label.") }, "ref", "option")),
        Tool("drag", "Drag a control (ref) and drop it on another control (to) or on a drop area found by its visible text (to_text), " +
                     "e.g. a column onto a chart's field. Returns what changed on the page.",
            Schema(new JsonObject
            {
                ["ref"] = Str("The ref of the control to drag, from the latest snapshot."),
                ["to"] = Str("The ref to drop it on, like \"e30\". Give this or to_text."),
                ["to_text"] = Str("Visible text of the drop area, when it has no ref (e.g. \"Drop a column here\")."),
            }, "ref")),
        Tool("act", "Run several actions in order in one call, when you already have every ref they need (fill a form and press its " +
                    "button; set several options in one panel). Each is recorded like a single action. Stops at the first that fails. " +
                    "Returns one line per step and what changed on the page.",
            Schema(new JsonObject
            {
                ["steps"] = new JsonObject
                {
                    ["type"] = "array",
                    ["minItems"] = 1,
                    ["maxItems"] = MaxActSteps,
                    ["items"] = Schema(new JsonObject
                    {
                        ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("click", "hover", "type", "press", "select", "drag", "scroll") },
                        ["ref"] = RefProp(),
                        ["text"] = Str("type: the text to put in the field."),
                        ["submit"] = new JsonObject { ["type"] = "boolean", ["description"] = "type: press Enter afterwards." },
                        ["key"] = Str("press: the key, e.g. Enter, Escape, ArrowDown."),
                        ["option"] = Str("select: the option's visible label."),
                        ["to"] = Str("drag: the ref to drop on."),
                        ["to_text"] = Str("drag: visible text of the drop area."),
                        ["direction"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("up", "down") },
                    }, "action"),
                },
            }, "steps")),
        Tool("screenshot", "See the page as an image: the visible part of the page, or one control and its surroundings when ref is given. " +
                           "Use it when controls have no label (icons). An action that redraws a chart already returns a picture of just that chart, " +
                           "so call this only for something else. Prefer a ref over the whole page: a smaller image costs less. " +
                           "Does not change the page or your refs.",
            Schema(new JsonObject { ["ref"] = RefProp() })),
        Tool("scroll", "Scroll the page up or down, or scroll a control into view when ref is given.",
            Schema(new JsonObject
            {
                ["direction"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("up", "down") },
                ["ref"] = RefProp(),
            })),
        Tool("navigate", "Open a url on the app's own sites. Prefer the visible UI; use this to reach a page you cannot get to otherwise.",
            Schema(new JsonObject { ["url"] = Str("Absolute url, or a path on the current site.") }, "url")),
        Tool("back", "Go back one page in the tab's history.", Schema(new JsonObject())),
        Tool("wait", "Wait for the page (1–5 seconds), e.g. for something that loads slowly.",
            Schema(new JsonObject { ["seconds"] = new JsonObject { ["type"] = "number", ["minimum"] = 1, ["maximum"] = 5 } })),
        Tool("use_function", "Run a function Mazda already has (listed under \"Mazda functions you can use\") to set the page up, e.g. " +
                             "create the item you want to explore. It is not recorded, so Mazda does not learn it again. Works with or " +
                             "without an open section. Returns whether it threw, what it returned, and what changed on the page.",
            Schema(new JsonObject
            {
                ["name"] = Str("The function's full name as listed, like \"Orders.AddOrder\"."),
                ["args"] = new JsonObject { ["type"] = "object", ["description"] = "Its arguments, matching its parameters. {} when it takes none." },
            }, "name")),
    };

    /// <summary>Runs one <c>tools/call</c>. Never throws for the model's mistakes: they come back as error replies.</summary>
    public async Task<ToolReply> CallAsync(Guid runId, string? bearer, string name, JsonObject? args, CancellationToken ct = default)
    {
        var auth = live.Authorize(runId, bearer);
        if (auth is null) return new ToolReply("This turn is over. Stop now.", true);
        var (run, call) = auth.Value;
        if (call.IsOver) return new ToolReply("This turn is over. Stop now.", true);
        Interlocked.Increment(ref call.ToolCalls);
        args ??= new JsonObject();
        var sections = run.Sections;
        if (sections is null) return new ToolReply("Mazda is not ready to record. Stop now.", true);

        switch (name)
        {
            case "begin_section": return await BeginSectionAsync(run, call, sections, args, ct);
            case "end_section": return await EndSectionAsync(call, sections, args, ct);
            case "stop_exploring": return await StopExploringAsync(run, call, sections, args, ct);
            case "use_function": return await UseFunctionAsync(run, call, sections, args, ct);
        }

        if (name == "act") return await ActAsync(run, call, sections, args, ct);
        var cmd = ToCommand(name, args);
        if (cmd is null) return new ToolReply($"Unknown tool {name}.", true);
        return Reply(cmd, await StepAsync(run, call, sections, name, args, cmd, ct));
    }

    /// <summary>
    /// One browser command, with every check: the deadline and an open section
    /// for actions, <see cref="DriverSafety"/>, the section's size split. Shared by
    /// the single-action tools and each step of <c>act</c>.
    /// </summary>
    /// <param name="Stop">The reply when the command did not run (refused, no section, time up).</param>
    /// <param name="Before">The snapshot the command's refs came from.</param>
    private sealed record StepOutcome(ToolReply? Stop, DriverResult? Result, PageSnapshot? Before);

    private async Task<StepOutcome> StepAsync(LiveRun run, LiveCall call, ISectionControl sections, string name, JsonObject args, DriverCommand cmd, CancellationToken ct)
    {
        var acting = !LookOnly.Contains(cmd.Op);
        StepOutcome Stop(ToolReply reply) => new(reply, null, call.Last);

        if (acting && DateTime.UtcNow > run.Deadline)
            return Stop(Limit(run, "The time for exploring is up. Call end_section now with what you learned."));
        if (acting && sections.Current is null)
            return Stop(new ToolReply("Call begin_section first (area + intent), so Mazda records this under what you are trying.", true));

        if (DriverSafety.Check(cmd, call.Last, run.AllowedOrigins) is { } refusal)
        {
            Report(run, call, name, args, call.Last, ok: false, refusal);
            return Stop(new ToolReply(refusal, true));
        }

        var driver = run.Driver;
        if (driver is null || !driver.IsAlive) return Stop(new ToolReply("The browser connection is gone. Stop now.", true));

        await call.Gate.WaitAsync(ct);
        try
        {
            if (call.IsOver) return Stop(new ToolReply("This turn is over. Stop now.", true));
            string? split = null;
            if (acting && sections.Current is { } open
                && run.Limits.Exceeded(open, sections.RecordedEvents(), DateTime.UtcNow) is { } why)
            {
                var next = await sections.RolloverAsync(why, ct);
                split = $"This section reached its size limit ({why}), so Mazda goes on recording it as part {next.Part}. Carry on.";
            }

            // The page the agent's ref came from: the feed names the control from it, not from the page afterwards.
            var acted = call.Last;
            var result = await driver.SendAsync(cmd, ct);
            if (cmd.Op == "screenshot")
            {
                // Only looks: the refs of the latest snapshot stay valid.
                var shotOk = result.Ok && result.Image is not null;
                Report(run, call, name, args, acted, shotOk, shotOk ? $"{result.Image!.Length / 1024} KB" : result.Error ?? "The screenshot failed.");
                return new StepOutcome(null, result, acted);
            }
            // Counted once the driver answered: an action cut off by a stop never happened.
            if (acting)
            {
                Interlocked.Increment(ref call.Actions);
                if (sections.Current is { } cur) Interlocked.Increment(ref cur.Actions);
                run.Ledger.Acted(cmd.Ref is null ? null : acted?.Find(cmd.Ref));
            }
            if (!result.Ok || result.Snapshot is null)
            {
                Report(run, call, name, args, acted, ok: false, result.Error ?? "The action failed.", result);
                // A failed action can still have changed the page: keep it so the agent's next refs are current.
                if (result.Snapshot is { } after) { call.Last = after; run.Ledger.Saw(after); }
                return new StepOutcome(null, result, acted);
            }
            call.Last = result.Snapshot;
            run.Ledger.Saw(result.Snapshot);
            var note = Join(split, result.Note);
            if (!DriverSafety.IsAllowed(result.Snapshot.Url, run.AllowedOrigins))
                note = Join(note, "The tab is now outside the app's sites; go back before doing anything else.");
            Report(run, call, name, args, acted, ok: true, SnapshotText.Diff(cmd.Op == "observe" ? result.Snapshot : acted ?? result.Snapshot, result.Snapshot), result);
            return new StepOutcome(null, result with { Note = note }, acted);
        }
        finally { call.Gate.Release(); }
    }

    /// <summary>The reply to a single-command tool: the whole page for snapshot, only what changed after an action.</summary>
    private static ToolReply Reply(DriverCommand cmd, StepOutcome o)
    {
        if (o.Stop is { } stop) return stop;
        var r = o.Result!;
        if (cmd.Op == "screenshot")
        {
            if (!r.Ok || r.Image is null) return new ToolReply(r.Error ?? "The screenshot failed.", true);
            var of = cmd.Ref is { } re && o.Before?.Find(re) is { } shot ? $"{SnapshotText.Line(shot)} and its surroundings" : "the visible part of the page";
            return new ToolReply($"Screenshot of {of}. The refs from the latest snapshot still apply.", Image: r.Image);
        }
        if (!r.Ok || r.Snapshot is null)
        {
            var error = r.Error ?? "The action failed.";
            return new ToolReply(r.Snapshot is null ? error : error + "\n\n" + SnapshotText.AfterAction(r.Snapshot, o.Before), true);
        }
        if (cmd.Op == "observe") return new ToolReply(SnapshotText.ForAgent(r.Snapshot, null, r.Note));
        // A chart the action redrew comes with a picture of just it (the page's text cannot show it).
        return new ToolReply(SnapshotText.AfterAction(r.Snapshot, o.Before, r.Note, r.Drawn, r.Image is not null), Image: r.Image);
    }

    public const int MaxActSteps = 8;

    /// <summary>The actions <c>act</c> may run; looking, moving between pages and the section tools stay single.</summary>
    private static readonly HashSet<string> ActActions = new(StringComparer.Ordinal) { "click", "hover", "type", "press", "select", "drag", "scroll" };

    /// <summary>
    /// <c>act</c>: several actions in one call, in order, each checked and
    /// recorded like a single one. Stops at the first that fails. Answers with
    /// one line per step and what changed from before the first to after the last.
    /// </summary>
    private async Task<ToolReply> ActAsync(LiveRun run, LiveCall call, ISectionControl sections, JsonObject args, CancellationToken ct)
    {
        var steps = (args["steps"] as JsonArray)?.OfType<JsonObject>().ToList();
        if (steps is null || steps.Count == 0) return new ToolReply("act needs steps: a list like [{\"action\":\"click\",\"ref\":\"e4\"}].", true);
        if (steps.Count > MaxActSteps) return new ToolReply($"act runs at most {MaxActSteps} steps at a time.", true);

        var before = call.Last;
        var lines = new List<string>();
        string? notes = null;
        var failed = false;
        // Charts the steps redrew; one picture at most: the last step's that had one.
        var drawnAreas = new List<DrawnArea>();
        string? drawnWhy = null;
        byte[]? picture = null;
        for (var i = 0; i < steps.Count && !failed; i++)
        {
            var step = steps[i];
            var action = Str(step["action"]);
            var at = call.Last;
            var cmd = action is not null && ActActions.Contains(action) ? ToCommand(action, step) : null;
            if (cmd is null)
            {
                lines.Add($"{i + 1}. {action ?? "(no action)"}: act runs only {string.Join(", ", ActActions)}.");
                failed = true;
                break;
            }
            var label = $"{i + 1}. {action} {Describe(action!, step, at)}".TrimEnd();
            var o = await StepAsync(run, call, sections, action!, step, cmd, ct);
            if (o.Stop is { } stop) { lines.Add($"{label}: not run. {stop.Text}"); failed = true; }
            else if (o.Result is { Ok: false } r) { lines.Add($"{label}: failed. {r.Error ?? "The action failed."}"); failed = true; }
            else
            {
                lines.Add($"{label}: done.");
                notes = Join(notes, o.Result?.Note);
                if (o.Result?.Drawn is { } d)
                {
                    foreach (var a in d.Areas)
                        if (!drawnAreas.Any(x => x.Label == a.Label)) drawnAreas.Add(a);
                    drawnWhy = d.Why;
                }
                if (o.Result?.Image is { } img) picture = img;
            }
        }
        var ran = lines.Count;
        if (failed && ran < steps.Count) lines.Add($"The other {steps.Count - ran} step(s) were not run.");

        var text = string.Join("\n", lines);
        var drawn = drawnAreas.Count > 0 ? new DrawnChange(drawnAreas, picture is null ? drawnWhy : null) : null;
        if (call.Last is { } after && !ReferenceEquals(after, before))
            text += "\n\n" + SnapshotText.AfterAction(after, before, notes, drawn, picture is not null);
        else if (SnapshotText.Redrawn(drawn, picture is not null) is { } line)
            text += "\n\n" + line;
        return new ToolReply(text, failed, picture);
    }

    /// <summary>
    /// <c>use_function</c>: runs a function another signature of the app already
    /// has, through the same harness as runtime and Validate, with nothing
    /// recording: an open section is split around it. What it did is noted, so
    /// the next recording says where it started from and is not learned again.
    /// </summary>
    private async Task<ToolReply> UseFunctionAsync(LiveRun run, LiveCall call, ISectionControl sections, JsonObject args, CancellationToken ct)
    {
        if (DateTime.UtcNow > run.Deadline)
            return Limit(run, "The time for exploring is up. Call end_section now with what you learned.");
        if (run.Usable.IsEmpty)
            return new ToolReply("Mazda has no functions elsewhere in this app yet; do it through the page.", true);
        var name = Str(args["name"]);
        if (name is null) return new ToolReply("use_function needs the function's name.", true);
        if (run.Usable.Find(name) is not { } usable) return new ToolReply(run.Usable.NotFound(name), true);
        var argsNode = args["args"] switch
        {
            JsonObject o => o,
            JsonValue v when v.TryGetValue<string>(out var text) && ParseObject(text) is { } parsed => parsed,
            null => new JsonObject(),
            _ => null,
        };
        if (argsNode is null) return new ToolReply("args must be an object, like {\"index\": 0}.", true);
        var argsJson = argsNode.ToJsonString();
        var fn = usable.Function;
        if (FunctionArgs.Validate(fn.ParametersJsonSchema, argsJson) is { } argError)
            return new ToolReply($"{usable.QualifiedName} was not run: {argError}", true);
        var driver = run.Driver;
        if (driver is null || !driver.IsAlive || run.Target is not { } target)
            return new ToolReply("The browser connection is gone. Stop now.", true);

        await call.Gate.WaitAsync(ct);
        try
        {
            if (call.IsOver) return new ToolReply("This turn is over. Stop now.", true);
            var before = call.Last;
            var wasOpen = sections.Current;
            var line = $"{usable.QualifiedName}({SnapshotText.Clip(argsJson, 120)})";
            // The harness drives the same tab: it must be in front, or Chrome draws nothing and its waits crawl.
            var front = await Validation.LiveValidation.FrontAsync(driver, ct);
            if (!front.Ok)
            {
                Ran(run, usable, argsJson, ok: false, ms: null, front.Error ?? "The tab did not answer.");
                return new ToolReply($"{usable.QualifiedName} was not run: {front.Error ?? "the tab did not answer."}", true);
            }
            FunctionTestOutcome outcome;
            try
            {
                outcome = await sections.OutsideRecordingAsync($"run {usable.QualifiedName}", async c =>
                {
                    var o = await tester.TestAsync(usable.Owner.Signature, usable.Owner.Dependencies.Count > 0 ? usable.Owner.Dependencies : null,
                        fn.Name, argsJson, target, c);
                    // Only what changed the page set it up; a function that reads it did not.
                    if (o.Ok && fn.Kind == Mazda.Domain.Modules.Signatures.FunctionKind.Action) sections.NoteSetup(line);
                    return o;
                }, ct);
            }
            catch (HarnessException ex)
            {
                Ran(run, usable, argsJson, ok: false, ms: null, ex.Message);
                return new ToolReply($"{usable.QualifiedName} could not be run at all: {SnapshotText.Clip(ExceptionMessage.Describe(ex), 2_000)}", true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Ran(run, usable, argsJson, ok: false, ms: null, ex.Message);
                return new ToolReply($"{usable.QualifiedName} could not be run: {SnapshotText.Clip(ex.Message, 500)}. " +
                                     (wasOpen is not null && sections.Current is null ? "The open section was closed; begin a new one." : ""), true);
            }

            // The harness changed the page outside the driver: read it again (refs that still exist keep their numbers).
            var after = await driver.SendAsync(new DriverCommand("observe"), ct);
            if (after.Snapshot is { } page) { call.Last = page; run.Ledger.Saw(page); }
            if (outcome.Ok) run.Ledger.Used(usable.QualifiedName);
            Ran(run, usable, argsJson, outcome.Ok, outcome.DurationMs, outcome.Ok ? null : outcome.ErrorMessage, outcome.ReturnedJson);
            var text = Validation.ValidationToolbox.RunText(fn, argsJson, outcome, before, after.Snapshot, null, usable.QualifiedName);
            var note = wasOpen is null ? "Not recorded."
                : sections.Current is { } part ? $"Not recorded: the section goes on recording as part {part.Part}."
                : "Not recorded. The section could not go on recording afterwards: begin a new one.";
            return new ToolReply(text + "\n\n" + note, !outcome.Ok);
        }
        finally { call.Gate.Release(); }
    }

    private void Ran(LiveRun run, UsableFunction usable, string argsJson, bool ok, int? ms, string? error, string? returned = null)
        => AutoLearnFeed.Write(feed, run.RunId, "function-run", new
        {
            sectionId = run.Sections?.Current?.SectionId,
            function = usable.QualifiedName,
            signature = usable.Owner.Signature.Name,
            args = SnapshotText.Clip(argsJson, 300),
            ok,
            ms,
            error = error is null ? null : SnapshotText.Clip(error, 300),
            returned = returned is null ? null : SnapshotText.Clip(returned, 300),
        });

    private static JsonObject? ParseObject(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private async Task<ToolReply> BeginSectionAsync(LiveRun run, LiveCall call, ISectionControl sections, JsonObject args, CancellationToken ct)
    {
        if (DateTime.UtcNow > run.Deadline)
            return Limit(run, "The time for exploring is up. Do not start a new section; stop now.");
        var area = Str(args["area"]);
        var intent = Str(args["intent"]);
        if (area is null || intent is null) return new ToolReply("begin_section needs an area and an intent.", true);
        await call.Gate.WaitAsync(ct);
        try
        {
            if (sections.Current is not null)
                await sections.CloseAsync(AutoLearnSectionOutcome.CutShort, null, null, "A new section started before this one was closed.", ct);
            var s = await sections.OpenAsync(area, intent, ct);
            return new ToolReply($"Section #{s.Ordinal + 1} \"{s.Area}: {s.Intent}\" is being recorded. Act now, and call end_section once you have learned it.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ToolReply("Mazda could not start recording: " + ex.Message + " Stop now.", true);
        }
        finally { call.Gate.Release(); }
    }

    private static async Task<ToolReply> EndSectionAsync(LiveCall call, ISectionControl sections, JsonObject args, CancellationToken ct)
    {
        if (sections.Current is null)
        {
            call.Finished.TrySetResult(true);
            return new ToolReply("No section is open. Your turn is over; stop now.");
        }
        var outcome = Str(args["outcome"])?.ToLowerInvariant() switch
        {
            "learned" => AutoLearnSectionOutcome.Learned,
            "failed" => AutoLearnSectionOutcome.Failed,
            _ => AutoLearnSectionOutcome.Partial,
        };
        await call.Gate.WaitAsync(ct);
        try { await sections.CloseAsync(outcome, Str(args["summary"]), Str(args["learned"]), null, ct); }
        finally { call.Gate.Release(); }
        call.Finished.TrySetResult(true);
        return new ToolReply("Saved. Your turn is over: do not call any more tools. Mazda starts the next section with a fresh view.");
    }

    private async Task<ToolReply> StopExploringAsync(LiveRun run, LiveCall call, ISectionControl sections, JsonObject args, CancellationToken ct)
    {
        var reason = Str(args["reason"]) ?? "The agent found nothing left to try.";
        await call.Gate.WaitAsync(ct);
        try
        {
            if (sections.Current is not null)
                await sections.CloseAsync(AutoLearnSectionOutcome.Partial, null, null, "Closed by stop_exploring.", ct);
        }
        finally { call.Gate.Release(); }
        run.CoveredReason = SnapshotText.Clip(reason, 500);
        AutoLearnFeed.Write(feed, run.RunId, "covered", new { reason = run.CoveredReason });
        call.Finished.TrySetResult(true);
        return new ToolReply("Noted. Exploring ends now; do not call any more tools.");
    }

    private ToolReply Limit(LiveRun run, string message)
    {
        AutoLearnFeed.Write(feed, run.RunId, "limit", new { message });
        return new ToolReply(message, true);
    }

    private void Report(LiveRun run, LiveCall call, string name, JsonObject args, PageSnapshot? acted, bool ok, string detail, DriverResult? result = null)
    {
        AutoLearnFeed.Write(feed, run.RunId, "tool", new
        {
            sectionId = run.Sections?.Current?.SectionId,
            tool = name,
            args = Describe(name, args, acted),
            ok,
            detail = SnapshotText.Clip(detail, 300),
            actions = Volatile.Read(ref call.Actions),
            // Where the driver's time went: the action (settling included) and reading the page after it.
            actMs = result?.ActMs,
            lookMs = result?.LookMs,
            settle = result?.Settle,
            drawn = result?.Drawn is { } d
                ? string.Join(", ", d.Areas.Select(a => a.Label ?? "(untitled)")) + (d.Why is { } why ? $" ({why})" : "")
                : null,
            shotKb = result?.Image is { } img && result.Snapshot is not null ? img.Length / 1024 : (int?)null,
        });
    }

    private static string? Join(string? a, string? b)
        => string.IsNullOrWhiteSpace(a) ? b : string.IsNullOrWhiteSpace(b) ? a : a + " " + b;

    /// <summary>Human-readable arguments: refs become the control they name.</summary>
    private static string Describe(string name, JsonObject args, PageSnapshot? last)
    {
        string? Target() => Str(args["ref"]) is { } r ? (last?.Find(r) is { } e ? $"{e.Role} \"{SnapshotText.Clip(e.Name, 60)}\"" : r) : null;
        return name switch
        {
            "type" => $"{Target()} ← \"{SnapshotText.Clip(Str(args["text"]) ?? "", 80)}\"{(Bool(args["submit"]) ? " + Enter" : "")}",
            "press" => $"{Str(args["key"])}{(Target() is { } t ? " on " + t : "")}",
            "select" => $"{Target()} → \"{Str(args["option"])}\"",
            "drag" => $"{Target()} → {(Str(args["to"]) is { } to ? (last?.Find(to) is { } d ? $"{d.Role} \"{SnapshotText.Clip(d.Name.Length > 0 ? d.Name : d.Hint ?? "", 60)}\"" : to) : $"text \"{SnapshotText.Clip(Str(args["to_text"]) ?? "", 60)}\"")}",
            "scroll" => Target() ?? Str(args["direction"]) ?? "down",
            "navigate" => Str(args["url"]) ?? "",
            "wait" => $"{Num(args["seconds"]) ?? 1}s",
            _ => Target() ?? "",
        };
    }

    public static DriverCommand? ToCommand(string name, JsonObject a) => name switch
    {
        "snapshot" => new DriverCommand("observe"),
        "click" => new DriverCommand("click", Ref: Str(a["ref"])),
        "hover" => new DriverCommand("hover", Ref: Str(a["ref"])),
        "type" => new DriverCommand("type", Ref: Str(a["ref"]), Text: Raw(a["text"]), Submit: Bool(a["submit"])),
        "press" => new DriverCommand("press", Ref: Str(a["ref"]), Key: Str(a["key"])),
        "select" => new DriverCommand("select", Ref: Str(a["ref"]), Option: Str(a["option"])),
        "scroll" => new DriverCommand("scroll", Ref: Str(a["ref"]), Direction: Str(a["direction"]) == "up" ? "up" : "down"),
        "drag" => new DriverCommand("drag", Ref: Str(a["ref"]), To: Str(a["to"]), ToText: Str(a["to_text"])),
        "screenshot" => new DriverCommand("screenshot", Ref: Str(a["ref"])),
        "navigate" => new DriverCommand("navigate", Url: Str(a["url"])),
        "back" => new DriverCommand("back"),
        "wait" => new DriverCommand("wait", Ms: (int)(Math.Clamp(Num(a["seconds"]) ?? 1, 1, 5) * 1000)),
        _ => null,
    };

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
    /// <summary>A string as given, empty included (typing "" clears a field); numbers as their text.</summary>
    private static string? Raw(JsonNode? n) => n is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString()) : null;
    private static bool Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    private static double? Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
}
