using Mazda.Application.Common;
using System.Collections.Concurrent;
using System.Text.Json;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Common.Usage;
using Mazda.Application.Modules.AutoLearn;
using Mazda.Domain.Common;
using Mazda.Domain.Modules.Recordings;
using Microsoft.Extensions.DependencyInjection;

namespace Mazda.Application.Modules.Recordings;

/// <summary>
/// AutoPilot learns from each recording by itself: as soon as one ends it is
/// analyzed on its own (small input) and applied with the same default the
/// review dialog pre-ticks (every proposed element some recording used). A
/// failure is kept on the recording as a plain reason. Manual signatures are
/// never touched: their author reviews and applies by hand.
/// </summary>
public sealed class AutoPilotLearning(IServiceScopeFactory scopes)
{
    /// <summary>Analyses at once, so a burst of recordings does not take every bridge slot.</summary>
    public const int MaxAtOnce = 2;

    private readonly ConcurrentDictionary<Guid, byte> _busy = new();
    private readonly SemaphoreSlim _slots = new(MaxAtOnce);
    private readonly ConcurrentDictionary<Guid, StepProgress> _progress = new();

    /// <summary>How long the steps of a finished learning stay on the page.</summary>
    public static readonly TimeSpan KeepFinishedSteps = TimeSpan.FromMinutes(10);

    /// <summary>True while this recording is being (or waiting to be) learned from.</summary>
    public bool IsLearning(Guid recordingId) => _busy.ContainsKey(recordingId);

    /// <summary>The steps of learning from a recording: while it runs and for a while after; null otherwise.</summary>
    public IReadOnlyList<ProgressStepDto>? StepsOf(Guid recordingId)
    {
        if (!_progress.TryGetValue(recordingId, out var p)) return null;
        if (p.FinishedAt is { } done && DateTime.UtcNow - done > KeepFinishedSteps)
        {
            _progress.TryRemove(recordingId, out _);
            return null;
        }
        var steps = p.Snapshot();
        return steps.Count == 0 ? null : steps;
    }

    /// <summary>Whether a recording still waits to be learned from (its signature's mode aside).</summary>
    public static bool NeedsLearning(RecordingSession r) =>
        r.Status == RecordingStatus.Completed && r.ActionCount > 0 && !string.IsNullOrWhiteSpace(r.EpisodesJson) &&
        r.AppliedAt is null && r.AutoLearnSectionId is null && string.IsNullOrEmpty(r.LearnError);

    /// <summary>Learns from one recording in the background.</summary>
    public void Learn(Guid recordingId) => _ = Task.Run(() => LearnAsync(recordingId, CancellationToken.None));

    /// <summary>Learns from every recording that still waits (one signature, or all after a restart).</summary>
    public void LearnPending(Guid? signatureId = null) => _ = Task.Run(async () =>
    {
        IReadOnlyList<Guid> ids;
        try
        {
            using var scope = scopes.CreateScope();
            ids = await scope.ServiceProvider.GetRequiredService<IRecordingRepository>().ListUnlearnedAutoPilotAsync(signatureId);
        }
        catch { return; }
        await Task.WhenAll(ids.Select(id => LearnAsync(id, CancellationToken.None)));
    });

