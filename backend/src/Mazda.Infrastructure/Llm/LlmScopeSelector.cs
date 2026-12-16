using System.Text;
using System.Text.Json;
using OpenAI.Chat;
using Mazda.Application.Common.Abstractions;
using Mazda.Domain.Modules.Signatures;

namespace Mazda.Infrastructure.Llm;

/// <summary>
/// The section picker of a workspace run. Reads the workspace tree as an
/// outline (names and descriptions of workspaces, signatures and their
/// functions; no schemas, bodies or page state) and returns the signatures
/// the request needs. The planner then sees only those, so a big workspace
/// still gets a narrow plan.
///
/// Small scopes skip the call: with <see cref="SkipAtOrBelow"/> signatures or
/// fewer, every signature is used.
/// </summary>
public class LlmScopeSelector(ILlmGateway llm) : IScopeSelector
{
    /// <summary>With this many signatures or fewer, all are used and no LLM call is made.</summary>
    public const int SkipAtOrBelow = 3;

    /// <summary>Most characters the outline may take. Past it, function lines are dropped (signature lines stay).</summary>
    public const int OutlineBudgetChars = 60_000;

    private const string SystemPrompt = """
        You pick which parts of a web app a request needs. You get the
        request, the page that is open now, and an OUTLINE of one workspace:
        nested workspaces (sections of the app), the signatures in each (one
        per component or screen, each with a namespace in [brackets]) and the
        functions each signature offers.

        Pick every signature whose functions are needed to do the WHOLE
        request, and only those. Include:
          • the signatures of every section the request touches;
          • a signature that navigates to a section (menus, tabs, sidebar
            links) when the request needs a section that is probably not the
            page open now, or when you cannot tell.
        Leave out sections the request does not touch.

        If nothing in the outline can do the request, pick nothing and say why.

        Output JSON only, no prose, no code fences:
        { "reasoning": "1-2 short sentences in English", "signatures": ["Namespace", ...] }
        Each entry is a namespace exactly as written in [brackets].
        """;

    public async Task<ScopeSelection> SelectAsync(
        RunScope scope,
        string userPrompt,
        string? pageUrl,
        string? pageTitle,
        CancellationToken ct = default)
    {
        var all = scope.Signatures.Select(s => s.Namespace).ToList();
        if (scope.Signatures.Count <= SkipAtOrBelow)
            return new ScopeSelection(all, null, 0);

        var outline = BuildOutline(scope, OutlineBudgetChars);
        var page = string.IsNullOrWhiteSpace(pageUrl) && string.IsNullOrWhiteSpace(pageTitle)
            ? "(unknown)"
            : $"{pageTitle?.Trim()} — {pageUrl?.Trim()}";
        var userMsg = $"Request:\n{userPrompt.Trim()}\n\nPage open now: {page}\n\nOutline:\n{outline}";

        var chat = await llm.ChatAsync(LlmTier.Analyzer, "scope", ct);
        var completion = await chat.CompleteChatSafeAsync(
            new List<ChatMessage> { new SystemChatMessage(SystemPrompt), new UserChatMessage(userMsg) },
            new ChatCompletionOptions { ResponseFormat = ChatResponseFormat.CreateJsonObjectFormat() },
            ct);
        var raw = LlmComponentAnalyzer.StripCodeFences(completion.TextOr("{}"));
        var (picked, reasoning) = Parse(raw, scope.Signatures.Select(s => (s.Namespace, s.Signature.Name)).ToList());
        return new ScopeSelection(picked, reasoning, completion.Tokens);
    }

