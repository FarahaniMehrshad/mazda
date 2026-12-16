using System.Text;
using MediatR;
using Mazda.Domain.Common;
using System.Text.Json;
using Mazda.Application.Common.Abstractions;
using Mazda.Domain.Modules.Signatures;
using Mazda.Domain.Modules.Workspaces;

namespace Mazda.Application.Modules.Workspaces;

/// <summary>
/// A signature elsewhere in the app whose functions a signature that is still
/// learning may use. <see cref="Distance"/> counts the steps through the
/// workspace tree between the two (0: the same workspace).
/// </summary>
public sealed record UsableSignature(
    Signature Signature,
    IReadOnlyList<Signature> Dependencies,
    string Namespace,
    string Path,
    int Distance);

/// <summary>One function another signature already has, with the name it is called by.</summary>
public sealed record UsableFunction(UsableSignature Owner, SignatureFunction Function, string QualifiedName);

/// <summary>
/// The functions Mazda already has elsewhere in a signature's app: every other
/// signature under its top-level workspace, cousins included, nearest first.
/// Learning uses them instead of learning the same thing again.
/// </summary>
public sealed class UsableCatalogue(IReadOnlyList<UsableSignature> signatures)
{
    public static readonly UsableCatalogue Empty = new(Array.Empty<UsableSignature>());

    /// <summary>Nearest first.</summary>
    public IReadOnlyList<UsableSignature> Signatures { get; } = signatures;

    public IReadOnlyList<UsableFunction> Functions { get; } = signatures
        .SelectMany(s => s.Signature.Functions.OrderBy(f => f.Order)
            .Select(f => new UsableFunction(s, f, RunScope.Qualify(s.Namespace, f.Name))))
        .ToList();

    public bool IsEmpty => Functions.Count == 0;

    /// <summary>
    /// The function called <paramref name="name"/>: its qualified name, or its
    /// bare name when only one signature has a function by that name.
    /// </summary>
    public UsableFunction? Find(string name)
    {
        name = name.Trim();
        var exact = Functions.FirstOrDefault(f => string.Equals(f.QualifiedName, name, StringComparison.Ordinal));
        if (exact is not null) return exact;
        var bare = Functions.Where(f => string.Equals(f.Function.Name, name, StringComparison.Ordinal)).ToList();
        return bare.Count == 1 ? bare[0] : null;
    }

    /// <summary>Why <paramref name="name"/> is not a usable function, and what is.</summary>
    public string NotFound(string name)
    {
        var dot = name.LastIndexOf('.');
        var ns = dot > 0 ? name[..dot] : null;
        var owner = ns is null ? null : Signatures.FirstOrDefault(s => string.Equals(s.Namespace, ns, StringComparison.Ordinal));
        var bare = dot > 0 ? name[(dot + 1)..] : name;
        var same = Functions.Where(f => string.Equals(f.Function.Name, bare, StringComparison.Ordinal)).ToList();
        if (same.Count > 1)
            return $"There is no function named {name}. Several signatures have {bare}: {string.Join(", ", same.Select(f => f.QualifiedName))}. Use the full name.";
        if (owner is not null)
            return $"{owner.Namespace} has no function named {bare}. It has: " +
                   string.Join(", ", owner.Signature.Functions.OrderBy(f => f.Order).Select(f => RunScope.Qualify(owner.Namespace, f.Name))) + ".";
        return $"There is no function named {name}. Mazda has: " +
               string.Join(", ", Functions.Take(40).Select(f => f.QualifiedName)) + (Functions.Count > 40 ? ", …" : "") + ".";
    }

    public const int PromptBudget = 6_000;

