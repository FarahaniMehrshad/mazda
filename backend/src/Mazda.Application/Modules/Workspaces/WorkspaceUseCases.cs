using FluentValidation;
using MediatR;
using Mazda.Application.Common.Abstractions;
using Mazda.Domain.Common;
using Mazda.Domain.Modules.Signatures;
using Mazda.Domain.Modules.Workspaces;

namespace Mazda.Application.Modules.Workspaces;

// ── DTOs ──────────────────────────────────────────────────────────

/// <summary>
/// One workspace. The list is flat: the client builds the tree from
/// <see cref="ParentId"/>. Counts are of this workspace's own content only
/// (not of its children).
/// </summary>
public record WorkspaceDto(
    Guid Id,
    string Name,
    string Description,
    Guid? ParentId,
    int SignatureCount,
    int FunctionCount,
    DateTime UpdatedAt);

/// <summary>A function as the workspace page lists it.</summary>
public record CatalogueFunctionDto(string Name, string Kind, string Description);

public record CatalogueSignatureDto(Guid Id, string Name, string Description, IReadOnlyList<CatalogueFunctionDto> Functions);

/// <summary>A workspace's combined catalogue: its signatures' functions, then its child workspaces'.</summary>
public record WorkspaceCatalogueDto(
    Guid Id,
    string Name,
    string Description,
    IReadOnlyList<CatalogueSignatureDto> Signatures,
    IReadOnlyList<WorkspaceCatalogueDto> Workspaces);

internal static class WorkspaceMapper
{
    public static WorkspaceDto ToDto(this Workspace w, IReadOnlyList<Signature> signatures)
    {
        var own = signatures.Where(s => s.WorkspaceId == w.Id).ToList();
        return new WorkspaceDto(w.Id, w.Name, w.Description, w.ParentId,
            own.Count, own.Sum(s => s.Functions.Count), w.UpdatedAt);
    }
}

// ── List ──────────────────────────────────────────────────────────

public record ListWorkspacesQuery() : IRequest<Result<IReadOnlyList<WorkspaceDto>>>;

public class ListWorkspacesHandler(IWorkspaceRepository workspaces, ISignatureRepository signatures, ICurrentUser me)
    : IRequestHandler<ListWorkspacesQuery, Result<IReadOnlyList<WorkspaceDto>>>
{
    public async Task<Result<IReadOnlyList<WorkspaceDto>>> Handle(ListWorkspacesQuery _, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<IReadOnlyList<WorkspaceDto>>(Error.Validation("Not authenticated."));
        var all = await workspaces.ListAsync(me.UserId.Value, ct);
        var sigs = await signatures.ListByWorkspacesAsync(all.Select(w => w.Id).ToList(), me.UserId.Value, ct);
        return Result.Success<IReadOnlyList<WorkspaceDto>>(all.Select(w => w.ToDto(sigs)).ToList());
    }
}

// ── Create ────────────────────────────────────────────────────────

public record CreateWorkspaceCommand(string Name, string? Description, Guid? ParentId) : IRequest<Result<WorkspaceDto>>;

public class CreateWorkspaceValidator : AbstractValidator<CreateWorkspaceCommand>
{
    public CreateWorkspaceValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(Workspace.MaxNameLength);
        RuleFor(x => x.Description).MaximumLength(Workspace.MaxDescriptionLength).When(x => x.Description is not null);
    }
}

public class CreateWorkspaceHandler(IWorkspaceRepository workspaces, ICurrentUser me, IUnitOfWork uow)
    : IRequestHandler<CreateWorkspaceCommand, Result<WorkspaceDto>>
{
    public async Task<Result<WorkspaceDto>> Handle(CreateWorkspaceCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<WorkspaceDto>(Error.Validation("Not authenticated."));
        var parentId = cmd.ParentId is { } p && p != Guid.Empty ? p : (Guid?)null;
        if (parentId is not null)
        {
            var all = await workspaces.ListAsync(me.UserId.Value, ct);
            if (all.All(w => w.Id != parentId)) return Result.Failure<WorkspaceDto>(Error.NotFound("Workspace"));
            if (WorkspaceTree.Depth(all, parentId) + 1 > Workspace.MaxDepth)
                return Result.Failure<WorkspaceDto>(Error.Validation($"Workspaces can nest at most {Workspace.MaxDepth} deep."));
        }
        var ws = Workspace.Create(me.UserId.Value, cmd.Name, cmd.Description, parentId);
        await workspaces.AddAsync(ws, ct);
        await uow.SaveChangesAsync(ct);
        return Result.Success(ws.ToDto(Array.Empty<Signature>()));
    }
}

