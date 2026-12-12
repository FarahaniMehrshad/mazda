using System.Collections.Concurrent;

namespace Mazda.Application.Common;

/// <summary>
/// One writer at a time per signature, for work that reads the signature's
/// elements, merges, and writes them all back (<c>ReplaceElementsAsync</c>
/// deletes every row and inserts the merged set). Two such writers at once
/// would each start from the same elements and the last to commit would drop
/// the other's. AutoPilot learns from two recordings at once, so it matters.
/// In-process: Mazda runs one API instance.
/// </summary>
public static class SignatureLocks
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Locks = new();

    /// <summary>Waits for the signature's lock; dispose the result to release it.</summary>
    public static async Task<IDisposable> AcquireAsync(Guid signatureId, CancellationToken ct = default)
    {
        var gate = Locks.GetOrAdd(signatureId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release();
        }
    }
}
