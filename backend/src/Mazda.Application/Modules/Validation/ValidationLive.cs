using System.Collections.Concurrent;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Common.Tracing;
using Mazda.Application.Modules.AutoLearn;
using Mazda.Domain.Common;
using Mazda.Domain.Modules.Signatures;
using Mazda.Domain.Modules.Validation;

namespace Mazda.Application.Modules.Validation;

public interface IValidationRepository
{
    Task AddAsync(ValidationRun run, IEnumerable<FunctionValidation> functions, CancellationToken ct = default);
    Task<ValidationRun?> FindAsync(Guid id, Guid ownerId, CancellationToken ct = default);
    Task<IReadOnlyList<ValidationRun>> ListBySignatureAsync(Guid signatureId, Guid ownerId, CancellationToken ct = default);
    /// <summary>The owner's run that is still validating, if any.</summary>
    Task<ValidationRun?> FindLiveForOwnerAsync(Guid ownerId, CancellationToken ct = default);
    Task<IReadOnlyList<FunctionValidation>> ListFunctionsAsync(Guid runId, CancellationToken ct = default);
    Task<IReadOnlyList<FunctionValidation>> ListFunctionsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct = default);
    /// <summary>Every finished result (a verdict was given) of these functions, any run.</summary>
    Task<IReadOnlyList<FunctionValidation>> ListFinishedForFunctionsAsync(IReadOnlyCollection<Guid> functionIds, CancellationToken ct = default);
    Task RemoveAsync(ValidationRun run, CancellationToken ct = default);
}

/// <summary>The verdict the agent gave with <c>report</c>, once Mazda accepted it.</summary>
public sealed record ValidationReport(FunctionVerdict Verdict, string Summary, string? Problem);

/// <summary>
/// One agent call in progress: one function under test, and what the tools
/// track about it. "Passing runs" belong to the current body: a new body starts
/// again from zero.
/// </summary>
public sealed class LiveValidationCall
{
    public required Guid CallId { get; init; }
    public required byte[] TokenHash { get; init; }
    public required Guid FunctionId { get; init; }
    public required string FunctionName { get; init; }
    public required FunctionKind Kind { get; init; }
    /// <summary>The function declares at least one parameter.</summary>
    public required bool TakesArgs { get; init; }
    /// <summary>The body before this call: the one undo goes back to.</summary>
    public required string OriginalBody { get; init; }
    /// <summary>The body saved now.</summary>
    public string CurrentBody { get; set; } = string.Empty;
    public bool Changed => !SameBody(CurrentBody, OriginalBody);
    /// <summary>Runs of the function under test, whatever the body.</summary>
    public int Runs;
    /// <summary>The arguments (normalized JSON) of each passing run of the current body.</summary>
    public List<string> PassingArgs { get; } = new();
    /// <summary>Whether the last run of the current body passed; null before it ran.</summary>
    public bool? LastRunPassed { get; set; }
    public int ToolCalls;
    /// <summary>The snapshot the agent's refs come from.</summary>
    public PageSnapshot? Last { get; set; }
    public ValidationReport? Report { get; set; }
    /// <summary>Why the tab could not be used during this call (lost, page frozen); null while it could.</summary>
    public string? TabProblem { get; set; }
    /// <summary>Set when the agent reported: the call should end now.</summary>
    public TaskCompletionSource<bool> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>One browser command or function run at a time: refs and snapshots only make sense in order.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public bool IsOver => Finished.Task.IsCompleted;
    /// <summary>Cancelled when the turn ends: a tool still running for it (a slow function run) stops then.</summary>
    public CancellationTokenSource TurnCts { get; } = new();

    /// <summary>Ends the turn: no tool acts for it any more, and those in flight are cancelled.</summary>
    public void EndTurn()
    {
        Finished.TrySetResult(false);
        try { TurnCts.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Line-ending and trailing-whitespace differences are not changes.</summary>
    public static bool SameBody(string a, string b) => Normalize(a) == Normalize(b);

    private static string Normalize(string s)
        => string.Join('\n', s.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd())).Trim();
}

/// <summary>A validation run in progress in this process.</summary>
public sealed class LiveValidation
{
    public required Guid RunId { get; init; }
    public required Guid OwnerId { get; init; }
    public required Guid SignatureId { get; init; }
    public required IReadOnlyList<string> AllowedOrigins { get; init; }
    public CancellationTokenSource Cts { get; } = new();
    public IBrowserDriver? Driver { get; set; }

    /// <summary>
    /// A failed reconnect, in words the author can act on. Playwright attaching
    /// over CDP times out when the tab's page answers nothing (its main thread
    /// is stuck), not when Chrome is gone.
    /// </summary>
    public static string ReconnectError(string detail)
        => detail.Contains("connectOverCDP", StringComparison.Ordinal) && detail.Contains("Timeout", StringComparison.Ordinal)
            ? "The app's tab stopped responding: Mazda could not attach to it again (Chrome may show \"Page unresponsive\"). Reload the tab, then validate the functions that were not reached."
            : "Could not reconnect to the browser tab: " + detail;

    /// <summary>Starts a new driver on the run's tab; set by the engine.</summary>
    public Func<CancellationToken, Task<IBrowserDriver>>? StartDriver { get; set; }
    /// <summary>A run gives up after the tab connection was lost this many times.</summary>
    public const int MaxDriverRestarts = 5;
    public int DriverRestarts { get; private set; }
    private readonly SemaphoreSlim _driverGate = new(1, 1);

