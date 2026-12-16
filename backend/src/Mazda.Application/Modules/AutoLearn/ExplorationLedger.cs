using System.Text;

namespace Mazda.Application.Modules.AutoLearn;

/// <summary>
/// What the run has explored so far, kept compact: each agent call is a fresh,
/// short conversation, and this is its memory of the ones before. It holds one
/// line per finished section and the controls seen in snapshots but never
/// acted on, which points the agent at what is left. Thread-safe.
/// </summary>
public sealed class ExplorationLedger
{
    public const int MaxSectionLines = 40;
    public const int MaxUntried = 40;
    public const int LineBudget = 240;

    private readonly object _lock = new();
    private readonly List<string> _sections = new();
    /// <summary>Seen controls, in the order first seen: key → display.</summary>
    private readonly Dictionary<string, string> _seen = new(StringComparer.Ordinal);
    private readonly List<string> _seenOrder = new();
    private readonly HashSet<string> _acted = new(StringComparer.Ordinal);
    private int _sectionCount;

    public int SectionCount { get { lock (_lock) return _sectionCount; } }

    /// <summary>Remembers the controls on a page the agent looked at.</summary>
    public void Saw(PageSnapshot page)
    {
        lock (_lock)
        {
            foreach (var e in page.Elements)
            {
                if (e.Disabled) continue;
                var key = Key(e);
                if (key is null || _seen.ContainsKey(key)) continue;
                _seen[key] = Display(e, page);
                _seenOrder.Add(key);
            }
        }
    }

    /// <summary>Remembers that the agent used this control.</summary>
    public void Acted(SnapshotElement? e)
    {
        if (e is null || Key(e) is not { } key) return;
        lock (_lock) _acted.Add(key);
    }

    private readonly Dictionary<string, int> _used = new(StringComparer.Ordinal);

    /// <summary>Remembers that the agent ran one of Mazda's existing functions.</summary>
    public void Used(string qualifiedName)
    {
        lock (_lock) _used[qualifiedName] = _used.GetValueOrDefault(qualifiedName) + 1;
    }

    /// <summary>Adds a finished section: <c>#4 [Edit dialog] Rename a todo → learned: …</c>.</summary>
    public void Finished(int ordinal, string area, string intent, int part, string outcome, string? learned, string? summary)
    {
        var sb = new StringBuilder();
        sb.Append('#').Append(ordinal + 1).Append(" [").Append(area).Append("] ").Append(intent);
        if (part > 1) sb.Append(" (part ").Append(part).Append(')');
        sb.Append(" → ").Append(outcome.ToLowerInvariant());
        var what = !string.IsNullOrWhiteSpace(learned) ? learned : summary;
        if (!string.IsNullOrWhiteSpace(what)) sb.Append(": ").Append(what.ReplaceLineEndings(" ").Trim());
        lock (_lock)
        {
            _sectionCount++;
            _sections.Add(SnapshotText.Clip(sb.ToString(), LineBudget));
        }
    }

    /// <summary>Controls seen but never used, oldest first, at most <paramref name="max"/>.</summary>
    public IReadOnlyList<string> Untried(int max = MaxUntried)
    {
        lock (_lock) return _seenOrder.Where(k => !_acted.Contains(k)).Select(k => _seen[k]).Take(max).ToList();
    }

    /// <summary>The ledger as the agent reads it at the start of a call.</summary>
    public string Describe()
    {
        List<string> lines;
        lock (_lock) lines = _sections.ToList();
        var untried = Untried();
        var sb = new StringBuilder();
        if (lines.Count == 0) sb.AppendLine("Sections so far: none yet; this is the first one.");
        else
        {
            sb.AppendLine($"Sections so far ({lines.Count}):");
            // The oldest drop out first; the count above still tells how many there were.
            if (lines.Count > MaxSectionLines) sb.AppendLine("…");
            foreach (var l in lines.Skip(Math.Max(0, lines.Count - MaxSectionLines))) sb.Append("- ").AppendLine(l);
        }
        List<KeyValuePair<string, int>> used;
        lock (_lock) used = _used.ToList();
        if (used.Count > 0)
        {
            sb.AppendLine();
            sb.Append("Existing functions used so far (not recorded): ")
              .AppendLine(string.Join(", ", used.Select(u => u.Value > 1 ? $"{u.Key} ×{u.Value}" : u.Key)));
        }
        if (untried.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Seen but never tried yet:");
            foreach (var u in untried) sb.Append("- ").AppendLine(u);
        }
        return sb.ToString().TrimEnd();
    }

    private static string? Key(SnapshotElement e)
    {
        var name = e.Name.Trim();
        if (name.Length == 0) return null;
        return $"{(e.Role.Length > 0 ? e.Role : e.Tag)}|{name.ToLowerInvariant()}";
    }

    private static string Display(SnapshotElement e, PageSnapshot page)
    {
        var where = page.Dialog is { } d ? $" (in dialog \"{SnapshotText.Clip(d, 40)}\")" : "";
        return $"{(e.Role.Length > 0 ? e.Role : e.Tag)} \"{SnapshotText.Clip(e.Name.Trim(), 60)}\"{where}";
    }
}
