using System.Text.Json;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Modules.AutoLearn;
using Mazda.Application.Modules.Cdp;
using Mazda.Application.Modules.Recordings;
using Mazda.Domain.Common;
using Mazda.Domain.Modules.Signatures;
using Mazda.Domain.Modules.Validation;

namespace Mazda.Application.Modules.Validation;

// ── DTOs ─────────────────────────────────────────────────────────────

public record FunctionValidationDto(
    Guid Id,
    Guid FunctionId,
    string Name,
    /// state | action
    string Kind,
    int Ordinal,
    /// Pending | Running | Works | Fixed | Broken | Skipped | NotReached
    string Verdict,
    string Summary,
    string Problem,
    int Runs,
    int PassingRuns,
    /// For Fixed: the body before and after the fix.
    string BodyBefore,
    string BodyAfter,
    bool Undone,
    DateTime? StartedAt,
    DateTime? FinishedAt);

public record ValidationRunDto(
    Guid Id,
    Guid SignatureId,
    /// Running | Completed | Failed | Stopped
    string Status,
    string StartUrl,
    IReadOnlyList<string> AllowedOrigins,
    string Hint,
    decimal CostUsd,
    string Error,
    DateTime CreatedAt,
    DateTime StartedAt,
    DateTime? FinishedAt,
    /// The engine is running it in this process (its live feed exists).
    bool Live,
    IReadOnlyList<FunctionValidationDto> Functions);

internal static class ValidationMapper
{
    public static FunctionValidationDto ToDto(this FunctionValidation f) => new(
        f.Id, f.FunctionId, f.Name, f.Kind, f.Ordinal, f.Verdict.ToString(), f.Summary, f.Problem, f.Runs, f.PassingRuns,
        f.BodyBefore, f.BodyAfter, f.Undone, f.StartedAt, f.FinishedAt);

    public static ValidationRunDto ToDto(this ValidationRun r, IEnumerable<FunctionValidation> functions, bool live) => new(
        r.Id, r.SignatureId, r.Status.ToString(), r.StartUrl, RecordingMapper.ParseOrigins(r.AllowedOriginsJson), r.Hint,
        r.CostUsd, r.Error, r.CreatedAt, r.StartedAt, r.FinishedAt, live,
        functions.OrderBy(f => f.Ordinal).Select(f => f.ToDto()).ToList());
}

// ── Start ────────────────────────────────────────────────────────────

/// <param name="FunctionIds">Only these functions; null or empty for the whole catalogue.</param>
/// <param name="AcceptRisk">The author accepts responsibility for whatever the functions and the agent do; required.</param>
public record StartValidationCommand(Guid SignatureId, IReadOnlyList<Guid>? FunctionIds, string? Hint, bool AcceptRisk, IReadOnlyList<string>? AllowedOrigins)
    : IRequest<Result<ValidationRunDto>>;

public class StartValidationValidator : AbstractValidator<StartValidationCommand>
{
    public StartValidationValidator()
    {
        RuleFor(x => x.SignatureId).NotEmpty();
        RuleFor(x => x.AcceptRisk).Equal(true)
            .WithMessage("Accept responsibility first: the functions really run, so they may create, delete or submit anything the app allows.");
        RuleFor(x => x.Hint).MaximumLength(ValidationRun.MaxHint);
        RuleForEach(x => x.AllowedOrigins).Must(o => UrlTemplater.Origin(o) is not null)
            .WithMessage("Allowed origins must look like https://host[:port].");
    }
}