    /// <summary>
    /// The functions as the learning agent reads them, nearest signature first:
    /// a line per function (name, parameters, kind, first sentence). Past
    /// <paramref name="budget"/> characters, the farther signatures keep only
    /// their function names, and then only a count.
    /// </summary>
    public string Describe(int budget = PromptBudget)
    {
        if (IsEmpty) return "";
        var sb = new StringBuilder();
        var skipped = 0;
        foreach (var s in Signatures)
        {
            var fns = s.Signature.Functions.OrderBy(f => f.Order).ToList();
            if (fns.Count == 0) continue;
            var head = $"{s.Namespace}{(s.Path.Length > 0 ? $" (in {s.Path})" : "")}:";
            var full = new StringBuilder().AppendLine(head);
            foreach (var f in fns)
                full.Append("- ").Append(RunScope.Qualify(s.Namespace, f.Name)).Append('(').Append(Parameters(f.ParametersJsonSchema)).Append(") — ")
                    .Append(f.Kind == FunctionKind.State ? "reads" : "acts").Append(": ").AppendLine(FirstSentence(f.Description));
            var names = $"{head} {string.Join(", ", fns.Select(f => f.Name))}\n";
            if (sb.Length + full.Length <= budget) sb.Append(full);
            else if (sb.Length + names.Length <= budget) sb.Append(names);
            else skipped++;
        }
        if (skipped > 0) sb.AppendLine($"… and {skipped} more signature(s) farther away in the app.");
        return sb.ToString().TrimEnd();
    }

    /// <summary><c>index?: integer, name: string</c> from a JSON schema; empty when it takes none.</summary>
    public static string Parameters(string schemaJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(schemaJson);
            if (!doc.RootElement.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object) return "";
            var required = doc.RootElement.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array
                ? req.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            var parts = new List<string>();
            foreach (var p in props.EnumerateObject())
            {
                var type = p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("enum", out var en) && en.ValueKind == JsonValueKind.Array
                    ? string.Join("|", en.EnumerateArray().Take(6).Select(v => v.ToString()))
                    : p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("type", out var t) ? t.ToString() : "any";
                parts.Add($"{p.Name}{(required.Contains(p.Name) ? "" : "?")}: {type}");
            }
            return parts.Count > 8 ? string.Join(", ", parts.Take(8)) + ", …" : string.Join(", ", parts);
        }
        catch (JsonException) { return "…"; }
    }

    public static string FirstSentence(string text)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        var end = text.IndexOf(". ", StringComparison.Ordinal);
        var s = end > 0 ? text[..(end + 1)] : text;
        return s.Length <= 200 ? s : s[..199] + "…";
    }
}

