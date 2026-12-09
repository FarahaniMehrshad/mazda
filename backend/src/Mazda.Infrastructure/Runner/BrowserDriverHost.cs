using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Modules.AutoLearn;

namespace Mazda.Infrastructure.Runner;

/// <summary>
/// Starts the "learn automatically" driver (<see cref="DriverScriptBuilder"/>)
/// through <see cref="IScriptRunner"/>, and talks to it: each command is a
/// file in the driver's command folder, each answer one stdout line.
/// </summary>
public sealed class BrowserDriverHost(IScriptRunner runner, ILogger<BrowserDriverHost> log) : IBrowserDriverHost
{
    public static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(45);

    public async Task<IBrowserDriver> StartAsync(Guid id, CdpTarget target, IReadOnlyList<string> allowedOrigins, CancellationToken ct = default)
    {
        var driver = new BrowserDriver(id, runner, log);
        try
        {
            await driver.StartAsync(target, allowedOrigins, ct);
            return driver;
        }
        catch
        {
            await driver.DisposeAsync();
            throw;
        }
    }
}

internal sealed class BrowserDriver : IBrowserDriver
{
    /// <summary>One command (an action plus its settle and snapshot) may take this long.</summary>
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan GracefulStop = TimeSpan.FromSeconds(5);

    private readonly Guid _id;
    private readonly IScriptRunner _runner;
    private readonly ILogger _log;
    private readonly string _cmdDir;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<DriverResult>> _pending = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<string> _tail = new();
    private Task<RunnerCompletion>? _run;
    private int _next;
    private volatile bool _ended;

    public BrowserDriver(Guid id, IScriptRunner runner, ILogger log)
    {
        _id = id;
        _runner = runner;
        _log = log;
        _cmdDir = Path.Combine(Path.GetTempPath(), "mazda-driver", id.ToString("N"));
    }

    public bool IsAlive => _run is { IsCompleted: false } && !_ended;

    public async Task StartAsync(CdpTarget target, IReadOnlyList<string> allowedOrigins, CancellationToken ct)
    {
        Directory.CreateDirectory(_cmdDir);
        foreach (var f in Directory.EnumerateFiles(_cmdDir)) { try { File.Delete(f); } catch { } }
        var script = DriverScriptBuilder.Build(target, allowedOrigins);
        _run = _runner.RunAsync(_id, script, new ScriptRunOptions(
            OnLine: OnLine,
            StreamToRegistry: false,
            CaptureFullLog: false,
            GracefulStopTimeout: GracefulStop,
            PlaywrightConfigOverride: RecorderScriptBuilder.PlaywrightConfig,
            ExtraEnv: new Dictionary<string, string> { [DriverScriptBuilder.CmdDirEnv] = _cmdDir }), _stop.Token);
        _ = _run.ContinueWith(_ => OnExit(), TaskScheduler.Default);

        var ready = await _ready.Task.WaitAsync(BrowserDriverHost.ReadyTimeout, ct)
            .ContinueWith(t => t.IsCompletedSuccessfully && t.Result, TaskScheduler.Default);
        ct.ThrowIfCancellationRequested();
        if (!ready) throw new InvalidOperationException(Reason("The driver did not attach to the tab."));
    }