    /// <summary>
    /// Read the picker's answer, in the scope's order. An entry matches a
    /// namespace in any case, or a signature's name when only one signature
    /// has it. When it named sections but none matched, the reasoning (which
    /// argued for them) is replaced by a reason that says so. Unreadable
    /// output throws, like the planner's.
    /// </summary>
    internal static (IReadOnlyList<string> Picked, string? Reasoning) Parse(
        string raw, IReadOnlyList<(string Namespace, string Name)> valid)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(raw); }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"The section picker returned non-JSON content. First 200 chars: {raw[..Math.Min(200, raw.Length)]}", ex);
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("The section picker returned JSON that isn't an object.");
            var reasoning = root.TryGetProperty("reasoning", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetString() : null;
            var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("signatures", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var e in arr.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.String && e.GetString() is { } ns && ns.Trim().Trim('[', ']').Trim() is { Length: > 0 } w)
                        wanted.Add(w);
            var uniqueNames = valid.GroupBy(v => v.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var picked = valid
                .Where(v => wanted.Contains(v.Namespace) || (uniqueNames.Contains(v.Name.Trim()) && wanted.Contains(v.Name.Trim())))
                .Select(v => v.Namespace).ToList();
            if (picked.Count == 0 && wanted.Count > 0)
                reasoning = $"The section picker named sections this workspace does not have ({string.Join(", ", wanted)}). Try again, or run the signature itself.";
            return (picked, reasoning);
        }
    }

    /// <summary>
    /// The workspace as an indented outline. Each function gets one line: kind,
    /// name and the first sentence of its description. When the outline would
    /// pass <paramref name="budget"/>, function lines go first; workspaces and
    /// signatures always stay, so every namespace can still be picked.
    /// </summary>
    internal static string BuildOutline(RunScope scope, int budget)
    {
        var full = Render(scope, withFunctions: true);
        return full.Length <= budget ? full : Render(scope, withFunctions: false);
    }

    private static string Render(RunScope scope, bool withFunctions)
    {
        var sb = new StringBuilder();
        var inTree = scope.Workspaces.Select(w => w.Id).ToHashSet();

        void Sig(ScopedSignature s, string indent)
        {
            sb.Append(indent).Append("- signature ").Append(s.Signature.Name)
              .Append(" [").Append(s.Namespace).Append(']');
            var d = FirstSentence(s.Signature.HumanDescription, 200);
            if (d.Length > 0) sb.Append(": ").Append(d);
            sb.AppendLine();
            if (!withFunctions) return;
            foreach (var f in s.Signature.Functions.OrderBy(f => f.Order))
            {
                sb.Append(indent).Append("    · ")
                  .Append(f.Kind == FunctionKind.State ? "reads " : "does ")
                  .Append(f.Name);
                var fd = FirstSentence(f.Description, 140);
                if (fd.Length > 0) sb.Append(": ").Append(fd);
                sb.AppendLine();
            }
        }

        void Ws(ScopeWorkspace w, string indent)
        {
            sb.Append(indent).Append("workspace ").Append(w.Name);
            var d = FirstSentence(w.Description, 300);
            if (d.Length > 0) sb.Append(": ").Append(d);
            sb.AppendLine();
            foreach (var s in scope.Signatures.Where(s => s.WorkspaceId == w.Id)) Sig(s, indent + "  ");
            foreach (var c in scope.Workspaces.Where(c => c.ParentId == w.Id)) Ws(c, indent + "  ");
        }

        foreach (var top in scope.Workspaces.Where(w => w.ParentId is null || !inTree.Contains(w.ParentId.Value)))
            Ws(top, "");
        var outside = scope.Signatures.Where(s => s.WorkspaceId is not { } id || !inTree.Contains(id)).ToList();
        if (outside.Count > 0)
        {
            sb.AppendLine("components the signatures above embed:");
            foreach (var s in outside) Sig(s, "  ");
        }
        return sb.ToString();
    }

    /// <summary>The first sentence of <paramref name="text"/>, on one line, at most <paramref name="max"/> characters.</summary>
    internal static string FirstSentence(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var cut = line.IndexOfAny(new[] { '.', '!', '?' });
        if (cut > 0 && cut < line.Length - 1) line = line[..(cut + 1)];
        return line.Length <= max ? line : line[..(max - 1)].TrimEnd() + "…";
    }
}
