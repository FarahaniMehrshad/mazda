using System.Text.Json.Nodes;
using Mazda.Application.Modules.Recordings;
using Mazda.Domain.Modules.Recordings;
using Xunit;

namespace Mazda.Tests;

/// <summary>
/// Fitting a long recording into the analyzer's budget: episodes are shortened
/// before any is left out, and leaving some out is said with a count.
/// </summary>
public class EpisodeBudgetTests
{
    private static readonly Guid Session = Guid.NewGuid();

    /// <summary>
    /// Like the recording that showed the bug: open the "add chart" menu, pick
    /// chart type i (one of 29 icons), and a whole chart card mounts each time.
    /// </summary>
    private static List<RecordingEvent> AddCharts(int charts)
    {
        var events = new List<RecordingEvent>();
        var seq = 0;
        long t = 1000;
        events.Add(new RecordingEvent(Session, seq++, 0, "ready", null, """{"url":"https://app.test/dashboard","data":{"url":"https://app.test/dashboard"}}"""));
        for (var i = 0; i < charts; i++)
        {
            var menu = $"m{i}";
            events.Add(Action(ref seq, t, menu, Target("[data-testid=\"add-chart-menu\"]", "button")));
            events.Add(Mutations(ref seq, t + 5, menu, Appeared(4, "mat-menu-item"), changed: 3));
            t += 400;

            var pick = $"p{i}";
            var icon = Target($"[data-testid=\"add-chart-Type{i % 29}\"]", "morva-icons",
                collection: $$"""{"item":"div.make-chart > morva-icons.chart-icon","count":29,"index":{{i % 29}}}""");
            events.Add(Action(ref seq, t, pick, icon));
            events.Add(Mutations(ref seq, t + 5, pick, Appeared(20, "gridster-item"), changed: 15, text: 12));
            events.Add(new RecordingEvent(Session, seq++, t + 20, "network", pick,
                """{"url":"https://app.test/dashboard","data":{"method":"POST","url":"https://app.test/api/v1/Chart/CreateChart","status":200,"ms":85,"rid":"r""" + i + "\"}}"));
            t += 900;
        }
        return events;
    }

    private static string Target(string best, string tag, string? collection = null) =>
        $$"""{"tag":"{{tag}}","candidates":[{"selector":{{JsonValue.Create(best).ToJsonString()}},"kind":"testid","count":1},{"selector":"{{tag}}.icon","kind":"class","count":29}]{{(collection is null ? "" : ",\"collection\":" + collection)}}}""";

    private static RecordingEvent Action(ref int seq, long t, string id, string target) =>
        new(Session, seq++, t, "action", id, """{"url":"https://app.test/dashboard","data":{"type":"click","target":""" + target + "}}");

    private static string Appeared(int n, string tag) =>
        "[" + string.Join(",", Enumerable.Range(0, n).Select(k =>
            $$"""{"tag":"{{tag}}","name":"card {{k}} with a fairly long accessible name to weigh like the real thing","candidates":[{"selector":"#grid > {{tag}}:nth-of-type({{k + 1}})","kind":"path","count":1}],"outline":[{"sel":"div.chart-actions","tag":"div","text":"Edit Delete Duplicate Settings"},{"sel":"div.title","tag":"div","text":"New chart {{k}}"}]}""")) + "]";

    private static RecordingEvent Mutations(ref int seq, long t, string id, string appeared, int changed, int text = 0)
    {
        var ch = string.Join(",", Enumerable.Range(0, changed).Select(k => $$"""{"selector":"#grid > gridster-item:nth-of-type({{k + 1}})","attr":"class","added":["selectedChartForEdit"]}"""));
        var tx = string.Join(",", Enumerable.Range(0, text).Select(k => $$"""{"selector":"text=\"Setting {{k}}\"","from":"","to":"Setting tab {{k}}"}"""));
        return new RecordingEvent(Session, seq++, t, "mutations", id,
            """{"url":"https://app.test/dashboard","data":{"appeared":""" + appeared + ",\"changed\":[" + ch + "],\"text\":[" + tx + "],\"settleMs\":4}}");
    }

    private static JsonObject Doc(EpisodeBuildResult r) => (JsonObject)JsonNode.Parse(r.Json)!;
    private static List<JsonObject> Episodes(JsonObject doc) => ((JsonArray)doc["episodes"]!).OfType<JsonObject>().ToList();