    public async Task<DriverResult> SendAsync(DriverCommand command, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!IsAlive) return DriverResult.Fail(Reason("The connection to the browser tab is closed."));
            var n = ++_next;
            var tcs = new TaskCompletionSource<DriverResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[n] = tcs;
            try
            {
                var json = JsonSerializer.Serialize(ToJson(command));
                var file = Path.Combine(_cmdDir, $"cmd-{n}.json");
                var tmp = file + ".tmp";
                await File.WriteAllTextAsync(tmp, json, ct);
                File.Move(tmp, file, overwrite: true);   // the driver never sees half a command
                try { return await tcs.Task.WaitAsync(CommandTimeout, ct); }
                catch (TimeoutException)
                {
                    // Out of step now: the next answer would be this one's. Start over.
                    await DisposeAsync();
                    return DriverResult.Fail("The browser did not answer in time; the driver was stopped.");
                }
            }
            finally { _pending.TryRemove(n, out _); }
        }
        finally { _gate.Release(); }
    }

    internal static JsonObject ToJson(DriverCommand c)
    {
        var o = new JsonObject { ["op"] = c.Op };
        if (c.Ref is not null) o["ref"] = c.Ref;
        if (c.Text is not null) o["text"] = c.Text;
        if (c.Submit) o["submit"] = true;
        if (c.Key is not null) o["key"] = c.Key;
        if (c.Option is not null) o["option"] = c.Option;
        if (c.Direction is not null) o["direction"] = c.Direction;
        if (c.Url is not null) o["url"] = c.Url;
        if (c.Ms is not null) o["ms"] = c.Ms;
        if (c.To is not null) o["to"] = c.To;
        if (c.ToText is not null) o["toText"] = c.ToText;
        return o;
    }

    /// <summary>One answer line from the driver; null when it is not one. <c>Shot</c> is the screenshot file it wrote, if any.</summary>
    internal static (int N, DriverResult Result, string? Shot)? ParseAnswer(JsonObject o)
    {
        if (o["n"] is not JsonValue nv || !nv.TryGetValue<int>(out var n)) return null;
        var ok = o["ok"] is JsonValue okv && okv.TryGetValue<bool>(out var b) && b;
        var snapshot = PageSnapshot.Parse(o["snapshot"]);
        var note = o["note"]?.GetValueKind() == JsonValueKind.String ? o["note"]!.GetValue<string>() : null;
        var error = o["error"]?.GetValueKind() == JsonValueKind.String ? o["error"]!.GetValue<string>() : null;
        var shot = o["shot"]?.GetValueKind() == JsonValueKind.String ? o["shot"]!.GetValue<string>() : null;
        static int? Ms(JsonNode? v) => v is JsonValue jv && jv.TryGetValue<double>(out var d) ? (int)d : null;
        static string? Str(JsonNode? v) => v?.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
        DrawnChange? drawn = null;
        if (o["drawn"] is JsonObject d && d["areas"] is JsonArray areas && areas.Count > 0)
            drawn = new DrawnChange(
                areas.OfType<JsonObject>().Select(a => new DrawnArea(
                    Str(a["label"]) is { Length: > 0 } l ? l : null,
                    a["on"] is JsonValue on && on.TryGetValue<bool>(out var onScreen) && onScreen)).ToList(),
                Str(d["why"]));
        return (n, new DriverResult(ok, snapshot, string.IsNullOrWhiteSpace(note) ? null : note,
            ok ? null : (string.IsNullOrWhiteSpace(error) ? "The action failed." : error),
            ActMs: Ms(o["ms"]?["act"]), LookMs: Ms(o["ms"]?["look"]),
            Settle: Str(o["ms"]?["settle"]), Drawn: drawn), shot);
    }

    /// <summary>
    /// Reads and deletes a screenshot the driver wrote; only files in this
    /// driver's own command folder. A picture that came with an action (it has
    /// a snapshot) is extra: losing it leaves the action's result as it was.
    /// </summary>
    private DriverResult WithShot(DriverResult result, string? shot)
    {
        if (shot is null) return result;
        var extra = result.Snapshot is not null;
        try
        {
            var full = Path.GetFullPath(shot);
            if (!full.StartsWith(Path.GetFullPath(_cmdDir) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return extra ? result : DriverResult.Fail("The screenshot was not where Mazda expected it.");
            var bytes = File.ReadAllBytes(full);
            try { File.Delete(full); } catch { }
            return result with { Image = bytes };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return extra ? result : DriverResult.Fail("The screenshot could not be read: " + ex.Message);
        }
    }

    private void OnLine(string line)
    {
        var idx = line.IndexOf(DriverScriptBuilder.LinePrefix, StringComparison.Ordinal);
        if (idx < 0)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (_tail)
            {
                _tail.Enqueue(line.Length > 400 ? line[..400] : line);
                while (_tail.Count > 20) _tail.Dequeue();
            }
            return;
        }
        JsonObject? o;
        try { o = JsonNode.Parse(line[(idx + DriverScriptBuilder.LinePrefix.Length)..]) as JsonObject; }
        catch (JsonException) { return; }
        if (o is null) return;
        if (o["ready"] is not null) { _ready.TrySetResult(true); return; }
        if (o["end"] is not null) { _ended = true; FailPending("The browser tab was closed."); return; }
        if (ParseAnswer(o) is { } answer && _pending.TryGetValue(answer.N, out var tcs)) tcs.TrySetResult(WithShot(answer.Result, answer.Shot));
    }

    private void OnExit()
    {
        _ended = true;
        _ready.TrySetResult(false);
        FailPending(Reason("The driver stopped."));
        try { Directory.Delete(_cmdDir, recursive: true); } catch { }
    }

    private void FailPending(string why)
    {
        foreach (var p in _pending.Values) p.TrySetResult(DriverResult.Fail(why));
    }

    /// <summary>The message plus the last error-looking line the process printed, if any.</summary>
    private string Reason(string message)
    {
        string? last;
        lock (_tail) last = _tail.LastOrDefault(l => l.Contains("Error", StringComparison.Ordinal));
        return last is null ? message : $"{message} {last.Trim()}";
    }

    public async ValueTask DisposeAsync()
    {
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        if (_run is not null)
        {
            try { await _run.WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
            catch (Exception ex) { _log.LogWarning(ex, "Driver {Id} ended with an error", _id); }
        }
        _ended = true;
    }
}
