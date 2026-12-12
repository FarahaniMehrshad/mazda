using System.Text.Json;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Common.Usage;
using Mazda.Application.Modules.Cdp;
using Mazda.Application.Modules.Recordings;
using Mazda.Domain.Common;
using Mazda.Domain.Modules.AutoLearn;
using Mazda.Domain.Modules.Recordings;
using Mazda.Domain.Modules.Signatures;

namespace Mazda.Application.Modules.AutoLearn;

// ── DTOs ─────────────────────────────────────────────────────────────

public record AutoLearnSectionDto(
    Guid Id,
    int Ordinal,
    string Area,
    string Intent,
    int Part,
    /// Open | Learned | Partial | Failed | CutShort
    string Outcome,
    string Summary,
    string Learned,
    string Note,
    Guid? RecordingId,
    int ActionCount,
    /// None | Queued | Running | Ready | Failed: this section's own analysis.
    string Analysis,
    string AnalysisError,
    DateTime StartedAt,
    DateTime? FinishedAt);

public record AutoLearnRunDto(
    Guid Id,
    Guid SignatureId,
    /// Running | Analyzing | Completed | Failed | Stopped
    string Status,
    /// None | Time | Covered | User | Error | UsageLimit
    string StopReason,
    string StartUrl,
    IReadOnlyList<string> AllowedOrigins,
    string Focus,
    int BudgetMinutes,
    decimal CostUsd,
    string Error,
    DateTime CreatedAt,
    DateTime StartedAt,
    DateTime Deadline,
    DateTime? ExploredAt,
    DateTime? FinishedAt,
    /// The engine is running it in this process (its live feed exists).
    bool Live,
    IReadOnlyList<AutoLearnSectionDto> Sections);

public record AutoLearnApplyResultDto(
    int Applied,
    int AddedElements,
    int EnrichedElements,
    int AddedNodes,
    int AddedEdges,
    bool FunctionsStale,
    IReadOnlyList<string> Errors);

internal static class AutoLearnMapper
{
    public static AutoLearnSectionDto ToDto(this AutoLearnSection s) => new(
        s.Id, s.Ordinal, s.Area, s.Intent, s.Part, s.Outcome.ToString(), s.Summary, s.Learned, s.Note, s.RecordingId,
        s.ActionCount, s.Analysis.ToString(), s.AnalysisError, s.StartedAt, s.FinishedAt);

    public static AutoLearnRunDto ToDto(this AutoLearnRun r, IEnumerable<AutoLearnSection> sections, bool live) => new(
        r.Id, r.SignatureId, r.Status.ToString(), r.StopReason.ToString(), r.StartUrl, RecordingMapper.ParseOrigins(r.AllowedOriginsJson),
        r.Focus, r.BudgetMinutes, r.CostUsd, r.Error, r.CreatedAt, r.StartedAt, r.Deadline, r.ExploredAt, r.FinishedAt, live,
        sections.OrderBy(s => s.Ordinal).Select(s => s.ToDto()).ToList());
}

// ── Start: explore for N minutes ─────────────────────────────────────

/// <param name="AcceptRisk">The author accepts responsibility for whatever the agent does; required.</param>
public record StartAutoLearnCommand(Guid SignatureId, int Minutes, string? Focus, bool AcceptRisk, IReadOnlyList<string>? AllowedOrigins)
    : IRequest<Result<AutoLearnRunDto>>;

public class StartAutoLearnValidator : AbstractValidator<StartAutoLearnCommand>
{
    public StartAutoLearnValidator()
    {
        RuleFor(x => x.SignatureId).NotEmpty();
        RuleFor(x => x.AcceptRisk).Equal(true)
            .WithMessage("Accept responsibility first: Mazda may delete, submit or change anything the app allows, and blocks nothing.");
        RuleFor(x => x.Minutes).InclusiveBetween(AutoLearnRun.MinMinutes, AutoLearnRun.MaxMinutes);
        RuleFor(x => x.Focus).MaximumLength(AutoLearnRun.MaxFocus);
        RuleForEach(x => x.AllowedOrigins).Must(o => UrlTemplater.Origin(o) is not null)
            .WithMessage("Allowed origins must look like https://host[:port].");
    }
}