// ── Update name and description ───────────────────────────────────

public record UpdateWorkspaceCommand(Guid Id, string Name, string? Description) : IRequest<Result<WorkspaceDto>>;

public class UpdateWorkspaceValidator : AbstractValidator<UpdateWorkspaceCommand>
{
    public UpdateWorkspaceValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.Name).NotEmpty().MaximumLength(Workspace.MaxNameLength);
        RuleFor(x => x.Description).MaximumLength(Workspace.MaxDescriptionLength).When(x => x.Description is not null);
    }
}

public class UpdateWorkspaceHandler(IWorkspaceRepository workspaces, ISignatureRepository signatures, ICurrentUser me, IUnitOfWork uow)
    : IRequestHandler<UpdateWorkspaceCommand, Result<WorkspaceDto>>
{
    public async Task<Result<WorkspaceDto>> Handle(UpdateWorkspaceCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<WorkspaceDto>(Error.Validation("Not authenticated."));
        var ws = await workspaces.FindByIdAsync(cmd.Id, me.UserId.Value, ct);
        if (ws is null) return Result.Failure<WorkspaceDto>(Error.NotFound("Workspace"));
        ws.Rename(cmd.Name);
        ws.SetDescription(cmd.Description);
        await uow.SaveChangesAsync(ct);
        var sigs = await signatures.ListByWorkspacesAsync(new[] { ws.Id }, me.UserId.Value, ct);
        return Result.Success(ws.ToDto(sigs));
    }
}

// ── Move a workspace ──────────────────────────────────────────────

/// <summary>Move a workspace under another one, or to the top with a null parent.</summary>
public record MoveWorkspaceCommand(Guid Id, Guid? ParentId) : IRequest<Result<WorkspaceDto>>;

public class MoveWorkspaceHandler(IWorkspaceRepository workspaces, ISignatureRepository signatures, ICurrentUser me, IUnitOfWork uow)
    : IRequestHandler<MoveWorkspaceCommand, Result<WorkspaceDto>>
{
    public async Task<Result<WorkspaceDto>> Handle(MoveWorkspaceCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<WorkspaceDto>(Error.Validation("Not authenticated."));
        var all = await workspaces.ListAsync(me.UserId.Value, ct);
        var ws = all.FirstOrDefault(w => w.Id == cmd.Id);
        if (ws is null) return Result.Failure<WorkspaceDto>(Error.NotFound("Workspace"));
        var parentId = cmd.ParentId is { } p && p != Guid.Empty ? p : (Guid?)null;
        if (WorkspaceTree.CheckMove(all, ws, parentId) is { } why)
            return Result.Failure<WorkspaceDto>(Error.Validation(why));
        ws.MoveTo(parentId);
        await uow.SaveChangesAsync(ct);
        var sigs = await signatures.ListByWorkspacesAsync(new[] { ws.Id }, me.UserId.Value, ct);
        return Result.Success(ws.ToDto(sigs));
    }
}

// ── Delete ────────────────────────────────────────────────────────

/// <summary>
/// Delete a workspace. Nothing in it is lost: its signatures and child
/// workspaces move up to its parent (or to the top of the shelf).
/// </summary>
public record DeleteWorkspaceCommand(Guid Id) : IRequest<Result>;

