using System.Text.RegularExpressions;
using Mazda.Application.Common.Abstractions;
using Mazda.Domain.Modules.Recordings;

namespace Mazda.Application.Modules.Recordings;

/// <summary>
/// Recordings whose episodes were cut the old way: past the budget the
/// builder dropped the end of the recording and said only
/// <c>episodesTruncated</c>. Their raw events are still stored, so the
/// episodes can be rebuilt by the current builder, which shortens episodes
/// before it leaves any out (and then counts them in <c>omittedEpisodes</c>).
/// </summary>
public static class EpisodeRefresh
{
    /// <summary>Cut the old way: truncated, with no count of what was left out.</summary>
    public static bool IsOutdated(RecordingSession r) =>
        r.Status == RecordingStatus.Completed
        && r.EpisodesJson.Contains("\"episodesTruncated\":true", StringComparison.Ordinal)
        && !r.EpisodesJson.Contains("\"omittedEpisodes\":", StringComparison.Ordinal);

    /// <summary>
    /// Rebuilds an outdated recording's episodes from its events (which also
    /// forgets what was learned from the old ones). False when it is not
    /// outdated or its events are gone. The caller saves.
    /// </summary>
    public static async Task<bool> RebuildIfOutdatedAsync(IRecordingRepository recordings, RecordingSession r, CancellationToken ct)
    {
        if (!IsOutdated(r)) return false;
        var events = await recordings.ListAllEventsAsync(r.Id, ct);
        if (events.Count == 0) return false;
        var built = EpisodeBuilder.Build(events);
        // A recorder cap still counts as truncated; the builder only knows what it trimmed.
        r.RebuildEpisodes(built.Json, built.ActionCount, built.Trimmed || events.Any(e => e.Kind == "limit"));
        return true;
    }

    /// <summary>Episodes in a stored document; 0 when it does not parse.</summary>
    public static int EpisodeCount(string episodesJson)
    {
        if (string.IsNullOrWhiteSpace(episodesJson)) return 0;
        try { return ((System.Text.Json.Nodes.JsonNode.Parse(episodesJson) as System.Text.Json.Nodes.JsonObject)?["episodes"] as System.Text.Json.Nodes.JsonArray)?.Count ?? 0; }
        catch (System.Text.Json.JsonException) { return 0; }
    }

    /// <summary>A top-level counter the builder writes last, e.g. "omittedEpisodes"; 0 when absent.</summary>
    public static int TopLevelCount(string episodesJson, string key)
    {
        if (string.IsNullOrEmpty(episodesJson)) return 0;
        var m = Regex.Match(episodesJson, $"\"{Regex.Escape(key)}\":(\\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
    }
}
