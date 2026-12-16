using System.Collections.Concurrent;

namespace Mazda.Application.Modules.Generations;

/// <summary>
/// Lets the author stop a run on the Run page: its planning (gathering the
/// page's state and asking the AI for a plan) or its execution in the browser.
///
/// Planning answers inside its own request, so the page does not know the
/// generation's id until it is done: a plan is found by owner and target (the
/// signature or the workspace being run).
/// An execution is found by its generation id.
/// </summary>
public sealed class RunStops
{
    private readonly ConcurrentDictionary<(Guid Owner, Guid Target), Stoppable> _plans = new();
    private readonly ConcurrentDictionary<Guid, Stoppable> _runs = new();

    /// <summary>Registers a planning; it can be stopped until the result is disposed.</summary>
    public Stoppable BeginPlan(Guid ownerId, Guid targetId, CancellationToken linked = default)
    {
        var key = (ownerId, targetId);
        var s = new Stoppable(linked, () => { });
        s.Forget = () => _plans.TryRemove(new KeyValuePair<(Guid, Guid), Stoppable>(key, s));
        _plans[key] = s;
        return s;
    }

    /// <summary>Stops the owner's planning on this signature or workspace. False when none is open.</summary>
    public bool StopPlan(Guid ownerId, Guid targetId)
        => _plans.TryGetValue((ownerId, targetId), out var s) && s.Stop();

    /// <summary>Registers an execution; it can be stopped until the result is disposed.</summary>
    public Stoppable BeginExecution(Guid generationId)
    {
        var s = new Stoppable(default, () => { });
        s.Forget = () => _runs.TryRemove(new KeyValuePair<Guid, Stoppable>(generationId, s));
        _runs[generationId] = s;
        return s;
    }

    /// <summary>Stops an execution. False when it is not running.</summary>
    public bool StopExecution(Guid generationId)
        => _runs.TryGetValue(generationId, out var s) && s.Stop();

    public bool IsExecuting(Guid generationId) => _runs.ContainsKey(generationId);

    public sealed class Stoppable : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private int _stopped;
        private int _disposed;

        internal Stoppable(CancellationToken linked, Action forget)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(linked);
            Forget = forget;
        }

        internal Action Forget { get; set; }

        /// <summary>Cancelled when the author stops it (or the linked token is).</summary>
        public CancellationToken Token => _cts.Token;

        /// <summary>The author asked to stop it (not a timeout or a lost request).</summary>
        public bool Stopped => Volatile.Read(ref _stopped) == 1;

        internal bool Stop()
        {
            if (Volatile.Read(ref _disposed) == 1) return false;
            Interlocked.Exchange(ref _stopped, 1);
            try { _cts.Cancel(); } catch (ObjectDisposedException) { return false; }
            return true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            Forget();
            _cts.Dispose();
        }
    }
}
