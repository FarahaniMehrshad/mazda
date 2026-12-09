namespace Mazda.Application.Modules.AutoLearn;

/// <summary>
/// The checks on every agent action. Mazda blocks nothing the app itself
/// allows (the author accepted responsibility for that before the run): the
/// only rule is that the tab stays on the app's own sites, since a recording of
/// another site teaches nothing about this one. The rest only catches the
/// model's mistakes (a stale ref, a missing argument).
/// </summary>
public static class DriverSafety
{
    /// <summary>Operations that act on a control and so need a known ref.</summary>
    private static readonly HashSet<string> NeedsRef = new(StringComparer.Ordinal) { "click", "hover", "type", "select", "drag" };

    /// <summary>What the agent may still do while the tab is outside the allowed sites.</summary>
    private static readonly HashSet<string> AllowedOutside = new(StringComparer.Ordinal) { "observe", "navigate", "back", "wait", "screenshot" };

    /// <summary>
    /// Null when the command may run, else the refusal the agent is shown.
    /// <paramref name="last"/> is the snapshot the agent's refs come from.
    /// </summary>
    public static string? Check(DriverCommand cmd, PageSnapshot? last, IReadOnlyCollection<string> allowedOrigins)
    {
        var outside = last is not null && !IsAllowed(last.Url, allowedOrigins);
        if (outside && !AllowedOutside.Contains(cmd.Op))
            return $"The tab is on {PageSnapshot.OriginOf(last!.Url) ?? last!.Url}, outside the app's sites " +
                   $"({string.Join(", ", allowedOrigins)}). Use back, or navigate to an allowed page, first.";

        if (cmd.Op == "navigate")
        {
            var target = Resolve(cmd.Url, last?.Url);
            if (target is null) return "navigate needs an http(s) url.";
            if (!IsAllowed(target, allowedOrigins))
                return $"{PageSnapshot.OriginOf(target)} is not one of the app's sites ({string.Join(", ", allowedOrigins)}).";
            return null;
        }

        SnapshotElement? el = null;
        if (NeedsRef.Contains(cmd.Op) || cmd.Ref is not null)
        {
            if (string.IsNullOrWhiteSpace(cmd.Ref)) return $"{cmd.Op} needs a ref from the latest snapshot (like e12).";
            el = last?.Find(cmd.Ref);
            if (el is null) return $"There is no {cmd.Ref} in the latest snapshot. Call snapshot to get current refs.";
            if (el.Disabled && cmd.Op is "click" or "type" or "select" or "drag") return $"{cmd.Ref} is disabled.";
        }

        if (cmd.Op == "drag")
        {
            if (string.IsNullOrWhiteSpace(cmd.To) && string.IsNullOrWhiteSpace(cmd.ToText))
                return "drag needs where to drop: to (a ref from the latest snapshot) or to_text (visible text of the drop area).";
            if (!string.IsNullOrWhiteSpace(cmd.To))
            {
                if (last?.Find(cmd.To) is null) return $"There is no {cmd.To} in the latest snapshot. Call snapshot to get current refs.";
                if (cmd.To == cmd.Ref) return "drag needs a different place to drop than the item itself.";
            }
        }

        if (cmd.Op == "type" && cmd.Text is null) return "type needs text.";
        if (cmd.Op == "select" && string.IsNullOrWhiteSpace(cmd.Option)) return "select needs the option's label.";
        if (cmd.Op == "press" && string.IsNullOrWhiteSpace(cmd.Key)) return "press needs a key, like Enter or Escape.";
        return null;
    }

    public static bool IsAllowed(string url, IReadOnlyCollection<string> allowedOrigins)
    {
        var origin = PageSnapshot.OriginOf(url);
        if (origin is null) return url is "about:blank" or "";
        return allowedOrigins.Count == 0 || allowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>An absolute http(s) url, resolving a relative one against the current page.</summary>
    public static string? Resolve(string? url, string? current)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var abs))
            return abs.Scheme is "http" or "https" ? abs.ToString() : null;
        if (current is not null && Uri.TryCreate(current, UriKind.Absolute, out var baseUri)
            && Uri.TryCreate(baseUri, url.Trim(), out var rel) && rel.Scheme is "http" or "https")
            return rel.ToString();
        return null;
    }
}
