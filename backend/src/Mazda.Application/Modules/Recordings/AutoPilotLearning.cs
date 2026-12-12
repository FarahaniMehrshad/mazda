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

    /// <summary>True while this recording is being (or waiting to be) learned from.</summary>
    public bool IsLearning(Guid recordingId) => _busy.ContainsKey(recordingId);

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
        try
        {
            await _slots.WaitAsync(ct);
            try { return await LearnLockedAsync(recordingId, ct); }
            finally { _slots.Release(); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await SaveErrorAsync(recordingId, ExceptionMessage.Describe(ex));
            return false;
        }
        finally { _busy.TryRemove(recordingId, out _); }
    }

    private async Task<bool> LearnLockedAsync(Guid recordingId, CancellationToken ct)
    {
        Guid owner, signatureId;
        using (var scope = scopes.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var recordings = sp.GetRequiredService<IRecordingRepository>();
            var signatures = sp.GetRequiredService<ISignatureRepository>();
            var rec = await recordings.FindByIdUnscopedAsync(recordingId, ct);
            if (rec is null || !NeedsLearning(rec)) return false;
            var sig = await signatures.FindByIdAsync(rec.SignatureId, rec.OwnerId, ct);
            if (sig is null || !sig.IsAutoPilot) return false;
            (owner, signatureId) = (rec.OwnerId, sig.Id);
            LlmUsageContext.Begin(owner, LlmUsageKinds.RecordingAnalysis, sig.Id, $"{sig.Name}: learn from a recording");

            if (string.IsNullOrWhiteSpace(rec.ProposalJson))
            {
                var analyzed = await RecordingAnalysis.AnalyzeAsync(recordings, signatures,
                    sp.GetRequiredService<IRecordingAnalyzer>(), sp.GetRequiredService<IUnitOfWork>(),
                    owner, new AnalyzeSignatureRecordingsCommand(sig.Id, new[] { recordingId }), null, ct);
                if (analyzed.IsFailure)
                {
                    await SaveErrorAsync(recordingId, analyzed.Error.Message);
                    return false;
                }
            }
        }

        // A fresh scope: applying clears the change tracker and must see the stored proposal.
        using (var scope = scopes.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var recordings = sp.GetRequiredService<IRecordingRepository>();
            var rec = await recordings.FindByIdAsync(recordingId, owner, ct);
            if (rec is null || rec.AppliedAt is not null) return false;
            if (DefaultSelectors(rec.ProposalJson) is not { } accepted)
            {
                await SaveErrorAsync(recordingId, "What Mazda learned from this recording could not be read. Record it again.");
                return false;
            }
            var applied = await RecordingApply.ApplyAsync(recordings, sp.GetRequiredService<ISignatureRepository>(),
                sp.GetRequiredService<IUnitOfWork>(), owner, new ApplyRecordingCommand(recordingId, accepted), ct);
            if (applied.IsFailure)
            {
                await SaveErrorAsync(recordingId, applied.Error.Message);
                return false;
            }
        }
        return true;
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
