using Microsoft.EntityFrameworkCore;
using Mazda.Application.Common.Abstractions;
using Mazda.Domain.Modules.Identity;
using Mazda.Domain.Modules.Signatures;
using Mazda.Domain.Modules.Generations;
using Mazda.Domain.Modules.Mcp;
using Mazda.Domain.Modules.Workspaces;
using Mazda.Domain.Modules.Recordings;
using Mazda.Domain.Modules.AutoLearn;
using Mazda.Application.Modules.AutoLearn;

namespace Mazda.Infrastructure.Persistence.Repositories;

public class UserRepository(MazdaDbContext db) : IUserRepository
{
    public Task<User?> FindByEmailAsync(string email, CancellationToken ct = default)
        => db.Users.FirstOrDefaultAsync(u => u.Email == email.ToLowerInvariant(), ct);

    public Task<User?> FindByIdAsync(Guid id, CancellationToken ct = default)
        => db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);

    public async Task AddAsync(User user, CancellationToken ct = default)
        => await db.Users.AddAsync(user, ct);
}

public class SignatureRepository(MazdaDbContext db) : ISignatureRepository
{
    public Task<Signature?> FindByIdAsync(Guid id, Guid ownerId, CancellationToken ct = default)
        => db.Signatures
            .Include(s => s.Elements)
            .Include(s => s.Dependencies)
            .Include(s => s.Functions)
            .FirstOrDefaultAsync(s => s.Id == id && s.OwnerId == ownerId, ct);

