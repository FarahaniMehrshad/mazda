using Mazda.Domain.Common;

namespace Mazda.Domain.Modules.Workspaces;

/// <summary>
/// A folder of signatures and other workspaces, usually one section of an
/// app. Mazda learns best on a narrow scope, so each section gets its own
/// signatures; a workspace groups them, and running a workspace plans over
/// the functions of every signature beneath it.
///
/// Workspaces form a tree per owner: <see cref="ParentId"/> is null at the
/// top. Cycle checks need the whole tree, so they live in the application
/// layer; the entity only refuses to be its own parent.
/// </summary>
public class Workspace : Entity
{
    public const int MaxNameLength = 120;
    public const int MaxDescriptionLength = 20_000;
    /// <summary>How deep workspaces may nest (the top counts as 1).</summary>
    public const int MaxDepth = 8;

    public Guid OwnerId { get; private set; }
    public string Name { get; private set; } = null!;
    /// <summary>What this part of the app is for. The section picker and the planner read it.</summary>
    public string Description { get; private set; } = string.Empty;
    public Guid? ParentId { get; private set; }

    private Workspace() { }

    public static Workspace Create(Guid ownerId, string name, string? description, Guid? parentId)
    {
        if (ownerId == Guid.Empty) throw new ArgumentException("Owner required.", nameof(ownerId));
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Name required.", nameof(name));
        return new Workspace
        {
            OwnerId = ownerId,
            Name = name.Trim(),
            Description = description?.Trim() ?? string.Empty,
            ParentId = parentId == Guid.Empty ? null : parentId,
        };
    }

    public void Rename(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Name required.", nameof(name));
        Name = name.Trim();
        Touch();
    }

    public void SetDescription(string? description)
    {
        Description = description?.Trim() ?? string.Empty;
        Touch();
    }

    /// <summary>Move under another workspace, or to the top with null.</summary>
    public void MoveTo(Guid? parentId)
    {
        if (parentId == Id) throw new InvalidOperationException("A workspace cannot contain itself.");
        ParentId = parentId == Guid.Empty ? null : parentId;
        Touch();
    }
}
