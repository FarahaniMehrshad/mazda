using System.Text;
using System.Text.Json;
using Mazda.Domain.Modules.Signatures;

namespace Mazda.Application.Common.Abstractions;

/// <summary>What a run targets: one signature (with its dependencies) or a workspace subtree.</summary>
public enum RunScopeKind { Signature, Workspace }

/// <summary>A workspace in a run's scope. <see cref="ParentId"/> is null for the scope's root.</summary>
public sealed record ScopeWorkspace(Guid Id, string Name, string Description, Guid? ParentId);

/// <summary>
/// One signature taking part in a run, with the namespace its functions are
/// called by. An empty <see cref="Namespace"/> means the functions keep their
/// bare names (the root of a signature run). <see cref="UsedBy"/> lists the
/// signatures in scope that depend on this one (directly or transitively), so
/// narrowing to them keeps it.
/// </summary>
public sealed record ScopedSignature(
    Signature Signature,
    string Namespace,
    Guid? WorkspaceId,
    IReadOnlyList<Guid> UsedBy);

/// <summary>A catalogue function with the name a plan step calls it by.</summary>
public sealed record ScopedFunction(ScopedSignature Owner, SignatureFunction Function, string QualifiedName);

/// <summary>
/// Everything a run can use: the signatures whose functions are gathered,
/// planned and executed, and (for a workspace run) the workspace tree they
/// sit in. The gatherer, planner and interpreter all read the same scope, so
/// the name the planner writes is always the name the harness dispatches on.
/// </summary>
public sealed record RunScope(
    RunScopeKind Kind,
    Guid TargetId,
    string Name,
    string Description,
    IReadOnlyList<ScopeWorkspace> Workspaces,
    IReadOnlyList<ScopedSignature> Signatures)
{
    /// <summary>
    /// The scope of a signature run: the root's functions keep their bare names,
    /// each dependency's are prefixed with its sanitized name (<c>Cart.AddItem</c>).
    /// These are the names plans have always used.
    /// </summary>
    public static RunScope ForSignature(Signature root, IReadOnlyList<Signature>? dependencies)
    {
        var list = new List<ScopedSignature> { new(root, "", root.WorkspaceId, Array.Empty<Guid>()) };
        if (dependencies is not null)
            foreach (var dep in dependencies.Where(d => d.Id != root.Id))
                list.Add(new ScopedSignature(dep, SanitizeNamespace(dep.Name), dep.WorkspaceId, new[] { root.Id }));
        return new RunScope(RunScopeKind.Signature, root.Id, root.Name, root.HumanDescription,
            Array.Empty<ScopeWorkspace>(), list);
    }

    /// <summary>The signature a signature run targets; null for a workspace run.</summary>
    public Signature? RootSignature => Kind == RunScopeKind.Signature
        ? Signatures.FirstOrDefault(s => s.Signature.Id == TargetId)?.Signature
        : null;

    /// <summary>Provenance label stored with the gathered state.</summary>
    public string Label => RootSignature is { } root
        ? (string.IsNullOrWhiteSpace(root.Version) ? root.Name : $"{root.Name}@{root.Version}")
        : $"workspace {Name}";

    /// <summary>Every function in scope, signatures in scope order, each in catalogue order.</summary>
    public IEnumerable<ScopedFunction> Functions =>
        Signatures.SelectMany(s => s.Signature.Functions.OrderBy(f => f.Order)
            .Select(f => new ScopedFunction(s, f, Qualify(s.Namespace, f.Name))));

    public bool HasActions => Functions.Any(f => f.Function.Kind == FunctionKind.Action);

    /// <summary>
    /// Keep the signatures whose namespaces are listed, plus every dependency
    /// they pulled in. The workspace tree is kept whole so paths still read.
    /// </summary>
    public RunScope Narrow(IReadOnlyCollection<string> namespaces)
    {
        var pickedIds = Signatures.Where(s => namespaces.Contains(s.Namespace, StringComparer.Ordinal))
            .Select(s => s.Signature.Id).ToHashSet();
        var keep = Signatures.Where(s => pickedIds.Contains(s.Signature.Id)
            || s.UsedBy.Any(pickedIds.Contains)).ToList();
        return this with { Signatures = keep };
    }

    /// <summary>
    /// <see cref="Narrow"/>, unless what is left has no action function: sections
    /// that only read the page cannot make a plan, so the planner then gets the
    /// whole workspace and decides (it may well find nothing to do).
    /// </summary>
    public RunScope NarrowForPlanning(IReadOnlyCollection<string> namespaces)
    {
        var narrowed = Narrow(namespaces);
        return narrowed.HasActions || !HasActions ? narrowed : this;
    }

    /// <summary>The names of the workspaces from the scope's root down to <paramref name="workspaceId"/>.</summary>
    public IReadOnlyList<string> PathOf(Guid? workspaceId)
    {
        var byId = Workspaces.ToDictionary(w => w.Id);
        var path = new List<string>();
        var guard = 0;
        while (workspaceId is { } id && byId.TryGetValue(id, out var ws) && guard++ < 64)
        {
            path.Add(ws.Name);
            workspaceId = ws.ParentId;
        }
        path.Reverse();
        return path;
    }

    public static string Qualify(string ns, string functionName)
        => string.IsNullOrEmpty(ns) ? functionName : $"{ns}.{functionName}";

    /// <summary>
    /// A signature name made safe as a call prefix: whitespace removed, every
    /// other non letter-or-digit becomes '_'. Empty input gives "dep".
    /// </summary>
    public static string SanitizeNamespace(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsWhiteSpace(c)) continue;
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        }
        return sb.Length == 0 ? "dep" : sb.ToString();
    }

    // ── Stored form (Generation.ScopeJson) ───────────────────────────

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// What a workspace run used, saved with the run: the signatures and the
    /// names their functions were called by, the workspace tree, and why the
    /// section picker chose them. Execution rebuilds its scope from this, so a
    /// rename between planning and running cannot change a call's name.
    /// </summary>
    public string ToStoredJson(string? selectionReasoning) => JsonSerializer.Serialize(new StoredScope(
        Name,
        selectionReasoning,
        Workspaces.Select(w => new StoredWorkspace(w.Id, w.Name, w.ParentId)).ToList(),
        Signatures.Select(s => new StoredSignature(s.Signature.Id, s.Signature.Name, s.Namespace, s.WorkspaceId, s.UsedBy)).ToList()),
        JsonOpts);

    public static StoredScope? ParseStored(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<StoredScope>(json, JsonOpts); }
        catch (JsonException) { return null; }
    }

    public sealed record StoredScope(
        string Name,
        string? Reasoning,
        IReadOnlyList<StoredWorkspace> Workspaces,
        IReadOnlyList<StoredSignature> Signatures);

    public sealed record StoredWorkspace(Guid Id, string Name, Guid? ParentId);

    public sealed record StoredSignature(Guid Id, string Name, string Namespace, Guid? WorkspaceId, IReadOnlyList<Guid>? UsedBy);
}