    public async Task<IReadOnlyList<Signature>> ListAsync(Guid ownerId, CancellationToken ct = default)
        => await db.Signatures
            .Include(s => s.Elements)
            .Include(s => s.Dependencies)
            .Include(s => s.Functions)
            .Where(s => s.OwnerId == ownerId)
            .OrderByDescending(s => s.UpdatedAt)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<Signature>> FindManyByIdsAsync(IReadOnlyCollection<Guid> ids, Guid ownerId, CancellationToken ct = default)
    {
        if (ids.Count == 0) return Array.Empty<Signature>();
        return await db.Signatures
            .Include(s => s.Elements)
            .Include(s => s.Dependencies)
            .Include(s => s.Functions)
            .Where(s => s.OwnerId == ownerId && ids.Contains(s.Id))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Signature>> ListByWorkspacesAsync(IReadOnlyCollection<Guid> workspaceIds, Guid ownerId, CancellationToken ct = default)
    {
        if (workspaceIds.Count == 0) return Array.Empty<Signature>();
        return await db.Signatures
            .Include(s => s.Dependencies)
            .Include(s => s.Functions)
            .Where(s => s.OwnerId == ownerId && s.WorkspaceId != null && workspaceIds.Contains(s.WorkspaceId.Value))
            .OrderBy(s => s.Name)
            .ToListAsync(ct);
    }

    public async Task AddAsync(Signature signature, CancellationToken ct = default)
        => await db.Signatures.AddAsync(signature, ct);

    public Task RemoveAsync(Signature signature, CancellationToken ct = default)
    {
        db.Signatures.Remove(signature);
        return Task.CompletedTask;
    }

    public Task ReplaceElementsAsync(Signature signature, IEnumerable<SignatureElement> newElements, CancellationToken ct = default)
        => ReplaceElementsAsync(signature, newElements, ElementChangePolicy.InvalidateOnAnyChange, ct);

    public async Task ReplaceElementsAsync(Signature signature, IEnumerable<SignatureElement> newElements, ElementChangePolicy policy, CancellationToken ct = default)
    {
        var sigId = signature.Id;

        // Compute a content hash of the element collection BEFORE and AFTER so
        // we know whether anything meaningful actually changed. We don't want
        // to wipe derived caches when the user just renames the signature and
        // re-saves the same element list — but we DO want to wipe them when a
        // selector / description / category actually shifts.
        var newElementsList = newElements.ToList();
        var beforeHash = HashElements(signature.Elements);
        var afterHash = HashElements(newElementsList);
        var elementsChanged = beforeHash != afterHash;
        if (elementsChanged && policy == ElementChangePolicy.InvalidateOnlyIfExistingSelectorsChanged)
        {
            // Additive merge: every selector that existing bodies / edges could
            // reference is still there, so nothing derived from them is stale.
            var after = newElementsList.Select(e => e.ElementSelector).ToHashSet(StringComparer.Ordinal);
            elementsChanged = signature.Elements.Any(e => !after.Contains(e.ElementSelector));
        }

        // 1. Wipe the change tracker. Every previous attempt failed because the
        //    parent's navigation snapshot kept old element references around, and
        //    SaveChanges then computed a diff against rows we'd already deleted
        //    (or were about to delete) — producing DbUpdateConcurrencyException
        //    "expected 1 row, affected 0".
        //
        //    With the tracker cleared we lose ALL snapshots, so the SaveChanges
        //    diff cannot reach back to phantom rows. Safe in this handler — the
        //    only entities loaded here are this signature and its elements.
        db.ChangeTracker.Clear();

        // 2. Hard-delete the existing element rows at the DB level. ExecuteDelete
        //    emits a single SQL statement and bypasses the change tracker entirely.
        await db.SignatureElements
            .Where(e => e.SignatureId == sigId)
            .ExecuteDeleteAsync(ct);

        // 3. Reset the in-memory navigation collection on the (detached) signature
        //    to the new elements.
        signature.ReplaceElements(newElementsList);

        // 4. When the element set actually shifted, every signature-level cache
        //    derived from those elements (LastTestScript, LastFinalScript,
        //    LastAnalyzeState*, UserFlowsJson) is now stale. Wipe them BEFORE
        //    re-attaching so the parent's Modified state captures the cleared
        //    columns in the same SaveChanges round-trip. Without this, fresh
        //    generations pre-fill from stale Last-* buffers and the user sees /
        //    runs scripts written against selectors that no longer exist.
        if (elementsChanged) signature.InvalidateDerivedCaches();

        // 5. Re-attach with explicit states. Don't rely on EF inference: each
        //    SignatureElement has a non-default Guid Id (Entity base ctor sets
        //    Guid.NewGuid()), so Attach would default them to Unchanged and EF
        //    would skip inserting them. We force Added.
        db.Signatures.Attach(signature);
        db.Entry(signature).State = EntityState.Modified;
        foreach (var child in signature.Elements)
            db.Entry(child).State = EntityState.Added;
    }

    public async Task RemoveFunctionAsync(Signature signature, Guid functionId, CancellationToken ct = default)
    {
        // Hard-delete at the SQL level — bypasses EF orphan-tracking, which is
        // the same reason ReplaceFunctionsAsync doesn't rely on it either. We
        // don't need the tracker-clear dance here because we're not going to
        // re-attach anything.
        await db.SignatureFunctions
            .Where(f => f.SignatureId == signature.Id && f.Id == functionId)
            .ExecuteDeleteAsync(ct);

        // Sync the in-memory aggregate so the caller returning DTOs from the
        // aggregate sees the deletion immediately without a re-load.
        signature.RemoveFunction(functionId);
    }

    public Task AddFunctionAsync(Signature signature, SignatureFunction function, CancellationToken ct = default)
    {
        // Keep the in-memory aggregate in step (the caller reads Functions back),
        // then force the child to Added. Entity's base ctor gives every new
        // function a non-default Guid Id, which EF would otherwise read as
        // "already exists" and try to UPDATE. Same reasoning as
        // ReplaceFunctionsAsync / ReplaceElementsAsync above.
        signature.AddFunction(function);
        db.Entry(function).State = EntityState.Added;
        return Task.CompletedTask;
    }

    public async Task ReplaceFunctionsAsync(Signature signature, IEnumerable<SignatureFunction> newFunctions, CancellationToken ct = default)
    {
        var sigId = signature.Id;
        var newList = newFunctions.ToList();

        // Same reasoning as ReplaceElementsAsync: clear the tracker first so
        // the parent's navigation snapshot can't hold stale references to
        // deleted rows and trip the "expected 1 row, affected 0" trap on
        // SaveChanges.
        db.ChangeTracker.Clear();

        // Hard-delete existing function rows at the SQL level.
        await db.SignatureFunctions
            .Where(f => f.SignatureId == sigId)
            .ExecuteDeleteAsync(ct);

        // Reset the aggregate's in-memory collection.
        signature.ReplaceFunctions(newList);

        // Re-attach with explicit states so EF inserts every child instead of
        // treating them as Unchanged (the entity's non-default Guid Id would
        // otherwise cause Attach() to default to Unchanged).
        db.Signatures.Attach(signature);
        db.Entry(signature).State = EntityState.Modified;
        foreach (var fn in signature.Functions)
            db.Entry(fn).State = EntityState.Added;
    }

    // Stable content hash of an element collection. Sorting first means
    // equivalent collections with different in-memory ordering compare equal
    // (we don't want to invalidate caches just because the editor renumbered
    // a row). The Order field IS included so genuine reordering counts as a
    // change — display order affects test generation (the LLM treats earlier
    // entries as more salient).
    private static string HashElements(IEnumerable<SignatureElement> elements)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var e in elements.OrderBy(e => e.Order).ThenBy(e => e.ElementSelector, StringComparer.Ordinal))
        {
            sb.Append(e.Order).Append('|')
              .Append(e.ElementSelector).Append('|')
              .Append(e.Category).Append('|')
              .Append(e.ElementType).Append('|')
              .Append(e.ElementDescription).Append('|')
              .Append(e.ElementLogic).Append('\n');
        }
        using var sha = System.Security.Cryptography.SHA256.Create();
        var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes);
    }
}