public class StartAutoLearnHandler(
    ISignatureRepository signatures,
    IAutoLearnRepository runs,
    IRecordingRepository recordings,
    IRecordingHost host,
    IUserSettingsRepository userSettings,
    ICdpClient cdp,
    IBrowserAgent agent,
    AutoLearnLive live,
    Validation.ValidationLive validations,
    IExecutionRegistry feed,
    IServiceScopeFactory scopes,
    ICurrentUser me,
    IUnitOfWork uow) : IRequestHandler<StartAutoLearnCommand, Result<AutoLearnRunDto>>
{
    public async Task<Result<AutoLearnRunDto>> Handle(StartAutoLearnCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<AutoLearnRunDto>(Error.Validation("Not authenticated."));
        var owner = me.UserId.Value;
        if (!cmd.AcceptRisk) return Result.Failure<AutoLearnRunDto>(Error.Validation("Accept responsibility first."));
        var sig = await signatures.FindByIdAsync(cmd.SignatureId, owner, ct);
        if (sig is null) return Result.Failure<AutoLearnRunDto>(Error.NotFound("Signature"));

        if (await runs.FindLiveForOwnerAsync(owner, ct) is { } going && live.IsLive(going.Id))
            return Result.Failure<AutoLearnRunDto>(Error.Conflict("An auto-learn run is already going. Stop it first."));
        if (validations.IsLiveForOwner(owner))
            return Result.Failure<AutoLearnRunDto>(Error.Conflict("Mazda is validating functions in this tab. Stop that run first."));
        if (await RecordingStarter.ActiveConflictAsync(recordings, host, owner, ct) is { } busy)
            return Result.Failure<AutoLearnRunDto>(Error.Conflict(busy));
        if (await agent.UnavailableReasonAsync(ct) is { } why)
            return Result.Failure<AutoLearnRunDto>(Error.Validation(why));

        var (target, error) = await CdpTargetResolver.ResolveValidatedAsync(userSettings, cdp, owner, ct);
        if (error is not null) return Result.Failure<AutoLearnRunDto>(Error.Validation(error));
        if (target.TargetId is null)
            return Result.Failure<AutoLearnRunDto>(Error.Validation(
                "Attach a browser tab first (browser chip in the top bar). Mazda explores that tab."));
        var url = await CurrentUrlAsync(target, ct);

        var origins = (cmd.AllowedOrigins ?? Array.Empty<string>())
            .Select(UrlTemplater.Origin).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (origins.Count == 0 && url is not null && PageSnapshot.OriginOf(url) is { } pageOrigin) origins.Add(pageOrigin);
        if (origins.Count == 0)
            return Result.Failure<AutoLearnRunDto>(Error.Validation(
                "The attached tab is not on an http(s) page. Open the app you want Mazda to learn in it first."));

        var run = AutoLearnRun.Start(owner, sig.Id, UrlTemplater.RedactQuery(url ?? origins[0]), JsonSerializer.Serialize(origins), cmd.Minutes, cmd.Focus);
        await runs.AddAsync(run, ct);
        await uow.SaveChangesAsync(ct);
        AutoLearnLauncher.Launch(run, origins, live, feed, scopes);
        return Result.Success(run.ToDto(Array.Empty<AutoLearnSection>(), live: true));
    }

    /// <summary>The attached tab's url, from the browser's target list.</summary>
    private async Task<string?> CurrentUrlAsync(CdpTarget target, CancellationToken ct)
    {
        try
        {
            var tabs = await cdp.ListTabsAsync(target.Port, ct);
            return tabs.FirstOrDefault(t => t.TargetId == target.TargetId)?.Url;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }
}

internal static class AutoLearnLauncher
{
    /// <summary>Runs the engine in its own scope; the request returns at once and the feed carries progress.</summary>
    public static void Launch(AutoLearnRun run, IReadOnlyList<string> origins, AutoLearnLive live, IExecutionRegistry feed, IServiceScopeFactory scopes)
    {
        feed.Reset(run.Id);
        feed.Append(run.Id, AutoLearnFeed.Prefix + "{\"type\":\"starting\"}");
        var liveRun = live.Begin(run.Id, run.OwnerId, origins);
        _ = Task.Run(async () =>
        {
            using var scope = scopes.CreateScope();
            var engine = ActivatorUtilities.CreateInstance<AutoLearnEngine>(scope.ServiceProvider);
            await engine.RunAsync(run.Id, run.OwnerId, liveRun);
        });
    }
}

public record StopAutoLearnCommand(Guid Id) : IRequest<Result<AutoLearnRunDto>>;

public class StopAutoLearnHandler(IAutoLearnRepository runs, AutoLearnLive live, ICurrentUser me, IUnitOfWork uow)
    : IRequestHandler<StopAutoLearnCommand, Result<AutoLearnRunDto>>
{
    public const string OrphanMessage = "The API restarted while this run was going.";

    public async Task<Result<AutoLearnRunDto>> Handle(StopAutoLearnCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<AutoLearnRunDto>(Error.Validation("Not authenticated."));
        var run = await runs.FindAsync(cmd.Id, me.UserId.Value, ct);
        if (run is null) return Result.Failure<AutoLearnRunDto>(Error.NotFound("Auto-learn run"));
        // The engine marks the run Stopped once the current agent, recorder and driver are down.
        if (!live.Cancel(run.Id) && run.IsLive)
        {
            run.Finish(AutoLearnStatus.Failed, OrphanMessage);
            await uow.SaveChangesAsync(ct);
        }
        return Result.Success(run.ToDto(await runs.ListSectionsAsync(run.Id, ct), live.IsLive(run.Id)));
    }
}

// ── Reads / delete ───────────────────────────────────────────────────

public record GetAutoLearnRunQuery(Guid Id) : IRequest<Result<AutoLearnRunDto>>;

public class GetAutoLearnRunHandler(IAutoLearnRepository runs, AutoLearnLive live, ICurrentUser me)
    : IRequestHandler<GetAutoLearnRunQuery, Result<AutoLearnRunDto>>
{
    public async Task<Result<AutoLearnRunDto>> Handle(GetAutoLearnRunQuery q, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<AutoLearnRunDto>(Error.Validation("Not authenticated."));
        var run = await runs.FindAsync(q.Id, me.UserId.Value, ct);
        if (run is null) return Result.Failure<AutoLearnRunDto>(Error.NotFound("Auto-learn run"));
        return Result.Success(run.ToDto(await runs.ListSectionsAsync(run.Id, ct), live.IsLive(run.Id)));
    }
}

public record ListAutoLearnRunsQuery(Guid SignatureId) : IRequest<Result<IReadOnlyList<AutoLearnRunDto>>>;

public class ListAutoLearnRunsHandler(IAutoLearnRepository runs, AutoLearnLive live, ICurrentUser me)
    : IRequestHandler<ListAutoLearnRunsQuery, Result<IReadOnlyList<AutoLearnRunDto>>>
{
    public async Task<Result<IReadOnlyList<AutoLearnRunDto>>> Handle(ListAutoLearnRunsQuery q, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<IReadOnlyList<AutoLearnRunDto>>(Error.Validation("Not authenticated."));
        var list = await runs.ListBySignatureAsync(q.SignatureId, me.UserId.Value, ct);
        var sections = (await runs.ListSectionsAsync(list.Select(r => r.Id).ToList(), ct)).ToLookup(t => t.RunId);
        return Result.Success<IReadOnlyList<AutoLearnRunDto>>(list.Select(r => r.ToDto(sections[r.Id], live.IsLive(r.Id))).ToList());
    }
}

public record DeleteAutoLearnRunCommand(Guid Id) : IRequest<Result>;

public class DeleteAutoLearnRunHandler(IAutoLearnRepository runs, AutoLearnLive live, ICurrentUser me, IUnitOfWork uow)
    : IRequestHandler<DeleteAutoLearnRunCommand, Result>
{
    public async Task<Result> Handle(DeleteAutoLearnRunCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure(Error.Validation("Not authenticated."));
        var run = await runs.FindAsync(cmd.Id, me.UserId.Value, ct);
        if (run is null) return Result.Failure(Error.NotFound("Auto-learn run"));
        if (live.IsLive(run.Id)) return Result.Failure(Error.Validation("Stop the run before deleting it."));
        // Its recordings stay: they are ordinary recordings now.
        await runs.RemoveAsync(run, ct);
        await uow.SaveChangesAsync(ct);
        return Result.Success();
    }
}

// ── Apply: every section's proposal, in order ────────────────────────

/// <param name="SectionIds">Only these sections; null for all.</param>
/// <param name="Area">Only the sections of this area (case-insensitive); null for all.</param>
public record ApplyAutoLearnCommand(Guid Id, IReadOnlyList<Guid>? SectionIds, string? Area) : IRequest<Result<AutoLearnApplyResultDto>>;

public class ApplyAutoLearnHandler(IAutoLearnRepository runs, IServiceScopeFactory scopes, ICurrentUser me)
    : IRequestHandler<ApplyAutoLearnCommand, Result<AutoLearnApplyResultDto>>
{
    public async Task<Result<AutoLearnApplyResultDto>> Handle(ApplyAutoLearnCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<AutoLearnApplyResultDto>(Error.Validation("Not authenticated."));
        return await AutoLearnApply.ApplyAsync(runs, scopes, me.UserId.Value, cmd, ct);
    }
}

/// <summary>
/// Applies a run's analyzed sections in order, each with the review dialog's
/// default (every proposed element some recording used): for the Apply button,
/// and by itself at the end of an AutoPilot signature's run.
/// </summary>
public static class AutoLearnApply
{
    public static async Task<Result<AutoLearnApplyResultDto>> ApplyAsync(
        IAutoLearnRepository runs, IServiceScopeFactory scopes, Guid owner, ApplyAutoLearnCommand cmd, CancellationToken ct)
    {
        var run = await runs.FindAsync(cmd.Id, owner, ct);
        if (run is null) return Result.Failure<AutoLearnApplyResultDto>(Error.NotFound("Auto-learn run"));
        var sections = (await runs.ListSectionsAsync(run.Id, ct))
            .Where(s => cmd.SectionIds is null || cmd.SectionIds.Contains(s.Id))
            .Where(s => string.IsNullOrWhiteSpace(cmd.Area) || string.Equals(s.Area.Trim(), cmd.Area.Trim(), StringComparison.OrdinalIgnoreCase))
            .Where(s => s.Analysis == AutoLearnAnalysis.Ready && s.RecordingId is not null)
            .OrderBy(s => s.Ordinal).ToList();
        if (sections.Count == 0)
            return Result.Failure<AutoLearnApplyResultDto>(Error.Validation("No section here has a proposal to apply yet."));

        int applied = 0, added = 0, enriched = 0, nodes = 0, edges = 0;
        var stale = false;
        var errors = new List<string>();
        foreach (var s in sections)
        {
            // A fresh scope each: apply clears the change tracker, and each proposal must see the elements the previous one added.
            using var scope = scopes.CreateScope();
            var sp = scope.ServiceProvider;
            var recordings = sp.GetRequiredService<IRecordingRepository>();
            var rec = await recordings.FindByIdAsync(s.RecordingId!.Value, owner, ct);
            if (rec is null || string.IsNullOrWhiteSpace(rec.ProposalJson) || rec.AppliedAt is not null) continue;
            RecordingAnalysisResult? proposal;
            try { proposal = JsonSerializer.Deserialize<RecordingAnalysisResult>(rec.ProposalJson); }
            catch (JsonException) { proposal = null; }
            var label = $"#{s.Ordinal + 1} {s.Area}: {s.Intent}";
            if (proposal is null) { errors.Add($"{label}: the stored proposal is unreadable."); continue; }

            // The same default as reviewing one by hand: controls no recording used are left out.
            var accepted = proposal.Elements.Where(e => !e.Untried).Select(e => e.Selector).ToList();
            var r = await RecordingApply.ApplyAsync(recordings, sp.GetRequiredService<ISignatureRepository>(), sp.GetRequiredService<IUnitOfWork>(),
                owner, new ApplyRecordingCommand(rec.Id, accepted), ct);
            if (r.IsFailure) { errors.Add($"{label}: {r.Error.Message}"); continue; }
            applied++;
            added += r.Value.AddedElements;
            enriched += r.Value.EnrichedElements;
            nodes += r.Value.AddedNodes;
            edges += r.Value.AddedEdges;
            stale |= r.Value.FunctionsStale;
        }
        return Result.Success(new AutoLearnApplyResultDto(applied, added, enriched, nodes, edges, stale, errors));
    }
}