    /// <summary>
    /// The live driver, started again when the last one died (a command got no
    /// answer, the driver process ended). One stuck command must not end the
    /// whole run. Restarted is true when this call started a new one: the refs
    /// of earlier snapshots are gone then. Null driver with the reason when it
    /// cannot be had.
    /// </summary>
    public async Task<(IBrowserDriver? Driver, bool Restarted, string? Error)> EnsureDriverAsync(CancellationToken ct)
    {
        if (Driver is { IsAlive: true } alive) return (alive, false, null);
        await _driverGate.WaitAsync(ct);
        try
        {
            if (Driver is { IsAlive: true } d) return (d, false, null);
            if (StartDriver is null) return (null, false, "The connection to the browser tab is gone.");
            if (DriverRestarts >= MaxDriverRestarts)
                return (null, false, $"The connection to the browser tab was lost {MaxDriverRestarts + 1} times.");
            if (Driver is { } old)
            {
                Driver = null;
                try { await old.DisposeAsync(); } catch { /* it is dead already */ }
            }
            DriverRestarts++;
            try
            {
                Driver = await StartDriver(ct);
                return (Driver, true, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (null, false, ReconnectError(ExceptionMessage.Describe(ex)));
            }
        }
        finally { _driverGate.Release(); }
    }
    /// <summary>
    /// Brings the app's tab to the front and checks that its page answers. A
    /// page can be busy for a few seconds (a heavy reload) without being stuck,
    /// so a page that does not answer is asked again before it counts as frozen.
    /// </summary>
    public static async Task<DriverResult> FrontAsync(IBrowserDriver driver, CancellationToken ct, int tries = 3, int pauseMs = 2_000)
    {
        var answer = await driver.SendAsync(new DriverCommand("front"), ct);
        for (var i = 1; i < tries && !answer.Ok && driver.IsAlive; i++)
        {
            await Task.Delay(pauseMs, ct);
            answer = await driver.SendAsync(new DriverCommand("front"), ct);
        }
        return answer;
    }

    public CdpTarget? Target { get; set; }
    /// <summary>The run's trace: function runs made from tool calls are added to it.</summary>
    public TraceRecorder? Trace { get; set; }
    /// <summary>The agent's 5-hour usage reached the limit set in Settings.</summary>
    public string? UsageLimitReason { get; set; }
    private LiveValidationCall? _call;
    public LiveValidationCall? Call => Volatile.Read(ref _call);
    internal void SetCall(LiveValidationCall? c) => Volatile.Write(ref _call, c);
}

/// <summary>
/// The validation runs going in this process (one per user at most): the
/// engine registers them, the MCP endpoint looks them up to serve the agent,
/// and Stop cancels them. Singleton.
/// </summary>
public sealed class ValidationLive
{
    private readonly ConcurrentDictionary<Guid, LiveValidation> _runs = new();
    /// <summary>Owners whose start request is between its checks and the run's registration.</summary>
    private readonly ConcurrentDictionary<Guid, byte> _starting = new();

    /// <summary>
    /// Holds the owner's one slot while a start request checks and saves, so two
    /// requests at once cannot both start a run on the same tab. False when the
    /// owner has a run going or another start under way.
    /// </summary>
    public bool TryReserve(Guid ownerId)
    {
        if (IsLiveForOwner(ownerId) || !_starting.TryAdd(ownerId, 0)) return false;
        if (_runs.Values.Any(r => r.OwnerId == ownerId)) { _starting.TryRemove(ownerId, out _); return false; }
        return true;
    }

    public void Unreserve(Guid ownerId) => _starting.TryRemove(ownerId, out _);

    public LiveValidation Begin(Guid runId, Guid ownerId, Guid signatureId, IReadOnlyList<string> allowedOrigins)
    {
        var run = new LiveValidation { RunId = runId, OwnerId = ownerId, SignatureId = signatureId, AllowedOrigins = allowedOrigins };
        if (_runs.TryRemove(runId, out var old)) { try { old.Cts.Cancel(); } catch (ObjectDisposedException) { } }
        _runs[runId] = run;
        return run;
    }

    public LiveValidation? Get(Guid runId) => _runs.TryGetValue(runId, out var r) ? r : null;

    public bool IsLive(Guid runId) => _runs.ContainsKey(runId);

    /// <summary>The owner has a validation going in this process, or one starting.</summary>
    public bool IsLiveForOwner(Guid ownerId) => _starting.ContainsKey(ownerId) || _runs.Values.Any(r => r.OwnerId == ownerId);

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

    /// <summary>Opens an agent call for one function and returns the bearer token its MCP requests must carry.</summary>
    public (string Token, LiveValidationCall Call) BeginCall(LiveValidation run, SignatureFunction fn, bool takesArgs, Guid callId)
    {
        var (token, hash) = AgentCallToken.New();
        var call = new LiveValidationCall
        {
            CallId = callId, TokenHash = hash, FunctionId = fn.Id, FunctionName = fn.Name, Kind = fn.Kind,
            TakesArgs = takesArgs, OriginalBody = fn.Body, CurrentBody = fn.Body,
        };
        run.SetCall(call);
        return (token, call);
    }

    /// <summary>Revokes the call's token: later MCP requests are refused.</summary>
    public void EndCall(LiveValidation run) => run.SetCall(null);

    /// <summary>The live call the token belongs to, or null.</summary>
    public (LiveValidation Run, LiveValidationCall Call)? Authorize(Guid runId, string? bearer)
    {
        if (string.IsNullOrWhiteSpace(bearer) || !_runs.TryGetValue(runId, out var run)) return null;
        var call = run.Call;
        if (call is null) return null;
        return AgentCallToken.Matches(bearer, call.TokenHash) ? (run, call) : null;
    }
}