public class RecordingRepository(MazdaDbContext db) : IRecordingRepository
{
    public async Task AddAsync(RecordingSession session, CancellationToken ct = default)
        => await db.RecordingSessions.AddAsync(session, ct);

    public Task<RecordingSession?> FindByIdAsync(Guid id, Guid ownerId, CancellationToken ct = default)
        => db.RecordingSessions.FirstOrDefaultAsync(r => r.Id == id && r.OwnerId == ownerId, ct);

    public Task<RecordingSession?> FindByIdUnscopedAsync(Guid id, CancellationToken ct = default)
        => db.RecordingSessions.FirstOrDefaultAsync(r => r.Id == id, ct);

    public async Task<IReadOnlyList<RecordingSession>> ListBySignatureAsync(Guid signatureId, Guid ownerId, CancellationToken ct = default)
        => await db.RecordingSessions
            .Where(r => r.SignatureId == signatureId && r.OwnerId == ownerId)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(ct);

    public Task<RecordingSession?> FindActiveForOwnerAsync(Guid ownerId, CancellationToken ct = default)
        => db.RecordingSessions
            .Where(r => r.OwnerId == ownerId &&
                        (r.Status == RecordingStatus.Recording || r.Status == RecordingStatus.Stopping))
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public Task<int> CountBySignatureAsync(Guid signatureId, CancellationToken ct = default)
        => db.RecordingSessions.CountAsync(r => r.SignatureId == signatureId, ct);