    /// <summary>
    /// Analyzes (unless a proposal is already stored) and applies one recording
    /// of an AutoPilot signature. False when there was nothing to do; a failure
    /// is saved on the recording rather than thrown.
    /// </summary>
    public async Task<bool> LearnAsync(Guid recordingId, CancellationToken ct)
    {
        if (!_busy.TryAdd(recordingId, 0)) return false;
        var progress = new StepProgress();
        _progress[recordingId] = progress;
        try
        {
            if (!_slots.Wait(0))
            {
                progress.Begin("wait", "Waiting for its turn", $"Mazda learns from {MaxAtOnce} recordings at a time.");
                await _slots.WaitAsync(ct);
            }
            try
            {
                var learned = await LearnLockedAsync(recordingId, progress, ct);
                // Nothing was done (already learned, or not AutoPilot): no steps to show.
                if (!learned && progress.FinishedAt is null) _progress.TryRemove(recordingId, out _);
                return learned;
            }
            finally { _slots.Release(); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var reason = ExceptionMessage.Describe(ex);
            progress.Finish(false, reason);
            await SaveErrorAsync(recordingId, reason);
            return false;
        }
        finally
        {
            // Stopped (cancelled) before it finished: its steps would show as running for good.
            if (progress.FinishedAt is null)
                _progress.TryRemove(new KeyValuePair<Guid, StepProgress>(recordingId, progress));
            _busy.TryRemove(recordingId, out _);
        }
    }

    private async Task<bool> LearnLockedAsync(Guid recordingId, StepProgress progress, CancellationToken ct)
    {
        Guid owner, signatureId;
        string sigName;
        using (var scope = scopes.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var recordings = sp.GetRequiredService<IRecordingRepository>();
            var signatures = sp.GetRequiredService<ISignatureRepository>();
            var rec = await recordings.FindByIdUnscopedAsync(recordingId, ct);
            if (rec is null || !NeedsLearning(rec)) return false;
            var sig = await signatures.FindByIdAsync(rec.SignatureId, rec.OwnerId, ct);
            if (sig is null || !sig.IsAutoPilot) return false;
            (owner, signatureId, sigName) = (rec.OwnerId, sig.Id, sig.Name);
            LlmUsageContext.Begin(owner, LlmUsageKinds.RecordingAnalysis, sig.Id, $"{sig.Name}: learn from a recording");
            progress.Begin("read", "Reading your recording", ReadDetail(rec));

            if (string.IsNullOrWhiteSpace(rec.ProposalJson))
            {
                var analyzed = await RecordingAnalysis.AnalyzeAsync(recordings, signatures,
                    sp.GetRequiredService<IRecordingAnalyzer>(), sp.GetRequiredService<IUnitOfWork>(),
                    owner, new AnalyzeSignatureRecordingsCommand(sig.Id, new[] { recordingId }), null, ct,
                    new StepsProgress(progress));
                if (analyzed.IsFailure)
                {
                    progress.Finish(false, analyzed.Error.Message);
                    await SaveErrorAsync(recordingId, analyzed.Error.Message);
                    return false;
                }
            }
            else progress.Begin("understand", "Understanding what you did", "Mazda already understood this recording; using that.");
        }

        // A fresh scope: applying clears the change tracker and must see the stored proposal.
        using (var scope = scopes.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var recordings = sp.GetRequiredService<IRecordingRepository>();
            var rec = await recordings.FindByIdAsync(recordingId, owner, ct);
            if (rec is null || rec.AppliedAt is not null) { progress.Finish(true); return false; }
            progress.Begin("add", $"Adding it to {sigName}", "Saving the parts of the page and the ways to use them.");
            if (DefaultSelectors(rec.ProposalJson) is not { } accepted)
            {
                const string unreadable = "What Mazda learned from this recording could not be read. Record it again.";
                progress.Finish(false, unreadable);
                await SaveErrorAsync(recordingId, unreadable);
                return false;
            }
            var applied = await RecordingApply.ApplyAsync(recordings, sp.GetRequiredService<ISignatureRepository>(),
                sp.GetRequiredService<IUnitOfWork>(), owner, new ApplyRecordingCommand(recordingId, accepted), ct);
            if (applied.IsFailure)
            {
                progress.Finish(false, applied.Error.Message);
                await SaveErrorAsync(recordingId, applied.Error.Message);
                return false;
            }
            progress.Finish(true, AddedDetail(applied.Value));
        }
        return true;
    }

    /// <summary>"63 steps over 1 min 21 s", and how much was shortened or left out to fit.</summary>
    internal static string ReadDetail(RecordingSession rec)
    {
        var steps = EpisodeRefresh.EpisodeCount(rec.EpisodesJson);
        var text = $"{steps} {(steps == 1 ? "step" : "steps")}";
        if (rec.EndedAt is { } end)
        {
            var d = end - rec.StartedAt;
            text += d.TotalMinutes >= 1 ? $" over {(int)d.TotalMinutes} min {d.Seconds:00} s" : $" over {Math.Max(1, (int)d.TotalSeconds)} s";
        }
        var omitted = EpisodeRefresh.TopLevelCount(rec.EpisodesJson, "omittedEpisodes");
        var brief = EpisodeRefresh.TopLevelCount(rec.EpisodesJson, "briefEpisodes");
        if (omitted > 0) text += $"; the last {omitted} did not fit";
        else if (brief > 0) text += $"; {brief} repeated or long ones shortened to fit";
        return text + ".";
    }

    /// <summary>What applying added, in plain words.</summary>
    internal static string AddedDetail(ApplyRecordingResultDto r)
    {
        var parts = new List<string>();
        if (r.AddedElements > 0) parts.Add($"added {r.AddedElements} new {(r.AddedElements == 1 ? "part" : "parts")} of the page");
        if (r.EnrichedElements > 0) parts.Add($"improved {r.EnrichedElements} Mazda already knew");
        if (r.AddedEdges > 0) parts.Add($"learned {r.AddedEdges} new {(r.AddedEdges == 1 ? "way" : "ways")} to move through it");
        if (parts.Count == 0) return "Nothing new: Mazda already knew everything this recording shows.";
        var s = string.Join(", ", parts);
        return char.ToUpperInvariant(s[0]) + s[1..] + ".";
    }

    /// <summary>Turns the analysis's moments into the Learn page's steps.</summary>
    private sealed class StepsProgress(StepProgress p) : IAnalysisProgress
    {
        public void Asking(int episodes) => p.Begin("understand", "Understanding what you did",
            $"The AI is reading {episodes} {(episodes == 1 ? "step" : "steps")} and what the page did after each. This usually takes one to three minutes.");

        public void Answered(int elements, int transitions) => p.Detail(
            $"The AI found {elements} {(elements == 1 ? "part" : "parts")} of the page and {transitions} {(transitions == 1 ? "way" : "ways")} to move between them.");

        public void Checked(int confirmed, int setAside) => p.Begin("check", "Checking it against your recording",
            setAside > 0
                ? $"{confirmed} confirmed by what you did; {setAside} set aside because the recording does not show them in use."
                : $"All {confirmed} confirmed by what you did.");
    }

    /// <summary>
    /// The selectors a reviewer would apply by default: every proposed element
    /// except those no recording used. Null when the proposal is unreadable.
    /// </summary>
    public static IReadOnlyList<string>? DefaultSelectors(string? proposalJson)
    {
        if (string.IsNullOrWhiteSpace(proposalJson)) return null;
        try
        {
            var proposal = JsonSerializer.Deserialize<RecordingAnalysisResult>(proposalJson);
            return proposal?.Elements.Where(e => !e.Untried).Select(e => e.Selector).ToList();
        }
        catch (JsonException) { return null; }
    }

    private async Task SaveErrorAsync(Guid recordingId, string reason)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var sp = scope.ServiceProvider;
            var rec = await sp.GetRequiredService<IRecordingRepository>().FindByIdUnscopedAsync(recordingId, CancellationToken.None);
            if (rec is null) return;
            rec.SetLearnError(string.IsNullOrWhiteSpace(reason) ? "Learning from this recording failed." : reason);
            await sp.GetRequiredService<IUnitOfWork>().SaveChangesAsync(CancellationToken.None);
        }
        catch { /* the recording stays waiting; the next start tries again */ }
    }
}
