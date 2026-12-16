using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Mazda.Domain.Modules.AutoLearn;

namespace Mazda.Application.Modules.AutoLearn;

/// <summary>The section being recorded right now.</summary>
public sealed class LiveSection
{
    public required Guid SectionId { get; init; }
    public required int Ordinal { get; init; }
    public required string Area { get; init; }
    public required string Intent { get; init; }
    public required int Part { get; init; }
    public required Guid RecordingId { get; init; }
    public DateTime StartedAt { get; init; } = DateTime.UtcNow;
    /// <summary>Browser actions in this section (looking does not count).</summary>
    public int Actions;
}

/// <summary>
/// Opens, closes and splits sections. Every section is its own recording; the
/// engine implements this, the tools call it.
/// </summary>
public interface ISectionControl
{
    LiveSection? Current { get; }

    /// <summary>Starts a section and its recording. An open section is closed first.</summary>
    Task<LiveSection> OpenAsync(string area, string intent, CancellationToken ct);

    /// <summary>Closes the open section (nothing when none is open).</summary>
    Task CloseAsync(AutoLearnSectionOutcome outcome, string? summary, string? learned, string? note, CancellationToken ct);

    /// <summary>The size limit is reached: closes the open section and opens its next part.</summary>
    Task<LiveSection> RolloverAsync(string reason, CancellationToken ct);

    /// <summary>
    /// Runs <paramref name="work"/> with nothing recording: an open section's
    /// part is closed first (as a split) and its next part opened afterwards.
    /// With no section open it just runs. <paramref name="why"/> is the split's note.
    /// </summary>
    Task<T> OutsideRecordingAsync<T>(string why, Func<CancellationToken, Task<T>> work, CancellationToken ct);

    /// <summary>
    /// Something that set the page up without being recorded (a function Mazda
    /// already has). The next recording opened says it started from there.
    /// </summary>
    void NoteSetup(string line);

    /// <summary>Events the open section's recorder has captured so far.</summary>
    int RecordedEvents();
}

/// <summary>When an open section must continue in a new part, so no recording grows large.</summary>
public sealed record SectionLimits(int MaxActions, TimeSpan MaxDuration, int MaxEvents)
{
    public static readonly SectionLimits Default = new(15, TimeSpan.FromMinutes(3), 1_000);

    /// <summary>Null while the section may go on, else why it is split.</summary>
    public string? Exceeded(LiveSection s, int recordedEvents, DateTime now)
    {
        if (Volatile.Read(ref s.Actions) >= MaxActions) return $"{MaxActions} actions";
        if (now - s.StartedAt >= MaxDuration) return $"{(int)MaxDuration.TotalMinutes} minutes";
        if (recordedEvents >= MaxEvents) return $"{MaxEvents} recorded events";
        return null;
    }
}

/// <summary>One agent call in progress, and what the MCP tools need to serve it.</summary>
public sealed class LiveCall
{
    public required Guid CallId { get; init; }
    public required byte[] TokenHash { get; init; }
    /// <summary>Browser actions in this call.</summary>
    public int Actions;
    /// <summary>Tool calls of any kind in this call.</summary>
    public int ToolCalls;
    /// <summary>The snapshot the agent's refs come from.</summary>
    public PageSnapshot? Last { get; set; }
    /// <summary>Set when the agent ends its section (or exploring): the call should end now.</summary>
    public TaskCompletionSource<bool> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>One browser command at a time: refs and snapshots only make sense in order.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public bool IsOver => Finished.Task.IsCompleted;
}