    public async Task<bool> TryMarkStoppingAsync(Guid id, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var n = await db.RecordingSessions
            .Where(r => r.Id == id && r.Status == RecordingStatus.Recording)
            .ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Status, RecordingStatus.Stopping)
                .SetProperty(r => r.UpdatedAt, now), ct);
        return n == 1;
    }

    public async Task<bool> TryMarkOrphanFailedAsync(Guid id, string message, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var n = await db.RecordingSessions
            .Where(r => r.Id == id && (r.Status == RecordingStatus.Recording || r.Status == RecordingStatus.Stopping))
            .ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Status, RecordingStatus.Failed)
                .SetProperty(r => r.Error, message)
                .SetProperty(r => r.EndedAt, now)
                .SetProperty(r => r.UpdatedAt, now), ct);
        return n == 1;
    }

    public async Task AddEventsAsync(IEnumerable<RecordingEvent> events, CancellationToken ct = default)
        => await db.RecordingEvents.AddRangeAsync(events, ct);

    public async Task<IReadOnlyList<RecordingEvent>> ListEventsAsync(Guid sessionId, int afterSeq, int take, CancellationToken ct = default)
        => await db.RecordingEvents.AsNoTracking()
            .Where(e => e.SessionId == sessionId && e.Seq > afterSeq)
            .OrderBy(e => e.Seq)
            .Take(take)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<RecordingEvent>> ListAllEventsAsync(Guid sessionId, CancellationToken ct = default)
        => await db.RecordingEvents.AsNoTracking()
            .Where(e => e.SessionId == sessionId)
            .OrderBy(e => e.Seq)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<GroundingRecording>> ListGroundingEpisodesAsync(Guid signatureId, CancellationToken ct = default)
        => await db.RecordingSessions.AsNoTracking()
            .Where(r => r.SignatureId == signatureId && r.UseForGrounding &&
                        r.Status == RecordingStatus.Completed && r.EpisodesJson != "")
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => new GroundingRecording(r.Label, r.Intent, r.Understanding, r.EpisodesJson))
            .ToListAsync(ct);

    public Task RemoveAsync(RecordingSession session, CancellationToken ct = default)
    {
        db.RecordingSessions.Remove(session);
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<Guid>> ListUnlearnedAutoPilotAsync(Guid? signatureId, CancellationToken ct = default)
        => await db.RecordingSessions.AsNoTracking()
            .Where(r => (signatureId == null || r.SignatureId == signatureId) &&
                        r.Status == RecordingStatus.Completed && r.ActionCount > 0 && r.EpisodesJson != "" &&
                        r.AppliedAt == null && r.AutoLearnSectionId == null && r.LearnError == "")
            .Where(r => db.Signatures.Any(s => s.Id == r.SignatureId && s.Mode == SignatureModes.AutoPilot))
            .OrderBy(r => r.CreatedAt)
            .Select(r => r.Id)
            .ToListAsync(ct);
}

public class FunctionBodyHistoryRepository(MazdaDbContext db) : IFunctionBodyHistory
{
    public async Task AddRevisionAsync(FunctionBodyRevision revision, CancellationToken ct = default)
        => await db.FunctionBodyRevisions.AddAsync(revision, ct);

    public Task<FunctionBodyRevision?> LatestRevisionAsync(Guid functionId, Guid? sessionId, CancellationToken ct = default)
        => db.FunctionBodyRevisions
            .Where(r => r.FunctionId == functionId && (sessionId == null || r.SessionId == sessionId))
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public Task RemoveRevisionAsync(FunctionBodyRevision revision, CancellationToken ct = default)
    {
        db.FunctionBodyRevisions.Remove(revision);
        return Task.CompletedTask;
    }
}

public class GenerationRepository(MazdaDbContext db) : IGenerationRepository
{
    public Task<Generation?> FindByIdAsync(Guid id, Guid ownerId, CancellationToken ct = default)
        => db.Generations.FirstOrDefaultAsync(g => g.Id == id && g.OwnerId == ownerId, ct);

    public async Task<IReadOnlyList<Generation>> ListRecentAsync(Guid ownerId, int take, CancellationToken ct = default)
        => await db.Generations
            .Where(g => g.OwnerId == ownerId)
            .OrderByDescending(g => g.CreatedAt)
            .Take(take)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<Generation>> ListForSignatureAsync(Guid signatureId, Guid ownerId, CancellationToken ct = default)
        => await db.Generations
            .Where(g => g.SignatureId == signatureId && g.OwnerId == ownerId)
            .ToListAsync(ct);

    public async Task AddAsync(Generation generation, CancellationToken ct = default)
        => await db.Generations.AddAsync(generation, ct);
}

public class WorkspaceRepository(MazdaDbContext db) : IWorkspaceRepository
{
    public Task<Workspace?> FindByIdAsync(Guid id, Guid ownerId, CancellationToken ct = default)
        => db.Workspaces.FirstOrDefaultAsync(w => w.Id == id && w.OwnerId == ownerId, ct);

    public async Task<IReadOnlyList<Workspace>> ListAsync(Guid ownerId, CancellationToken ct = default)
        => await db.Workspaces
            .Where(w => w.OwnerId == ownerId)
            .OrderBy(w => w.Name)
            .ToListAsync(ct);

    public async Task AddAsync(Workspace workspace, CancellationToken ct = default)
        => await db.Workspaces.AddAsync(workspace, ct);

