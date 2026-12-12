using System.Collections.Concurrent;

namespace Mazda.Application.Common.Usage;

/// <summary>
/// The LLM calls that are waiting for an answer right now, and those that
/// ended a moment ago, per user. A call can take minutes; the pages poll this
/// so the author sees that Mazda is working (and on what, for how long)
/// rather than a button that seems stuck.
/// </summary>
public sealed class LlmActivity
{
    /// <summary>How long an ended call stays listed, so a page sees it finish.</summary>
    public static readonly TimeSpan KeepEnded = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<Guid, LlmActivityCall> _calls = new();

    /// <summary>Registers a call that is starting; dispose the result when it ends.</summary>
    public Handle Start(string purpose, string provider, string model, int timeoutSeconds)
    {
        var scope = LlmUsageContext.Current;
        var call = new LlmActivityCall(Guid.NewGuid(), scope?.OwnerId, scope?.Kind ?? "", scope?.SubjectId,
            scope?.SubjectLabel ?? "", purpose, provider, model, DateTime.UtcNow, timeoutSeconds);
        _calls[call.Id] = call;
        Sweep();
        return new Handle(this, call.Id);
    }

    private void End(Guid id, bool ok, long outputTokens)
    {
        if (_calls.TryGetValue(id, out var call))
            _calls[id] = call with { EndedAt = DateTime.UtcNow, Ok = ok, OutputTokens = outputTokens };
    }

    /// <summary>The owner's calls: waiting ones, then those that ended within <see cref="KeepEnded"/>.</summary>
    public IReadOnlyList<LlmActivityCall> For(Guid ownerId)
    {
        Sweep();
        return _calls.Values.Where(c => c.OwnerId == ownerId)
            .OrderBy(c => c.EndedAt is null ? 0 : 1).ThenByDescending(c => c.StartedAt).ToList();
    }

    private void Sweep()
    {
        var cutoff = DateTime.UtcNow - KeepEnded;
        foreach (var (id, c) in _calls)
            if (c.EndedAt is { } ended && ended < cutoff) _calls.TryRemove(id, out _);
    }

    public sealed class Handle(LlmActivity owner, Guid id) : IDisposable
    {
        private bool _ok;
        private long _outputTokens;
        private int _ended;

        /// <summary>The answer arrived.</summary>
        public void Succeeded(long outputTokens) { _ok = true; _outputTokens = outputTokens; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0) owner.End(id, _ok, _outputTokens);
        }
    }
}

/// <param name="Kind">What the work is (<see cref="LlmUsageKinds"/>).</param>
/// <param name="Purpose">What this call does, as the usage ledger names it.</param>
/// <param name="TimeoutSeconds">When the call gives up by itself.</param>
public sealed record LlmActivityCall(
    Guid Id, Guid? OwnerId, string Kind, Guid? SubjectId, string SubjectLabel, string Purpose,
    string Provider, string Model, DateTime StartedAt, int TimeoutSeconds,
    DateTime? EndedAt = null, bool? Ok = null, long OutputTokens = 0);