    [Fact]
    public void A_long_repetitive_recording_keeps_every_action_in_short_form()
    {
        var r = EpisodeBuilder.Build(AddCharts(32));
        var doc = Doc(r);
        var eps = Episodes(doc);

        Assert.True(r.Json.Length <= EpisodeBuilder.DefaultBudgetChars);
        Assert.True(r.Trimmed);
        Assert.Equal(64, eps.Count);                       // every menu open and every pick
        Assert.Null(doc["episodesTruncated"]);
        Assert.Null(doc["omittedEpisodes"]);
        Assert.True(EpisodeBuilder.Int(doc["briefEpisodes"]) > 0);

        // The first picks stay in full; later ones are short, with true counts.
        var picks = eps.Where(e => EpisodeBuilder.Str(e["target"]?["best"])?.Contains("add-chart-Type") == true).ToList();
        Assert.NotNull(picks[0]["effects"]);
        Assert.Null(picks[0]["brief"]);
        var last = picks[^1];
        Assert.True(last["brief"]?.GetValue<bool>());
        Assert.Null(last["effects"]);
        Assert.Equal(20, EpisodeBuilder.Int(last["effectCounts"]?["appeared"]));
        Assert.Equal(15, EpisodeBuilder.Int(last["effectCounts"]?["changed"]));
        Assert.Equal("[data-testid=\"add-chart-Type2\"]", EpisodeBuilder.Str(last["target"]?["best"]));
        Assert.Equal(2, EpisodeBuilder.Int(last["target"]?["collection"]?["index"]));
        Assert.Equal("/api/v1/Chart/CreateChart", EpisodeBuilder.Str(last["network"]?[0]?["path"]));
    }

    [Fact]
    public void When_even_short_forms_do_not_fit_the_left_out_actions_are_counted()
    {
        var r = EpisodeBuilder.Build(AddCharts(32), budgetChars: 16_000);
        var doc = Doc(r);
        var eps = Episodes(doc);

        Assert.True(r.Json.Length <= 16_000);
        Assert.True(doc["episodesTruncated"]?.GetValue<bool>());
        Assert.Equal(64 - eps.Count, EpisodeBuilder.Int(doc["omittedEpisodes"]));
        Assert.True(eps.Count > 11, $"kept {eps.Count}, size {r.Json.Length}, targets {doc["targets"]!.ToJsonString().Length}");   // far more than cutting whole full episodes would keep
    }

    [Fact]
    public void A_short_recording_is_left_alone()
    {
        var r = EpisodeBuilder.Build(AddCharts(2));
        var doc = Doc(r);
        Assert.False(r.Trimmed);
        Assert.Null(doc["briefEpisodes"]);
        Assert.All(Episodes(doc), e => Assert.Null(e["brief"]));
    }

    [Fact]
    public void Episodes_cut_the_old_way_are_outdated_and_new_ones_are_not()
    {
        RecordingSession With(string json)
        {
            var s = RecordingSession.Start(Guid.NewGuid(), Guid.NewGuid(), "r", null, "https://app.test", "[]", true, false, 9222, "t");
            s.MarkCompleted(json, 10, 10, true, null);
            return s;
        }

        Assert.True(EpisodeRefresh.IsOutdated(With("""{"episodes":[],"episodesTruncated":true}""")));
        Assert.False(EpisodeRefresh.IsOutdated(With("""{"episodes":[],"episodesTruncated":true,"omittedEpisodes":3}""")));
        Assert.False(EpisodeRefresh.IsOutdated(With("""{"episodes":[],"briefEpisodes":5}""")));
        Assert.Equal(3, EpisodeRefresh.TopLevelCount("""{"episodes":[],"omittedEpisodes":3}""", "omittedEpisodes"));
        Assert.Equal(0, EpisodeRefresh.TopLevelCount("""{"episodes":[]}""", "omittedEpisodes"));
    }

    [Fact]
    public void Rebuilding_forgets_what_was_learned_from_the_old_episodes()
    {
        var s = RecordingSession.Start(Guid.NewGuid(), Guid.NewGuid(), "r", null, "https://app.test", "[]", true, false, 9222, "t");
        s.MarkCompleted("""{"episodes":[],"episodesTruncated":true}""", 10, 64, true, null);
        s.SetProposal("{}");
        s.MarkApplied();

        s.RebuildEpisodes("""{"episodes":[],"briefEpisodes":40}""", 64, true);

        Assert.Equal("", s.ProposalJson);
        Assert.Null(s.AppliedAt);
        Assert.False(EpisodeRefresh.IsOutdated(s));
        Assert.True(AutoPilotLearning.NeedsLearning(s));
    }
}
