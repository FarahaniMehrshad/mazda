using Mazda.Application.Common.Abstractions;
using Mazda.Domain.Modules.Generations;
using Mazda.Domain.Modules.Signatures;
using Mazda.Domain.Modules.Workspaces;

namespace Mazda.Application.Modules.Workspaces;

/// <summary>Tree helpers over one owner's workspaces (a user has few, so everything is in memory).</summary>
public static class WorkspaceTree
{
    /// <summary>
    /// The workspace and everything beneath it, parents before children,
    /// siblings by name. Empty when <paramref name="rootId"/> is not in the list.
    /// </summary>
    public static IReadOnlyList<Workspace> Subtree(IReadOnlyList<Workspace> all, Guid rootId)
    {
        var root = all.FirstOrDefault(w => w.Id == rootId);
        if (root is null) return Array.Empty<Workspace>();
        var children = all.Where(w => w.ParentId is not null)
            .GroupBy(w => w.ParentId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ToList());
        var result = new List<Workspace>();
        var seen = new HashSet<Guid>();
        void Walk(Workspace w)
        {
            if (!seen.Add(w.Id)) return; // a cycle slipped in: stop instead of looping
            result.Add(w);
            if (children.TryGetValue(w.Id, out var kids))
                foreach (var k in kids) Walk(k);
        }
        Walk(root);
        return result;
    }

    /// <summary>How many workspaces deep <paramref name="id"/> sits (a top workspace is 1).</summary>
    public static int Depth(IReadOnlyList<Workspace> all, Guid? id)
    {
        var byId = all.ToDictionary(w => w.Id);
        var depth = 0;
        var seen = new HashSet<Guid>();
        while (id is { } cur && byId.TryGetValue(cur, out var w) && seen.Add(cur))
        {
            depth++;
            id = w.ParentId;
        }
        return depth;
    }

    /// <summary>How many levels the subtree of <paramref name="id"/> spans (a leaf is 1).</summary>
    public static int Height(IReadOnlyList<Workspace> all, Guid id)
    {
        var sub = Subtree(all, id);
        return sub.Count == 0 ? 0 : sub.Max(w => Depth(all, w.Id)) - Depth(all, id) + 1;
    }

    /// <summary>
    /// Why <paramref name="workspace"/> cannot move under <paramref name="newParentId"/>,
    /// or null when it can: not under itself or its own descendants, the parent
    /// must exist, and the tree may not grow past <see cref="Workspace.MaxDepth"/>.
    /// </summary>
    public static string? CheckMove(IReadOnlyList<Workspace> all, Workspace workspace, Guid? newParentId)
    {
        if (newParentId is null) return null;
        if (newParentId == workspace.Id) return "A workspace cannot contain itself.";
        if (all.All(w => w.Id != newParentId)) return "That workspace does not exist.";
        if (Subtree(all, workspace.Id).Any(w => w.Id == newParentId))
            return "A workspace cannot move into one of its own workspaces.";
        if (Depth(all, newParentId) + Height(all, workspace.Id) > Workspace.MaxDepth)
            return $"Workspaces can nest at most {Workspace.MaxDepth} deep.";
        return null;
    }
}