    public Task RemoveAsync(Workspace workspace, CancellationToken ct = default)
    {
        db.Workspaces.Remove(workspace);
        return Task.CompletedTask;
    }
}

public class McpToolRepository(MazdaDbContext db) : IMcpToolRepository
{
    public Task<McpTool?> FindByIdAsync(Guid id, Guid ownerId, CancellationToken ct = default)
        => db.McpTools.FirstOrDefaultAsync(t => t.Id == id && t.OwnerId == ownerId, ct);

    public Task<McpTool?> FindByNameAsync(string name, Guid ownerId, CancellationToken ct = default)
    {
        var canonical = name.Trim().ToLowerInvariant();
        return db.McpTools.FirstOrDefaultAsync(t => t.Name == canonical && t.OwnerId == ownerId, ct);
    }

    public async Task<IReadOnlyList<McpTool>> ListAsync(Guid ownerId, CancellationToken ct = default)
        => await db.McpTools
            .Where(t => t.OwnerId == ownerId)
            .OrderByDescending(t => t.UpdatedAt)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<McpTool>> ListEnabledAsync(Guid ownerId, CancellationToken ct = default)
        => await db.McpTools
            .Where(t => t.OwnerId == ownerId && t.Enabled)
            .OrderBy(t => t.Name)
            .ToListAsync(ct);

    public async Task AddAsync(McpTool tool, CancellationToken ct = default)
        => await db.McpTools.AddAsync(tool, ct);

    public Task RemoveAsync(McpTool tool, CancellationToken ct = default)
    {
        db.McpTools.Remove(tool);
        return Task.CompletedTask;
    }
}

public class LlmSettingsRepository(MazdaDbContext db) : ILlmSettingsRepository
{
    public Task<Mazda.Domain.Modules.Settings.LlmSettings?> GetAsync(CancellationToken ct = default)
        => db.LlmSettings.OrderBy(x => x.CreatedAt).FirstOrDefaultAsync(ct);

    public async Task<Mazda.Domain.Modules.Settings.LlmSettings> GetOrCreateAsync(CancellationToken ct = default)
    {
        var existing = await GetAsync(ct);
        if (existing is not null) return existing;
        var created = Mazda.Domain.Modules.Settings.LlmSettings.CreateDefault();
        await db.LlmSettings.AddAsync(created, ct);
        return created;
    }
}

public class UserSettingsRepository(MazdaDbContext db) : IUserSettingsRepository
{
    public async Task<UserSettings> GetOrCreateAsync(Guid userId, CancellationToken ct = default)
    {
        var existing = await db.UserSettings.FirstOrDefaultAsync(x => x.UserId == userId, ct);
        if (existing is not null) return existing;

        // Created lazily on first read. The caller's SaveChanges persists it;
        // if it never saves, we simply create it again next time — the row
        // holds nothing but defaults at this point.
        var created = UserSettings.CreateDefault(userId);
        await db.UserSettings.AddAsync(created, ct);
        return created;
    }
}

public class AutoLearnRepository(MazdaDbContext db) : IAutoLearnRepository
{
    public async Task AddAsync(AutoLearnRun run, CancellationToken ct = default)
        => await db.AutoLearnRuns.AddAsync(run, ct);

    public Task<AutoLearnRun?> FindAsync(Guid id, Guid ownerId, CancellationToken ct = default)
        => db.AutoLearnRuns.FirstOrDefaultAsync(r => r.Id == id && r.OwnerId == ownerId, ct);

    public async Task<IReadOnlyList<AutoLearnRun>> ListBySignatureAsync(Guid signatureId, Guid ownerId, CancellationToken ct = default)
        => await db.AutoLearnRuns.AsNoTracking()
            .Where(r => r.SignatureId == signatureId && r.OwnerId == ownerId)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(ct);

    public Task<AutoLearnRun?> FindLiveForOwnerAsync(Guid ownerId, CancellationToken ct = default)
        => db.AutoLearnRuns.AsNoTracking()
            .Where(r => r.OwnerId == ownerId && (r.Status == AutoLearnStatus.Running || r.Status == AutoLearnStatus.Analyzing))
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<AutoLearnSection>> ListSectionsAsync(Guid runId, CancellationToken ct = default)
        => await db.AutoLearnSections.Where(t => t.RunId == runId).OrderBy(t => t.Ordinal).ToListAsync(ct);

