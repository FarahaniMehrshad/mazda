using System.Collections.Concurrent;
using MediatR;
using Mazda.Application.Common;
using Mazda.Application.Common.Abstractions;
using Mazda.Domain.Common;

namespace Mazda.Application.Modules.Signatures;

/// <summary>
/// The steps of the function builds running now (and of those that ended in
/// the last few minutes), per user and signature, so the page can show them
/// while its "build" request waits. Steps: gather → write → review → fix
/// (only when a function breaks a rule) → save.
/// </summary>
public sealed class CatalogueBuilds
{
    /// <summary>How long the steps of a finished build stay readable.</summary>
    public static readonly TimeSpan KeepFinished = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<(Guid Owner, Guid Signature), StepProgress> _builds = new();

    /// <summary>A new build's progress, replacing the last one of this signature.</summary>
    public StepProgress Start(Guid owner, Guid signatureId)
    {
        var p = new StepProgress();
        _builds[(owner, signatureId)] = p;
        return p;
    }

    /// <summary>
    /// Marks this build as failed if it ended without finishing (an error, a
    /// dropped request). Only <paramref name="mine"/>: a newer build of the
    /// same signature may hold the entry by now and is still running.
    /// </summary>
    public static void EndIfOpen(StepProgress? mine)
    {
        if (mine is { FinishedAt: null })
            mine.Finish(false, "The build stopped before it finished. Build again.");
    }

    public IReadOnlyList<ProgressStepDto>? StepsOf(Guid owner, Guid signatureId)
    {
        if (!_builds.TryGetValue((owner, signatureId), out var p)) return null;
        if (p.FinishedAt is { } done && DateTime.UtcNow - done > KeepFinished)
        {
            _builds.TryRemove((owner, signatureId), out _);
            return null;
        }
        var steps = p.Snapshot();
        return steps.Count == 0 ? null : steps;
    }

    /// <summary>The generator's moments as page steps, in plain words.</summary>
    internal sealed class Reporter(StepProgress p) : ICatalogueProgress
    {
        private int _flagged;

        public void Writing() => p.Begin("write", "Writing the functions",
            "The AI is writing a function for each thing you can do or read on the page. This usually takes two to five minutes.");

        public void Written(int state, int actions) => p.Detail(
            $"Wrote {state + actions} {(state + actions == 1 ? "function" : "functions")}: {state} that {(state == 1 ? "reads" : "read")} the page, {actions} that {(actions == 1 ? "acts" : "act")} on it.");

        public void Reviewed(int flagged)
        {
            _flagged = flagged;
            p.Begin("review", "Checking them against Mazda's rules",
                flagged == 0 ? "Every function follows the rules." : $"{flagged} {(flagged == 1 ? "needs" : "need")} a fix: waiting on the page in a way that can hang or fail.");
        }

        public void Fixing(int count) => p.Begin("fix", $"Fixing {count} {(count == 1 ? "function" : "functions")}",
            "The AI is rewriting only the lines that break a rule.");

        public void Fixed(int count) => p.Detail(count == _flagged
            ? $"All {count} fixed."
            : $"{count} of {_flagged} fixed; Mazda removed the risky waits from the rest itself.");
    }
}

/// <summary>The steps of this signature's current (or last few minutes') function build.</summary>
public record GetCatalogueProgressQuery(Guid SignatureId) : IRequest<Result<IReadOnlyList<ProgressStepDto>>>;

public class GetCatalogueProgressHandler(CatalogueBuilds builds, ICurrentUser me)
    : IRequestHandler<GetCatalogueProgressQuery, Result<IReadOnlyList<ProgressStepDto>>>
{
    public Task<Result<IReadOnlyList<ProgressStepDto>>> Handle(GetCatalogueProgressQuery q, CancellationToken ct)
    {
        if (me.UserId is null)
            return Task.FromResult(Result.Failure<IReadOnlyList<ProgressStepDto>>(Error.Validation("Not authenticated.")));
        return Task.FromResult(Result.Success(builds.StepsOf(me.UserId.Value, q.SignatureId) ?? (IReadOnlyList<ProgressStepDto>)Array.Empty<ProgressStepDto>()));
    }
}