/// <summary>A run in progress in this process.</summary>
public sealed class LiveRun
{
    public required Guid RunId { get; init; }
    public required Guid OwnerId { get; init; }
    public required IReadOnlyList<string> AllowedOrigins { get; init; }
    /// <summary>When exploring ends.</summary>
    public DateTime Deadline { get; set; } = DateTime.MaxValue;
    public CancellationTokenSource Cts { get; } = new();
    public IBrowserDriver? Driver { get; set; }
    /// <summary>The attached tab, for running functions on it.</summary>
    public Mazda.Application.Common.Abstractions.CdpTarget? Target { get; set; }
    /// <summary>The functions Mazda already has elsewhere in the app, which the agent may use.</summary>
    public Mazda.Application.Modules.Workspaces.UsableCatalogue Usable { get; set; } = Mazda.Application.Modules.Workspaces.UsableCatalogue.Empty;
    public ISectionControl? Sections { get; set; }
    public SectionLimits Limits { get; set; } = SectionLimits.Default;
    public ExplorationLedger Ledger { get; } = new();
    /// <summary>The agent said everything worth learning is covered.</summary>
    public string? CoveredReason { get; set; }
    /// <summary>The agent's 5-hour usage (Claude Code or Codex) reached the limit set in Settings.</summary>
    public string? UsageLimitReason { get; set; }
    private LiveCall? _call;
    public LiveCall? Call => Volatile.Read(ref _call);
    internal void SetCall(LiveCall? c) => Volatile.Write(ref _call, c);
}

/// <summary>
/// The auto-learn runs running in this process (one per user at most): the
/// engine registers them, the MCP endpoint looks them up to serve the agent,
/// and Stop cancels them. Singleton.
/// </summary>
public sealed class AutoLearnLive
{
    private readonly ConcurrentDictionary<Guid, LiveRun> _runs = new();

    public LiveRun Begin(Guid runId, Guid ownerId, IReadOnlyList<string> allowedOrigins)
    {
        var run = new LiveRun { RunId = runId, OwnerId = ownerId, AllowedOrigins = allowedOrigins };
        if (_runs.TryRemove(runId, out var old)) { try { old.Cts.Cancel(); } catch (ObjectDisposedException) { } }
        _runs[runId] = run;
        return run;
    }

    public LiveRun? Get(Guid runId) => _runs.TryGetValue(runId, out var r) ? r : null;

    public bool IsLive(Guid runId) => _runs.ContainsKey(runId);

    public void End(Guid runId)
    {
        if (_runs.TryRemove(runId, out var r)) r.Cts.Dispose();
    }

    /// <summary>False when nothing runs here under that id (e.g. the API restarted mid-run).</summary>
    public bool Cancel(Guid runId)
    {
        if (!_runs.TryGetValue(runId, out var r)) return false;
        try { r.Cts.Cancel(); } catch (ObjectDisposedException) { return false; }
        return true;
    }

    /// <summary>API shutdown: stop every run (the boot-time SQL marks what does not finish in time).</summary>
    public void CancelAll()
    {
        foreach (var id in _runs.Keys) Cancel(id);
    }

    /// <summary>Opens an agent call and returns the bearer token its MCP requests must carry.</summary>
    public string BeginCall(LiveRun run, Guid callId)
    {
        var (token, hash) = AgentCallToken.New();
        run.SetCall(new LiveCall { CallId = callId, TokenHash = hash });
        return token;
    }

    /// <summary>Revokes the call's token: later MCP requests are refused.</summary>
    public void EndCall(LiveRun run) => run.SetCall(null);

    /// <summary>The live call the token belongs to, or null.</summary>
    public (LiveRun Run, LiveCall Call)? Authorize(Guid runId, string? bearer)
    {
        if (string.IsNullOrWhiteSpace(bearer) || !_runs.TryGetValue(runId, out var run)) return null;
        var call = run.Call;
        if (call is null) return null;
        return AgentCallToken.Matches(bearer, call.TokenHash) ? (run, call) : null;
    }
}

/// <summary>
/// The bearer token of one agent call: 32 random bytes, kept only as a SHA-256
/// hash and compared in fixed time. Auto-learn and validation calls use it alike.
/// </summary>
public static class AgentCallToken
{
    public static (string Token, byte[] Hash) New()
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (token, Hash(token));
    }

    public static bool Matches(string? bearer, byte[] hash)
        => !string.IsNullOrWhiteSpace(bearer) && CryptographicOperations.FixedTimeEquals(Hash(bearer.Trim()), hash);

    private static byte[] Hash(string s) => SHA256.HashData(Encoding.UTF8.GetBytes(s));
}