    public async Task<IReadOnlyList<AutoLearnSection>> ListSectionsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct = default)
        => await db.AutoLearnSections.AsNoTracking().Where(t => runIds.Contains(t.RunId)).OrderBy(t => t.Ordinal).ToListAsync(ct);

    public Task<AutoLearnSection?> FindSectionAsync(Guid sectionId, CancellationToken ct = default)
        => db.AutoLearnSections.FirstOrDefaultAsync(t => t.Id == sectionId, ct);

    public async Task AddSectionAsync(AutoLearnSection section, CancellationToken ct = default)
        => await db.AutoLearnSections.AddAsync(section, ct);

    public Task RemoveAsync(AutoLearnRun run, CancellationToken ct = default)
    {
        db.AutoLearnRuns.Remove(run);
        return Task.CompletedTask;
    }
}

public class ValidationRepository(MazdaDbContext db) : Mazda.Application.Modules.Validation.IValidationRepository
{
    public async Task AddAsync(Mazda.Domain.Modules.Validation.ValidationRun run,
        IEnumerable<Mazda.Domain.Modules.Validation.FunctionValidation> functions, CancellationToken ct = default)
    {
        await db.ValidationRuns.AddAsync(run, ct);
        await db.FunctionValidations.AddRangeAsync(functions, ct);
    }

    public Task<Mazda.Domain.Modules.Validation.ValidationRun?> FindAsync(Guid id, Guid ownerId, CancellationToken ct = default)
        => db.ValidationRuns.FirstOrDefaultAsync(r => r.Id == id && r.OwnerId == ownerId, ct);

    public async Task<IReadOnlyList<Mazda.Domain.Modules.Validation.ValidationRun>> ListBySignatureAsync(Guid signatureId, Guid ownerId, CancellationToken ct = default)
        => await db.ValidationRuns.AsNoTracking()
            .Where(r => r.SignatureId == signatureId && r.OwnerId == ownerId)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(ct);

    public Task<Mazda.Domain.Modules.Validation.ValidationRun?> FindLiveForOwnerAsync(Guid ownerId, CancellationToken ct = default)
        => db.ValidationRuns.AsNoTracking()
            .Where(r => r.OwnerId == ownerId && r.Status == Mazda.Domain.Modules.Validation.ValidationStatus.Running)
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<Mazda.Domain.Modules.Validation.FunctionValidation>> ListFunctionsAsync(Guid runId, CancellationToken ct = default)
        => await db.FunctionValidations.Where(f => f.RunId == runId).OrderBy(f => f.Ordinal).ToListAsync(ct);

    public async Task<IReadOnlyList<Mazda.Domain.Modules.Validation.FunctionValidation>> ListFunctionsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct = default)
        => await db.FunctionValidations.AsNoTracking().Where(f => runIds.Contains(f.RunId)).OrderBy(f => f.Ordinal).ToListAsync(ct);

    public async Task<IReadOnlyList<Mazda.Domain.Modules.Validation.FunctionValidation>> ListFinishedForFunctionsAsync(
        IReadOnlyCollection<Guid> functionIds, CancellationToken ct = default)
        => await db.FunctionValidations.AsNoTracking()
            .Where(f => functionIds.Contains(f.FunctionId) && f.FinishedAt != null &&
                        (f.Verdict == Mazda.Domain.Modules.Validation.FunctionVerdict.Works ||
                         f.Verdict == Mazda.Domain.Modules.Validation.FunctionVerdict.Fixed ||
                         f.Verdict == Mazda.Domain.Modules.Validation.FunctionVerdict.Broken ||
                         f.Verdict == Mazda.Domain.Modules.Validation.FunctionVerdict.Skipped))
            .ToListAsync(ct);

    public Task RemoveAsync(Mazda.Domain.Modules.Validation.ValidationRun run, CancellationToken ct = default)
    {
        db.ValidationRuns.Remove(run);
        return Task.CompletedTask;
    }
}