/// <summary>
/// Finds the functions a signature may reuse: those of every other signature
/// under its top-level workspace (cousins included), nearest in the tree first.
/// A signature in no workspace reuses nothing.
/// </summary>
public sealed class WorkspaceNeighbours(
    IWorkspaceRepository workspaces,
    ISignatureRepository signatures,
    IEffectiveSignatureResolver effective)
{
    public async Task<UsableCatalogue> ForSignatureAsync(Guid signatureId, Guid ownerId, CancellationToken ct = default)
    {
        var self = await signatures.FindByIdAsync(signatureId, ownerId, ct);
        if (self?.WorkspaceId is not { } wsId) return UsableCatalogue.Empty;
        var all = await workspaces.ListAsync(ownerId, ct);
        var tree = WorkspaceTree.Subtree(all, TopOf(all, wsId));
        if (tree.Count == 0) return UsableCatalogue.Empty;
        var others = (await signatures.ListByWorkspacesAsync(tree.Select(w => w.Id).ToList(), ownerId, ct))
            .Where(s => s.Id != self.Id).ToList();
        var closures = new Dictionary<Guid, IReadOnlyList<Signature>>();
        async Task Close(Signature s)
        {
            if (s.DependencyIds.Count == 0 || closures.ContainsKey(s.Id)) return;
            var resolved = await effective.ResolveAsync(s.Id, ownerId, ct);
            if (resolved is not null) closures[s.Id] = resolved.Where(d => d.Id != s.Id).ToList();
        }
        foreach (var s in others) await Close(s);
        // Dependencies outside the tree are usable too; they need their own dependencies to run.
        foreach (var dep in closures.Values.SelectMany(d => d).DistinctBy(d => d.Id).ToList()) await Close(dep);
        return new UsableCatalogue(Build(tree, self.Id, wsId, others, closures));
    }

    /// <summary>The top-level workspace above <paramref name="workspaceId"/>.</summary>
    public static Guid TopOf(IReadOnlyList<Workspace> all, Guid workspaceId)
    {
        var byId = all.ToDictionary(w => w.Id);
        var cur = workspaceId;
        var seen = new HashSet<Guid>();
        while (byId.TryGetValue(cur, out var w) && w.ParentId is { } parent && byId.ContainsKey(parent) && seen.Add(cur)) cur = parent;
        return cur;
    }

    /// <summary>
    /// Pure assembly, kept separate for tests: names as a workspace run of the
    /// whole tree would call them, ordered by tree distance from
    /// <paramref name="selfWorkspaceId"/>, then tree order. The learning
    /// signature itself and signatures without functions are left out.
    /// </summary>
    public static IReadOnlyList<UsableSignature> Build(
        IReadOnlyList<Workspace> tree,
        Guid selfId,
        Guid selfWorkspaceId,
        IReadOnlyList<Signature> others,
        IReadOnlyDictionary<Guid, IReadOnlyList<Signature>> closures)
    {
        var scope = WorkspaceScopeResolver.Build(tree, others.Where(s => s.Id != selfId).ToList(), closures);
        var parent = tree.ToDictionary(w => w.Id, w => w.ParentId);
        List<Guid> Chain(Guid id)
        {
            var chain = new List<Guid>();
            Guid? cur = id;
            while (cur is { } c && parent.ContainsKey(c) && !chain.Contains(c)) { chain.Add(c); cur = parent[c]; }
            return chain;
        }
        var mine = Chain(selfWorkspaceId);
        int DistanceTo(Guid? ws)
        {
            if (ws is not { } id || !parent.ContainsKey(id)) return int.MaxValue; // shared, outside the tree
            var theirs = Chain(id);
            var up = mine.FindIndex(theirs.Contains);
            return up < 0 ? int.MaxValue : up + theirs.IndexOf(mine[up]);
        }

        return scope.Signatures
            .Where(s => s.Signature.Id != selfId && s.Signature.Functions.Count > 0)
            .Select((s, i) => (Usable: new UsableSignature(
                s.Signature,
                closures.TryGetValue(s.Signature.Id, out var deps) ? deps : Array.Empty<Signature>(),
                s.Namespace,
                string.Join(" › ", scope.PathOf(s.WorkspaceId)),
                DistanceTo(s.WorkspaceId)), Order: i))
            .OrderBy(x => x.Usable.Distance).ThenBy(x => x.Order)
            .Select(x => x.Usable)
            .ToList();
    }
}

/// <summary>One function learning may reuse, for the Learn page.</summary>
public sealed record UsableFunctionDto(string Name, string Kind, string Description, string Signature, string Path);

/// <summary>The functions other signatures of the app already have, nearest first.</summary>
public record GetUsableFunctionsQuery(Guid SignatureId) : IRequest<Result<IReadOnlyList<UsableFunctionDto>>>;

public class GetUsableFunctionsHandler(WorkspaceNeighbours neighbours, ICurrentUser me)
    : IRequestHandler<GetUsableFunctionsQuery, Result<IReadOnlyList<UsableFunctionDto>>>
{
    public async Task<Result<IReadOnlyList<UsableFunctionDto>>> Handle(GetUsableFunctionsQuery q, CancellationToken ct)
    {
        if (me.UserId is null)
            return Result.Failure<IReadOnlyList<UsableFunctionDto>>(Error.Validation("Not authenticated."));
        var usable = await neighbours.ForSignatureAsync(q.SignatureId, me.UserId.Value, ct);
        return Result.Success<IReadOnlyList<UsableFunctionDto>>(usable.Functions
            .Select(f => new UsableFunctionDto(f.QualifiedName, f.Function.Kind.ToString(),
                UsableCatalogue.FirstSentence(f.Function.Description), f.Owner.Signature.Name, f.Owner.Path))
            .ToList());
    }
}