public class StartValidationHandler(
    ISignatureRepository signatures,
    IValidationRepository runs,
    IAutoLearnRepository autoLearn,
    AutoLearnLive autoLearnLive,
    IRecordingRepository recordings,
    IRecordingHost host,
    IUserSettingsRepository userSettings,
    ICdpClient cdp,
    IBrowserAgent agent,
    ValidationLive live,
    IExecutionRegistry feed,
    IServiceScopeFactory scopes,
    ICurrentUser me,
    IUnitOfWork uow) : IRequestHandler<StartValidationCommand, Result<ValidationRunDto>>
{
    public async Task<Result<ValidationRunDto>> Handle(StartValidationCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<ValidationRunDto>(Error.Validation("Not authenticated."));
        var owner = me.UserId.Value;
        if (!cmd.AcceptRisk) return Result.Failure<ValidationRunDto>(Error.Validation("Accept responsibility first."));
        var sig = await signatures.FindByIdAsync(cmd.SignatureId, owner, ct);
        if (sig is null) return Result.Failure<ValidationRunDto>(Error.NotFound("Signature"));

        var chosen = cmd.FunctionIds is { Count: > 0 } ids
            ? sig.Functions.Where(f => ids.Contains(f.Id)).ToList()
            : sig.Functions.ToList();
        if (chosen.Count == 0)
            return Result.Failure<ValidationRunDto>(Error.Validation(sig.Functions.Count == 0
                ? "This signature has no functions yet. Generate the catalogue on the Functions step first."
                : "None of the chosen functions is in this signature's catalogue."));

        // Held from here until the run is registered (or the start is refused), so two starts at once cannot both pass.
        if (!live.TryReserve(owner))
            return Result.Failure<ValidationRunDto>(Error.Conflict("A validation is already going. Stop it first."));
        try { return await StartReservedAsync(cmd, owner, sig, chosen, ct); }
        finally { live.Unreserve(owner); }
    }

    private async Task<Result<ValidationRunDto>> StartReservedAsync(StartValidationCommand cmd, Guid owner, Signature sig, List<SignatureFunction> chosen, CancellationToken ct)
    {
        if (await autoLearn.FindLiveForOwnerAsync(owner, ct) is { Status: Domain.Modules.AutoLearn.AutoLearnStatus.Running } going && autoLearnLive.IsLive(going.Id))
            return Result.Failure<ValidationRunDto>(Error.Conflict("Mazda is learning this tab automatically. Stop that run first."));
        if (await RecordingStarter.ActiveConflictAsync(recordings, host, owner, ct) is { } busy)
            return Result.Failure<ValidationRunDto>(Error.Conflict(busy));
        if (await agent.UnavailableReasonAsync(ct) is { } why)
            return Result.Failure<ValidationRunDto>(Error.Validation(why.Replace("Learning automatically", "Validating functions", StringComparison.Ordinal)));

        var (target, error) = await CdpTargetResolver.ResolveValidatedAsync(userSettings, cdp, owner, ct);
        if (error is not null) return Result.Failure<ValidationRunDto>(Error.Validation(error));
        if (target.TargetId is null)
            return Result.Failure<ValidationRunDto>(Error.Validation(
                "Attach a browser tab first (browser chip in the top bar). The functions run in that tab."));
        var url = await CurrentUrlAsync(target, ct);

        var origins = (cmd.AllowedOrigins ?? Array.Empty<string>())
            .Select(UrlTemplater.Origin).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (origins.Count == 0 && url is not null && PageSnapshot.OriginOf(url) is { } pageOrigin) origins.Add(pageOrigin);
        if (origins.Count == 0)
            return Result.Failure<ValidationRunDto>(Error.Validation(
                "The attached tab is not on an http(s) page. Open the app the functions belong to in it first."));

        var run = ValidationRun.Start(owner, sig.Id, UrlTemplater.RedactQuery(url ?? origins[0]), JsonSerializer.Serialize(origins), cmd.Hint);
        // State functions first: what they read helps the agent pick arguments for the actions.
        var rows = chosen
            .OrderBy(f => f.Kind == FunctionKind.State ? 0 : 1).ThenBy(f => f.Order).ThenBy(f => f.Name, StringComparer.Ordinal)
            .Select((f, i) => FunctionValidation.Create(run.Id, f.Id, f.Name, f.Kind == FunctionKind.State ? "state" : "action", i))
            .ToList();
        await runs.AddAsync(run, rows, ct);
        await uow.SaveChangesAsync(ct);
        ValidationLauncher.Launch(run, origins, live, feed, scopes);
        return Result.Success(run.ToDto(rows, live: true));
    }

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

internal static class ValidationLauncher
{
    /// <summary>Runs the engine in its own scope; the request returns at once and the feed carries progress.</summary>
    public static void Launch(ValidationRun run, IReadOnlyList<string> origins, ValidationLive live, IExecutionRegistry feed, IServiceScopeFactory scopes)
    {
        feed.Reset(run.Id);
        feed.Append(run.Id, ValidationFeed.Prefix + "{\"type\":\"starting\"}");
        var liveRun = live.Begin(run.Id, run.OwnerId, run.SignatureId, origins);
        _ = Task.Run(async () =>
        {
            using var scope = scopes.CreateScope();
            var engine = ActivatorUtilities.CreateInstance<ValidationEngine>(scope.ServiceProvider);
            await engine.RunAsync(run.Id, run.OwnerId, liveRun);
        });
    }
}

// ── Stop ─────────────────────────────────────────────────────────────

public record StopValidationCommand(Guid Id) : IRequest<Result<ValidationRunDto>>;

public class StopValidationHandler(IValidationRepository runs, ValidationLive live, ICurrentUser me, IUnitOfWork uow)
    : IRequestHandler<StopValidationCommand, Result<ValidationRunDto>>
{
    public const string OrphanMessage = "The API restarted while this validation was going.";

    public async Task<Result<ValidationRunDto>> Handle(StopValidationCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<ValidationRunDto>(Error.Validation("Not authenticated."));
        var run = await runs.FindAsync(cmd.Id, me.UserId.Value, ct);
        if (run is null) return Result.Failure<ValidationRunDto>(Error.NotFound("Validation"));
        var functions = await runs.ListFunctionsAsync(run.Id, ct);
        // The engine marks the run Stopped once the agent and the driver are down, and undoes an unconfirmed fix.
        if (!live.Cancel(run.Id) && run.IsLive)
        {
            foreach (var f in functions.Where(f => f.IsOpen)) f.Finish(FunctionVerdict.NotReached, null, OrphanMessage, f.Runs, f.PassingRuns);
            run.Finish(ValidationStatus.Failed, OrphanMessage);
            await uow.SaveChangesAsync(ct);
        }
        return Result.Success(run.ToDto(functions, live.IsLive(run.Id)));
    }
}

// ── Reads / delete ───────────────────────────────────────────────────

public record GetValidationQuery(Guid Id) : IRequest<Result<ValidationRunDto>>;

public class GetValidationHandler(IValidationRepository runs, ValidationLive live, ICurrentUser me)
    : IRequestHandler<GetValidationQuery, Result<ValidationRunDto>>
{
    public async Task<Result<ValidationRunDto>> Handle(GetValidationQuery q, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<ValidationRunDto>(Error.Validation("Not authenticated."));
        var run = await runs.FindAsync(q.Id, me.UserId.Value, ct);
        if (run is null) return Result.Failure<ValidationRunDto>(Error.NotFound("Validation"));
        return Result.Success(run.ToDto(await runs.ListFunctionsAsync(run.Id, ct), live.IsLive(run.Id)));
    }
}

public record ListValidationsQuery(Guid SignatureId) : IRequest<Result<IReadOnlyList<ValidationRunDto>>>;

public class ListValidationsHandler(IValidationRepository runs, ValidationLive live, ICurrentUser me)
    : IRequestHandler<ListValidationsQuery, Result<IReadOnlyList<ValidationRunDto>>>
{
    public async Task<Result<IReadOnlyList<ValidationRunDto>>> Handle(ListValidationsQuery q, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<IReadOnlyList<ValidationRunDto>>(Error.Validation("Not authenticated."));
        var list = await runs.ListBySignatureAsync(q.SignatureId, me.UserId.Value, ct);
        var functions = (await runs.ListFunctionsAsync(list.Select(r => r.Id).ToList(), ct)).ToLookup(f => f.RunId);
        return Result.Success<IReadOnlyList<ValidationRunDto>>(list.Select(r => r.ToDto(functions[r.Id], live.IsLive(r.Id))).ToList());
    }
}

public record DeleteValidationCommand(Guid Id) : IRequest<Result>;

public class DeleteValidationHandler(IValidationRepository runs, ValidationLive live, ICurrentUser me, IUnitOfWork uow)
    : IRequestHandler<DeleteValidationCommand, Result>
{
    public async Task<Result> Handle(DeleteValidationCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure(Error.Validation("Not authenticated."));
        var run = await runs.FindAsync(cmd.Id, me.UserId.Value, ct);
        if (run is null) return Result.Failure(Error.NotFound("Validation"));
        if (live.IsLive(run.Id)) return Result.Failure(Error.Validation("Stop the validation before deleting it."));
        // Fixes it kept stay: they are ordinary bodies now (their history rows stay too).
        await runs.RemoveAsync(run, ct);
        await uow.SaveChangesAsync(ct);
        return Result.Success();
    }
}

// ── Undo one fix ─────────────────────────────────────────────────────

public record RevertValidationFixCommand(Guid Id, Guid FunctionValidationId) : IRequest<Result<ValidationRunDto>>;

public class RevertValidationFixHandler(
    IValidationRepository runs, ISignatureRepository signatures, IFunctionBodyHistory history, ValidationLive live, ICurrentUser me, IUnitOfWork uow)
    : IRequestHandler<RevertValidationFixCommand, Result<ValidationRunDto>>
{
    public async Task<Result<ValidationRunDto>> Handle(RevertValidationFixCommand cmd, CancellationToken ct)
    {
        if (me.UserId is null) return Result.Failure<ValidationRunDto>(Error.Validation("Not authenticated."));
        var run = await runs.FindAsync(cmd.Id, me.UserId.Value, ct);
        if (run is null) return Result.Failure<ValidationRunDto>(Error.NotFound("Validation"));
        if (live.IsLive(run.Id)) return Result.Failure<ValidationRunDto>(Error.Conflict("Wait for the validation to finish, or stop it."));
        var functions = await runs.ListFunctionsAsync(run.Id, ct);
        var row = functions.FirstOrDefault(f => f.Id == cmd.FunctionValidationId);
        if (row is null) return Result.Failure<ValidationRunDto>(Error.NotFound("Function result"));
        if (row.Verdict != FunctionVerdict.Fixed || row.Undone)
            return Result.Failure<ValidationRunDto>(Error.Validation($"This validation kept no fix of {row.Name} to undo."));

        var sig = await signatures.FindByIdAsync(run.SignatureId, me.UserId.Value, ct);
        var fn = sig?.Functions.FirstOrDefault(f => f.Id == row.FunctionId);
        if (fn is null) return Result.Failure<ValidationRunDto>(Error.NotFound("Function"));
        // Only this run's fix may be undone: a later edit (by hand, or another validation's fix) would be lost.
        if (row.BodyAfter is { Length: > 0 } fixedBody && !LiveValidationCall.SameBody(fn.Body, fixedBody))
            return Result.Failure<ValidationRunDto>(Error.Conflict(
                $"{row.Name} has changed since this validation fixed it (edited by hand or fixed again later). " +
                "Undoing this fix would throw that change away; edit the function instead."));
        var revision = await history.LatestRevisionAsync(fn.Id, run.Id, ct);
        fn.UpdateBody(revision?.Body ?? row.BodyBefore);
        if (revision is not null) await history.RemoveRevisionAsync(revision, ct);
        row.MarkUndone();
        await uow.SaveChangesAsync(ct);
        return Result.Success(run.ToDto(functions, live: false));
    }
}