/// <summary>
/// Builds the <see cref="RunScope"/> of a workspace run: every signature in
/// the workspace's subtree, plus the dependencies they embed, each under a
/// namespace that is unique within the run.
/// </summary>
public sealed class WorkspaceScopeResolver(
    IWorkspaceRepository workspaces,
    ISignatureRepository signatures,
    IEffectiveSignatureResolver effective)
{
    public async Task<RunScope?> ResolveAsync(Guid workspaceId, Guid ownerId, CancellationToken ct = default)
    {
        var all = await workspaces.ListAsync(ownerId, ct);
        var tree = WorkspaceTree.Subtree(all, workspaceId);
        if (tree.Count == 0) return null;
        var treeSigs = await signatures.ListByWorkspacesAsync(tree.Select(w => w.Id).ToList(), ownerId, ct);
        var closures = new Dictionary<Guid, IReadOnlyList<Signature>>();
        foreach (var sig in treeSigs.Where(s => s.DependencyIds.Count > 0))
        {
            var resolved = await effective.ResolveAsync(sig.Id, ownerId, ct);
            if (resolved is not null) closures[sig.Id] = resolved.Where(d => d.Id != sig.Id).ToList();
        }
        return Build(tree, treeSigs, closures);
    }

    /// <summary>
    /// Pure assembly, kept separate for tests. <paramref name="tree"/> starts
    /// with the run's root workspace, in tree order. Signatures come in that
    /// order (by name within a workspace), then the dependencies that live
    /// outside the tree. Signatures with no functions are left out.
    /// </summary>
    public static RunScope Build(
        IReadOnlyList<Workspace> tree,
        IReadOnlyList<Signature> treeSignatures,
        IReadOnlyDictionary<Guid, IReadOnlyList<Signature>> dependencyClosures)
    {
        var root = tree[0];
        var order = tree.Select((w, i) => (w.Id, i)).ToDictionary(x => x.Id, x => x.i);
        var ordered = treeSignatures
            .OrderBy(s => s.WorkspaceId is { } id && order.TryGetValue(id, out var i) ? i : int.MaxValue)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Who uses whom: a dependency is kept whenever a signature that embeds it is.
        var usedBy = new Dictionary<Guid, List<Guid>>();
        var extra = new List<Signature>();
        var known = ordered.Select(s => s.Id).ToHashSet();
        foreach (var sig in ordered)
        {
            if (!dependencyClosures.TryGetValue(sig.Id, out var deps)) continue;
            foreach (var dep in deps)
            {
                if (!usedBy.TryGetValue(dep.Id, out var list)) usedBy[dep.Id] = list = new List<Guid>();
                if (!list.Contains(sig.Id)) list.Add(sig.Id);
                if (known.Add(dep.Id)) extra.Add(dep);
            }
        }

        var members = ordered.Concat(extra).Where(s => s.Functions.Count > 0).ToList();
        var wsName = tree.ToDictionary(w => w.Id, w => w.Name);
        var baseCounts = members.GroupBy(s => RunScope.SanitizeNamespace(s.Name), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var scoped = new List<ScopedSignature>(members.Count);
        foreach (var sig in members)
        {
            var ns = RunScope.SanitizeNamespace(sig.Name);
            // Two signatures with the same name: tell them apart by their workspace.
            if (baseCounts[ns] > 1)
            {
                var where = sig.WorkspaceId is { } id && wsName.TryGetValue(id, out var n) ? n : "Shared";
                ns = $"{RunScope.SanitizeNamespace(where)}_{ns}";
            }
            var unique = ns;
            for (var k = 2; !taken.Add(unique); k++) unique = $"{ns}_{k}";
            scoped.Add(new ScopedSignature(sig, unique,
                sig.WorkspaceId is { } wid && order.ContainsKey(wid) ? wid : null,
                usedBy.TryGetValue(sig.Id, out var users) ? users : Array.Empty<Guid>()));
        }

        var workspacesInScope = tree.Select(w => new ScopeWorkspace(
            w.Id, w.Name, w.Description, w.Id == root.Id ? null : w.ParentId)).ToList();
        return new RunScope(RunScopeKind.Workspace, root.Id, root.Name, root.Description, workspacesInScope, scoped);
    }
}

/// <summary>
/// Loads the scope a run uses, the same way for the Run page, execution and
/// MCP: a signature with its dependencies, a whole workspace, or the part of a
/// workspace a planned run stored.
/// </summary>
public sealed class RunScopeLoader(
    ISignatureRepository signatures,
    IEffectiveSignatureResolver effective,
    WorkspaceScopeResolver workspaceScopes)
{
    public async Task<RunScope?> ForSignatureAsync(Guid signatureId, Guid ownerId, CancellationToken ct = default)
    {
        var sig = await signatures.FindByIdAsync(signatureId, ownerId, ct);
        if (sig is null) return null;
        var resolved = await effective.ResolveAsync(sig.Id, ownerId, ct);
        return RunScope.ForSignature(sig, resolved?.Where(s => s.Id != sig.Id).ToList());
    }

    public Task<RunScope?> ForWorkspaceAsync(Guid workspaceId, Guid ownerId, CancellationToken ct = default)
        => workspaceScopes.ResolveAsync(workspaceId, ownerId, ct);

    /// <summary>
    /// The scope a planned run executes with. A workspace run uses what it
    /// stored at planning time: the same signatures under the same names, so
    /// a rename in between cannot break a call. Null when the run's target is gone,
    /// or when a signature it planned with was deleted since: its steps would fail
    /// partway, after earlier steps already changed the page, so it must be planned again.
    /// </summary>
    public async Task<RunScope?> ForGenerationAsync(Generation gen, CancellationToken ct = default)
    {
        if (gen.SignatureId is { } sigId) return await ForSignatureAsync(sigId, gen.OwnerId, ct);
        if (gen.WorkspaceId is not { } wsId) return null;
        var stored = RunScope.ParseStored(gen.ScopeJson);
        if (stored is null) return null;
        var loaded = (await signatures.FindManyByIdsAsync(stored.Signatures.Select(s => s.Id).ToList(), gen.OwnerId, ct))
            .ToDictionary(s => s.Id);
        if (stored.Signatures.Any(s => !loaded.ContainsKey(s.Id))) return null;
        var scoped = stored.Signatures
            .Select(s => new ScopedSignature(loaded[s.Id], s.Namespace, s.WorkspaceId, s.UsedBy ?? Array.Empty<Guid>()))
            .ToList();
        var ws = stored.Workspaces.Select(w => new ScopeWorkspace(w.Id, w.Name, "", w.ParentId)).ToList();
        return new RunScope(RunScopeKind.Workspace, wsId, stored.Name, "", ws, scoped);
    }
}