public class DeleteWorkspaceHandler(IWorkspaceRepository workspaces, ISignatureRepository signatures, ICurrentUser me, IUnitOfWork uow)
    : IRequestHandler<DeleteWorkspaceCommand, Result>
{
    public async Task<Result> Handle(DeleteWorkspaceCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure(Error.Validation("Not authenticated."));
        var all = await workspaces.ListAsync(me.UserId.Value, ct);
        var ws = all.FirstOrDefault(w => w.Id == cmd.Id);
        if (ws is null) return Result.Failure(Error.NotFound("Workspace"));
        foreach (var child in all.Where(w => w.ParentId == ws.Id)) child.MoveTo(ws.ParentId);
        foreach (var sig in await signatures.ListByWorkspacesAsync(new[] { ws.Id }, me.UserId.Value, ct))
            sig.MoveToWorkspace(ws.ParentId);
        await workspaces.RemoveAsync(ws, ct);
        await uow.SaveChangesAsync(ct);
        return Result.Success();
    }
}

// ── Move a signature ──────────────────────────────────────────────

/// <summary>Put a signature in a workspace, or at the top of the shelf with null.</summary>
public record MoveSignatureToWorkspaceCommand(Guid SignatureId, Guid? WorkspaceId) : IRequest<Result>;

public class MoveSignatureToWorkspaceHandler(IWorkspaceRepository workspaces, ISignatureRepository signatures, ICurrentUser me, IUnitOfWork uow)
    : IRequestHandler<MoveSignatureToWorkspaceCommand, Result>
{
    public async Task<Result> Handle(MoveSignatureToWorkspaceCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure(Error.Validation("Not authenticated."));
        var sig = await signatures.FindByIdAsync(cmd.SignatureId, me.UserId.Value, ct);
        if (sig is null) return Result.Failure(Error.NotFound("Signature"));
        var wsId = cmd.WorkspaceId is { } w && w != Guid.Empty ? w : (Guid?)null;
        if (wsId is not null && await workspaces.FindByIdAsync(wsId.Value, me.UserId.Value, ct) is null)
            return Result.Failure(Error.NotFound("Workspace"));
        sig.MoveToWorkspace(wsId);
        await uow.SaveChangesAsync(ct);
        return Result.Success();
    }
}

// ── Combined catalogue ────────────────────────────────────────────

/// <summary>
/// Every function a run of this workspace can use, grouped by workspace and
/// signature, for the workspace page. Dependencies are not listed here; they
/// show on their own signatures.
/// </summary>
public record GetWorkspaceCatalogueQuery(Guid Id) : IRequest<Result<WorkspaceCatalogueDto>>;

public class GetWorkspaceCatalogueHandler(IWorkspaceRepository workspaces, ISignatureRepository signatures, ICurrentUser me)
    : IRequestHandler<GetWorkspaceCatalogueQuery, Result<WorkspaceCatalogueDto>>
{
    public async Task<Result<WorkspaceCatalogueDto>> Handle(GetWorkspaceCatalogueQuery q, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<WorkspaceCatalogueDto>(Error.Validation("Not authenticated."));
        var all = await workspaces.ListAsync(me.UserId.Value, ct);
        var tree = WorkspaceTree.Subtree(all, q.Id);
        if (tree.Count == 0) return Result.Failure<WorkspaceCatalogueDto>(Error.NotFound("Workspace"));
        var sigs = await signatures.ListByWorkspacesAsync(tree.Select(w => w.Id).ToList(), me.UserId.Value, ct);
        var inTree = tree.Select(w => w.Id).ToHashSet();

        WorkspaceCatalogueDto Build(Workspace w) => new(
            w.Id, w.Name, w.Description,
            sigs.Where(s => s.WorkspaceId == w.Id).Select(s => new CatalogueSignatureDto(
                s.Id, s.Name, s.HumanDescription,
                s.Functions.OrderBy(f => f.Order)
                    .Select(f => new CatalogueFunctionDto(f.Name, f.Kind.ToString(), f.Description)).ToList())).ToList(),
            tree.Where(c => c.ParentId == w.Id && inTree.Contains(c.Id)).Select(Build).ToList());

        return Result.Success(Build(tree[0]));
    }
}
