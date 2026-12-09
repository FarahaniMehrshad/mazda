using System.Text;
using System.Text.Json.Nodes;

namespace Mazda.Application.Modules.AutoLearn;

/// <summary>A visible control the agent can act on, by <see cref="Ref"/>.</summary>
public sealed record SnapshotElement(
    string Ref,
    string Role,
    string Name,
    string Tag,
    string? Type,
    string? Value,
    /// A password / card / OTP field, or one under data-mz-mask: never typed into, value never shown.
    bool Sensitive,
    bool Disabled,
    bool? Checked,
    bool? Expanded,
    /// Key of the region it sits in.
    string Region,
    bool InView,
    /// Option labels of a native select.
    IReadOnlyList<string>? Options,
    /// For a control with no name: what its classes or tag say ("chart icon").
    string? Hint = null,
    /// For a control with no name: its place among same-tag siblings, "3/8".
    string? Pos = null,
    /// Can be dragged (draggable=true, a CDK drag item).
    bool Draggable = false);

/// <summary>A landmark the page is made of: dialog, navigation, main, form, a headed section, …</summary>
public sealed record SnapshotRegion(string Key, string Kind, string Name);

/// <summary>The page as the driver saw it.</summary>
public sealed record PageSnapshot(
    string Url,
    string Title,
    /// Name of the open modal dialog; while one is open only its controls are listed.
    string? Dialog,
    IReadOnlyList<SnapshotRegion> Regions,
    IReadOnlyList<SnapshotElement> Elements,
    IReadOnlyList<string> Headings,
    /// Alert / status / toast texts.
    IReadOnlyList<string> Alerts,
    /// Playwright's aria snapshot of the page (or the dialog), trimmed.
    string Aria,
    /// Interactive elements on the page before the list was capped.
    int Total,
    /// Name of an open menu / dropdown / overlay; its controls are listed first.
    string? Popup = null,
    /// Controls left out because something is on top of them (a menu's backdrop, an overlay).
    int Covered = 0)
{
    public SnapshotElement? Find(string? reference)
        => reference is null ? null : Elements.FirstOrDefault(e => string.Equals(e.Ref, reference, StringComparison.Ordinal));

    /// <summary>Parses the driver's JSON. Missing fields become empty; a non-object gives null.</summary>
    public static PageSnapshot? Parse(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        static string S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;
        static bool B(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        static bool? NB(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
        static List<string> L(JsonNode? n) => (n as JsonArray ?? new JsonArray())
            .Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null)
            .OfType<string>().ToList();

        var regions = (o["regions"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Select(r => new SnapshotRegion(S(r["key"]), S(r["kind"]), S(r["name"]))).ToList();
        var elements = (o["elements"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Select(e => new SnapshotElement(
                S(e["ref"]), S(e["role"]), S(e["name"]), S(e["tag"]),
                NullIfEmpty(S(e["type"])), e["value"] is null ? null : S(e["value"]),
                B(e["sensitive"]), B(e["disabled"]), NB(e["checked"]), NB(e["expanded"]),
                S(e["region"]), e["inView"] is null || B(e["inView"]),
                e["options"] is JsonArray ? L(e["options"]) : null,
                NullIfEmpty(S(e["hint"])), NullIfEmpty(S(e["pos"])), B(e["draggable"])))
            .Where(e => e.Ref.Length > 0)
            .ToList();
        var total = o["total"] is JsonValue tv && tv.TryGetValue<int>(out var t) ? t : elements.Count;
        var covered = o["covered"] is JsonValue cv && cv.TryGetValue<int>(out var c) ? c : 0;
        return new PageSnapshot(
            S(o["url"]), S(o["title"]), NullIfEmpty(S(o["dialog"])),
            regions, elements, L(o["headings"]), L(o["alerts"]), S(o["aria"]), total,
            NullIfEmpty(S(o["popup"])), covered);
    }

    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;

    public static string? OriginOf(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")
            ? u.GetLeftPart(UriPartial.Authority).TrimEnd('/')
            : null;
}

/// <summary>
/// Text forms of a snapshot. Every form is capped: the agent gets one after
/// every action for up to dozens of turns, so nothing here may grow with the page.
/// </summary>
public static class SnapshotText
{
    public const int AgentElementCap = 150;
    public const int AgentAriaBudget = 6_000;

    /// <summary>What the agent sees after each action: what changed, then the controls by region, then the aria tree.</summary>
    public static string ForAgent(PageSnapshot s, PageSnapshot? previous, string? note = null)
    {
        var sb = new StringBuilder();
        sb.Append("Page: ").Append(s.Title.Length > 0 ? s.Title : "(untitled)").Append(" — ").AppendLine(s.Url);
        if (previous is not null) sb.Append("Changed: ").AppendLine(Diff(previous, s));
        if (!string.IsNullOrWhiteSpace(note)) sb.Append("Note: ").AppendLine(note);
        if (s.Alerts.Count > 0) sb.Append("Messages: ").AppendLine(string.Join(" | ", s.Alerts.Take(5).Select(a => Clip(a, 200))));
        if (s.Dialog is not null) sb.Append("A dialog is open: \"").Append(s.Dialog).AppendLine("\". Only its controls are listed.");
        if (s.Popup is not null) sb.Append("A menu or popup is open: \"").Append(s.Popup).AppendLine("\". Its controls are listed first; Escape closes it.");
        sb.AppendLine();
        AppendElements(sb, s, AgentElementCap, withRefs: true);
        if (s.Total > s.Elements.Count)
            sb.Append("(").Append(s.Total - s.Elements.Count).AppendLine(" more controls not listed — scroll or close the dialog to see others.)");
        if (s.Covered > 0)
            sb.Append("(").Append(s.Covered).AppendLine(" controls are not listed because something is on top of them: an open menu or overlay (Escape or close it) or a fixed bar (scroll).)");
        if (!string.IsNullOrWhiteSpace(s.Aria))
        {
            sb.AppendLine();
            sb.AppendLine("Page structure (aria):");
            sb.AppendLine(Clip(s.Aria, AgentAriaBudget));
        }
        return sb.ToString().TrimEnd();
    }

    public const int AfterNewCap = 60;
    public const int AfterUpdatedCap = 30;
    public const int AfterGoneCap = 40;
    public const int AfterTextBudget = 1_500;

    /// <summary>
    /// What the agent sees after an action: only what changed. Refs are stable
    /// across snapshots, so the controls it saw before keep their refs and need
    /// not be listed again. A new page (another path, or many new controls) gets
    /// the full <see cref="ForAgent"/> instead.
    /// </summary>
    public static string AfterAction(PageSnapshot after, PageSnapshot? before, string? note = null,
        DrawnChange? drawn = null, bool picture = false)
    {
        var redrawn = Redrawn(drawn, picture);
        if (before is null || !string.Equals(PathOf(before.Url), PathOf(after.Url), StringComparison.Ordinal))
            return WithRedrawn(redrawn, ForAgent(after, before, note));
        var was = new Dictionary<string, SnapshotElement>(StringComparer.Ordinal);
        foreach (var e in before.Elements) was.TryAdd(e.Ref, e);
        var added = after.Elements.Where(e => !was.ContainsKey(e.Ref)).ToList();
        if (added.Count > AfterNewCap) return WithRedrawn(redrawn, ForAgent(after, before, note));
        var now = after.Elements.Select(e => e.Ref).ToHashSet(StringComparer.Ordinal);
        var gone = before.Elements.Where(e => !now.Contains(e.Ref)).Select(e => e.Ref).Distinct().ToList();
        var updated = after.Elements.Where(e => was.TryGetValue(e.Ref, out var b) && Line(b) != Line(e)).ToList();

        var sb = new StringBuilder();
        if (before.Url != after.Url || before.Title != after.Title)
            sb.Append("Page: ").Append(after.Title.Length > 0 ? after.Title : "(untitled)").Append(" — ").AppendLine(after.Url);
        var diff = Diff(before, after);
        sb.Append("Changed: ").AppendLine(redrawn is not null && diff == "nothing visible" ? "only what is drawn (below)" : diff);
        if (redrawn is not null) sb.AppendLine(redrawn);
        if (!string.IsNullOrWhiteSpace(note)) sb.Append("Note: ").AppendLine(note);
        if (after.Alerts.Count > 0) sb.Append("Messages: ").AppendLine(string.Join(" | ", after.Alerts.Take(5).Select(a => Clip(a, 200))));
        if (after.Dialog is not null) sb.Append("A dialog is open: \"").Append(after.Dialog).AppendLine("\". Only its controls count now.");
        if (after.Popup is not null) sb.Append("A menu or popup is open: \"").Append(after.Popup).AppendLine("\". Escape closes it.");
        if (after.Covered > 0 && after.Covered != before.Covered)
            sb.Append("(").Append(after.Covered).AppendLine(" controls are under something on top of them and not usable until it closes.)");

        var changed = false;
        if (added.Count > 0)
        {
            changed = true;
            sb.AppendLine().AppendLine("New controls:");
            AppendElements(sb, after with { Elements = added }, AfterNewCap, withRefs: true);
        }
        if (updated.Count > 0)
        {
            changed = true;
            sb.AppendLine().AppendLine("Updated:");
            foreach (var e in updated.Take(AfterUpdatedCap)) sb.Append("  ").AppendLine(Line(e));
            if (updated.Count > AfterUpdatedCap) sb.Append("  (").Append(updated.Count - AfterUpdatedCap).AppendLine(" more)");
        }
        if (gone.Count > 0)
        {
            changed = true;
            sb.AppendLine().Append("Gone: ").Append(string.Join(", ", gone.Take(AfterGoneCap)))
                .AppendLine(gone.Count > AfterGoneCap ? $", … ({gone.Count - AfterGoneCap} more)" : "");
        }
        var newText = NewTextLines(before.Aria, after.Aria);
        if (newText.Length > 0)
        {
            changed = true;
            sb.AppendLine().AppendLine("New text on the page:").AppendLine(newText);
        }
        sb.AppendLine();
        sb.AppendLine(changed
            ? "Other controls are unchanged and keep their refs. Call snapshot to see the whole page."
            : "Nothing else changed on the page; every ref still works.");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// The line about charts an action redrew (canvas or SVG: the page's text
    /// does not show them), or null. <paramref name="picture"/>: a picture of
    /// just them comes with the result.
    /// </summary>
    public static string? Redrawn(DrawnChange? drawn, bool picture)
    {
        if (drawn is null || drawn.Areas.Count == 0) return null;
        var names = drawn.Areas.Select(a => a.Label is { } l ? $"«{Clip(l, 60)}»" : "(untitled)").Distinct().ToList();
        var what = drawn.Areas.Count == 1
            ? $"the chart {names[0]}"
            : $"{drawn.Areas.Count} charts: {string.Join(", ", names.Take(4))}{(names.Count > 4 ? ", …" : "")}";
        var tail = picture ? "a picture of just that is attached" : drawn.Why switch
        {
            "many" => "a layout change, so no picture; call screenshot if you need to see them",
            "offscreen" => "off screen, so no picture; scroll to it and call screenshot if you need to see it",
            "hover" => "no picture, as the hover was not over it",
            _ => "no picture",
        };
        return $"Redrawn: {what} ({tail}).";
    }

    private static string WithRedrawn(string? redrawn, string text) => redrawn is null ? text : redrawn + "\n" + text;

    /// <summary>The url without its query: a filter or sort in the query is the same page.</summary>
    private static string PathOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return url;
        // Hash routes ("#/settings") are pages too.
        var hash = u.Fragment.StartsWith("#/", StringComparison.Ordinal) ? u.Fragment : string.Empty;
        return u.GetLeftPart(UriPartial.Path) + hash;
    }

    /// <summary>Lines of page text that were not there before, within <see cref="AfterTextBudget"/>.</summary>
    private static string NewTextLines(string before, string after)
    {
        if (string.IsNullOrWhiteSpace(after)) return string.Empty;
        var old = before.Split('\n').Select(l => l.Trim()).ToHashSet(StringComparer.Ordinal);
        var sb = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in after.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || old.Contains(line) || !seen.Add(line)) continue;
            if (sb.Length + line.Length > AfterTextBudget) { sb.AppendLine("…"); break; }
            sb.AppendLine(Clip(line, 300));
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>One line: url, dialog and which controls appeared or went away.</summary>
    public static string Diff(PageSnapshot before, PageSnapshot after)
    {
        var parts = new List<string>();
        if (!string.Equals(before.Url, after.Url, StringComparison.Ordinal)) parts.Add($"url → {after.Url}");
        if (before.Dialog != after.Dialog)
            parts.Add(after.Dialog is null ? $"dialog \"{before.Dialog}\" closed" : $"dialog \"{after.Dialog}\" opened");
        if (before.Popup != after.Popup)
            parts.Add(after.Popup is null ? $"menu \"{before.Popup}\" closed" : $"menu \"{after.Popup}\" opened");
        static string Key(SnapshotElement e) => $"{e.Role} \"{(e.Name.Length > 0 ? e.Name : e.Hint)}\"";
        var b = before.Elements.Select(Key).ToHashSet(StringComparer.Ordinal);
        var a = after.Elements.Select(Key).ToHashSet(StringComparer.Ordinal);
        var added = after.Elements.Select(Key).Where(k => !b.Contains(k)).Distinct().ToList();
        var removed = before.Elements.Select(Key).Where(k => !a.Contains(k)).Distinct().ToList();
        if (added.Count > 0) parts.Add($"+{added.Count} ({string.Join(", ", added.Take(4))}{(added.Count > 4 ? ", …" : "")})");
        if (removed.Count > 0) parts.Add($"−{removed.Count} ({string.Join(", ", removed.Take(4))}{(removed.Count > 4 ? ", …" : "")})");
        var newAlerts = after.Alerts.Where(x => !before.Alerts.Contains(x)).ToList();
        if (newAlerts.Count > 0) parts.Add($"message: {Clip(newAlerts[0], 120)}");
        return parts.Count == 0 ? "nothing visible" : string.Join("; ", parts);
    }

    private static void AppendElements(StringBuilder sb, PageSnapshot s, int cap, bool withRefs)
    {
        var shown = 0;
        var regionNames = s.Regions.ToDictionary(r => r.Key, RegionTitle, StringComparer.Ordinal);
        foreach (var g in s.Elements.GroupBy(e => e.Region))
        {
            if (shown >= cap) break;
            var els = g.Take(cap - shown).ToList();
            sb.AppendLine(Block(regionNames.TryGetValue(g.Key, out var t) ? t : "[page]", els, withRefs));
            shown += els.Count;
        }
    }

    private static string RegionTitle(SnapshotRegion r)
        => r.Name.Length > 0 ? $"[{r.Kind} \"{Clip(r.Name, 80)}\"]" : $"[{r.Kind}]";

    private static string Block(string title, IEnumerable<SnapshotElement> els, bool withRefs)
    {
        var sb = new StringBuilder();
        sb.AppendLine(title);
        foreach (var e in els) sb.Append("  ").AppendLine(Line(e, withRefs));
        return sb.ToString().TrimEnd();
    }

    /// <summary><c>e12 textbox "Name" value="Ada" (disabled)</c>, or <c>e3 clickable (icon: chart icon) [2/5]</c></summary>
    public static string Line(SnapshotElement e, bool withRefs = true)
    {
        var sb = new StringBuilder();
        if (withRefs) sb.Append(e.Ref).Append(' ');
        sb.Append(e.Role.Length > 0 ? e.Role : e.Tag);
        if (e.Name.Length > 0) sb.Append(" \"").Append(Clip(e.Name, 100)).Append('"');
        else
        {
            sb.Append(e.Hint is { Length: > 0 } h ? $" (icon: {Clip(h, 60)})" : " (no label)");
            if (e.Pos is { Length: > 0 } p) sb.Append(" [").Append(p).Append(']');
        }
        if (e.Draggable) sb.Append(" (draggable)");
        if (e.Type is { } t && t is not ("text" or "submit" or "button")) sb.Append(" type=").Append(t);
        if (e.Sensitive) sb.Append(" (sensitive: its value is hidden)");
        else if (e.Value is { Length: > 0 } v) sb.Append(" value=\"").Append(Clip(v, 80)).Append('"');
        if (e.Checked is { } c) sb.Append(c ? " (checked)" : " (unchecked)");
        if (e.Expanded is { } x) sb.Append(x ? " (expanded)" : " (collapsed)");
        if (e.Disabled) sb.Append(" (disabled)");
        if (!e.InView) sb.Append(" (off screen)");
        if (e.Options is { Count: > 0 } o)
            sb.Append(" options: ").Append(string.Join(" | ", o.Take(12).Select(x => Clip(x, 40)))).Append(o.Count > 12 ? " | …" : "");
        return sb.ToString();
    }

    public static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
