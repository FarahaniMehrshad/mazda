using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mazda.Application.Common.Usage;
using Mazda.Application.Modules.AutoLearn;
using Mazda.Application.Modules.Settings;
using Mazda.Domain.Common;
using Mazda.Domain.Modules.Settings;
using Mazda.Domain.Modules.Usage;

namespace Mazda.Infrastructure.Llm;

/// <summary>
/// "Learn automatically": the CLI chosen in Settings (Claude Code or Codex),
/// through the host bridge's agent route, does one task with only Mazda's
/// browser tools (the run's MCP endpoint). The bridge streams what the agent
/// does as NDJSON; the final line carries its usage, which goes in the ledger
/// like any other call.
/// </summary>
public sealed class CliBridgeAgent(
    IHttpClientFactory http,
    ILlmSettingsStore settings,
    ILlmUsageRecorder recorder,
    SubscriptionUsageMonitor usageMonitor) : IBrowserAgent
{
    /// <summary>The bridge drives a browser with Claude Code.</summary>
    public const string Capability = "agent";
    /// <summary>The bridge applies Claude Code's <c>effort</c> and reports its 5-hour usage.</summary>
    public const string UsageCapability = "agent-usage";
    /// <summary>The bridge runs Codex (completions and agent turns, with effort and 5-hour usage).</summary>
    public const string CodexCapability = "codex";
    public const string Purpose = "drive the browser";

    private const string StartBridge = "Start it on your computer: node tools/claude-bridge/bridge.mjs";
    private const string RestartBridge = "Restart it from this version: node tools/claude-bridge/bridge.mjs";

    public async Task<string?> UnavailableReasonAsync(CancellationToken ct = default)
    {
        var s = await settings.GetAsync(ct);
        if (!s.IsCli)
            return "Learning automatically needs the Claude Code or Codex provider: that CLI does the tasks in your tab. " +
                   "Switch the provider in Settings (proposing tasks works with any provider).";
        var cli = LlmProviders.DisplayName(s.Provider);
        if (string.IsNullOrWhiteSpace(s.ClaudeBridgeToken))
            return "CLAUDE_BRIDGE_TOKEN is not set for the API. Add it to .env (the bridge reads the same file) and restart the API.";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var health = new HttpRequestMessage(HttpMethod.Get, s.ClaudeBridgeUrl.TrimEnd('/') + "/health");
            health.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.ClaudeBridgeToken);
            using var res = await http.CreateClient(ClaudeBridgeChat.HttpClientName).SendAsync(health, timeout.Token);
            if (res.StatusCode == HttpStatusCode.Unauthorized)
                return "The bridge rejected Mazda's token. CLAUDE_BRIDGE_TOKEN in .env must be the same for the bridge and the API.";
            var node = JsonNode.Parse(await res.Content.ReadAsStringAsync(timeout.Token));
            var caps = (node?["capabilities"] as JsonArray)?.Select(c => c?.ToString()).ToList() ?? [];
            var clis = (node?["clis"] as JsonArray)?.Select(c => c?.ToString()).ToList();

            if (s.Provider == LlmProviders.Codex)
            {
                if (!caps.Contains(CodexCapability))
                    return clis is null
                        ? $"The bridge on your computer is too old to run Codex. {RestartBridge}"
                        : "The bridge did not find the Codex CLI on your computer. Install Codex and sign in (codex login), " +
                          "or set CODEX_BIN in .env to its full path, then restart the bridge.";
            }
            else
            {
                if (clis is not null && !clis.Contains("claude"))
                    return "The bridge did not find the Claude Code CLI on your computer. Install it, or set CLAUDE_BIN in .env to its full path, then restart the bridge.";
                if (!caps.Contains(Capability))
                    return $"The bridge on your computer is too old to drive a browser. {RestartBridge}";
                if ((s.AgentEffort.Length > 0 || s.AgentStopAtFiveHourPercent > 0) && !caps.Contains(UsageCapability))
                    return $"The bridge on your computer is too old for the effort level or the 5-hour usage limit set in Settings. {RestartBridge}";
            }
            if (usageMonitor.StopReason(s.Provider, s.AgentStopAtFiveHourPercent) is { } over)
                return over + " Wait for the reset or raise the limit in Settings.";
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return $"The {cli} bridge is not reachable at {s.ClaudeBridgeUrl}. {StartBridge} ({ExceptionMessage.Describe(ex)})";
        }
    }

    public async Task<int?> ParallelCallsAsync(CancellationToken ct = default)
    {
        try
        {
            var s = await settings.GetAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var health = new HttpRequestMessage(HttpMethod.Get, s.ClaudeBridgeUrl.TrimEnd('/') + "/health");
            health.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.ClaudeBridgeToken);
            using var res = await http.CreateClient(ClaudeBridgeChat.HttpClientName).SendAsync(health, timeout.Token);
            if (!res.IsSuccessStatusCode) return null;
            var node = JsonNode.Parse(await res.Content.ReadAsStringAsync(timeout.Token));
            // An older bridge does not report it.
            return node?["maxParallel"] is JsonValue v && v.TryGetValue<int>(out var n) && n > 0 ? n : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    public async Task<AgentOutcome> RunTaskAsync(AgentTaskSpec spec, Action<AgentEvent> onEvent, CancellationToken ct = default)
    {
        var s = await settings.GetAsync(ct);
        var provider = s.Provider;
        var cli = LlmProviders.DisplayName(provider);
        var model = s.AgentModel;
        var start = Stopwatch.StartNew();
        var request = new
        {
            model,
            effort = s.AgentEffort.Length > 0 ? s.AgentEffort : null,
            system = spec.SystemPrompt,
            prompt = spec.Prompt,
            runId = spec.RunId.ToString(),
            mcpToken = spec.McpToken,
            maxTurns = spec.MaxTurns,
            timeoutSec = spec.TimeoutSec,
        };
        var route = provider == LlmProviders.Codex ? "/v1/codex/agent" : "/v1/agent";
        using var msg = new HttpRequestMessage(HttpMethod.Post, s.ClaudeBridgeUrl.TrimEnd('/') + route)
        {
            Content = JsonContent.Create(request),
        };
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.ClaudeBridgeToken);

        HttpResponseMessage res;
        try
        {
            res = await http.CreateClient(ClaudeBridgeChat.HttpClientName).SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HttpRequestException ex)
        {
            return new AgentOutcome(false, null, null, 0,
                $"The {cli} bridge is not reachable at {s.ClaudeBridgeUrl}. {StartBridge} ({ExceptionMessage.Describe(ex)})");
        }

        using (res)
        {
            if (!res.IsSuccessStatusCode)
            {
                var body = await res.Content.ReadAsStringAsync(ct);
                string? why = null;
                try { why = JsonNode.Parse(body)?["error"]?.ToString(); } catch (JsonException) { }
                return new AgentOutcome(false, null, null, 0, res.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "The bridge rejected Mazda's token. CLAUDE_BRIDGE_TOKEN in .env must be the same for the bridge and the API.",
                    HttpStatusCode.NotFound when provider == LlmProviders.Codex => $"The bridge on your computer is too old to run Codex. {RestartBridge}",
                    _ => $"{cli} ({(int)res.StatusCode}): {why ?? (body.Length > 300 ? body[..300] : body)}",
                });
            }

            var outcome = new AgentStreamState { Provider = provider };
            try
            {
                await using var stream = await res.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(ct) is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    foreach (var e in AgentStream.Read(line, outcome))
                    {
                        if (e.Type == AgentStream.UsageEvent && outcome.FiveHour is { } reading) usageMonitor.Report(reading);
                        onEvent(e);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped by Mazda (finished, out of time, or the run was stopped).
                // Whatever the agent used until now is still in the ledger.
                await RecordAsync(provider, model, outcome, start.ElapsedMilliseconds, "Stopped by Mazda.");
                throw;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                outcome.Error ??= $"The connection to the {cli} bridge broke: " + ExceptionMessage.Describe(ex);
            }

            if (!outcome.GotResult && outcome.Error is null) outcome.Error = $"{cli} ended without a result.";
            await RecordAsync(provider, model, outcome, start.ElapsedMilliseconds, outcome.Ok ? null : outcome.Error);
            return new AgentOutcome(outcome.Ok, outcome.Text, outcome.Usage?.ReportedCostUsd, outcome.Turns, outcome.Ok ? null : outcome.Error);
        }
    }

    private async Task RecordAsync(string provider, string model, AgentStreamState st, long ms, string? error)
    {
        var usage = st.Usage ?? LlmUsage.None;
        var prices = (await settings.GetAsync(CancellationToken.None)).Prices;
        var (cost, source, pricesJson) = LlmCosting.Cost(usage, model, prices);
        var scope = LlmUsageContext.Current;
        await recorder.RecordAsync(new LlmCall(
            scope?.OwnerId, string.IsNullOrEmpty(scope?.Kind) ? LlmUsageKinds.AutoLearn : scope.Kind,
            scope?.SubjectId, scope?.SubjectLabel ?? "", Purpose, null,
            provider, model, usage.ResolvedModel,
            usage.InputTokens, usage.CacheReadTokens, usage.CacheWriteTokens, usage.OutputTokens, usage.ReasoningTokens,
            cost, source, pricesJson, ms, error is null, error ?? ""), CancellationToken.None);
    }
}

/// <summary>What the bridge's stream said so far.</summary>
public sealed class AgentStreamState
{
    /// <summary>The CLI the stream comes from (<see cref="LlmProviders"/>).</summary>
    public string Provider { get; init; } = LlmProviders.ClaudeCode;
    public bool GotResult { get; set; }
    public bool Ok { get; set; }
    public string? Text { get; set; }
    public string? Error { get; set; }
    public int Turns { get; set; }
    public LlmUsage? Usage { get; set; }
    /// <summary>The CLI's latest 5-hour usage report in this stream.</summary>
    public SubscriptionUsageReading? FiveHour { get; set; }
}

/// <summary>
/// The bridge's agent stream, one JSON object per line, the same for both CLIs:
/// <c>{type:"text",text}</c>, <c>{type:"tool_use",name,input}</c>,
/// <c>{type:"tool_result",text,isError}</c>, <c>{type:"error",error}</c>,
/// <c>{type:"rate_limit",fiveHour:{utilization,resetsAt}}</c> (utilization 0–1, resetsAt in Unix seconds), and last
/// <c>{type:"result",ok,isError,subtype,text,turns,usage}</c> (usage as in <c>/v1/complete</c>).
/// </summary>
public static class AgentStream
{
    public const string ToolPrefix = "mcp__mazda__";
    /// <summary>The event type for a 5-hour usage report; the reading is in <see cref="AgentStreamState.FiveHour"/>.</summary>
    public const string UsageEvent = AutoLearnEngine.AgentUsageEvent;

    public static IEnumerable<AgentEvent> Read(string line, AgentStreamState st)
    {
        JsonObject? o;
        try { o = JsonNode.Parse(line) as JsonObject; }
        catch (JsonException) { yield break; }
        if (o is null) yield break;
        switch (Str(o["type"]))
        {
            case "text":
                if (Str(o["text"]) is { Length: > 0 } text) yield return new AgentEvent("text", text, null, false);
                break;
            case "tool_use":
            {
                var name = Str(o["name"]) ?? "?";
                if (name.StartsWith(ToolPrefix, StringComparison.Ordinal)) name = name[ToolPrefix.Length..];
                yield return new AgentEvent("tool", o["input"]?.ToJsonString() ?? "{}", name, false);
                break;
            }
            case "tool_result":
                yield return new AgentEvent("tool_result", Str(o["text"]) ?? "", null, Bool(o["isError"]));
                break;
            case "rate_limit":
                if (FiveHourOf(st.Provider, o["fiveHour"] as JsonObject) is { } reading)
                {
                    st.FiveHour = reading;
                    yield return new AgentEvent(UsageEvent, reading.Describe(), null, false);
                }
                break;
            case "error":
                st.Error ??= Str(o["error"]) ?? "The bridge reported an error.";
                yield return new AgentEvent("info", st.Error, null, true);
                break;
            case "result":
            {
                st.GotResult = true;
                var isError = Bool(o["isError"]) || (o["ok"] is not null && !Bool(o["ok"]));
                st.Ok = !isError;
                st.Text = Str(o["text"]);
                st.Turns = o["turns"] is JsonValue tv && tv.TryGetValue<int>(out var t) ? t : 0;
                st.Usage = UsageOf(o["usage"] as JsonObject);
                if (isError)
                {
                    var subtype = Str(o["subtype"]);
                    st.Error ??= subtype == "error_max_turns"
                        ? "The agent used all its turns before finishing."
                        : Str(o["error"]) ?? st.Text ?? $"{LlmProviders.DisplayName(st.Provider)} reported an error.";
                }
                break;
            }
        }
    }

    internal static LlmUsage? UsageOf(JsonObject? u)
    {
        if (u is null) return null;
        long L(string k) => u[k] is JsonValue v && v.TryGetValue<long>(out var x) ? x : 0;
        decimal? cost = u["costUsd"] is JsonValue cv && cv.TryGetValue<decimal>(out var c) ? c : null;
        var models = (u["models"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Select(m => (Id: Str(m["id"]), Out: m["outputTokens"] is JsonValue ov && ov.TryGetValue<long>(out var x) ? x : 0))
            .Where(m => !string.IsNullOrEmpty(m.Id)).OrderByDescending(m => m.Out).Select(m => m.Id!).ToList();
        return new LlmUsage(L("inputTokens"), L("cacheReadTokens"), L("cacheWriteTokens"), L("outputTokens"), L("thinkingTokens"),
            string.Join(" + ", models), cost);
    }

    /// <summary>A 5-hour window as the bridge reports it: utilization 0–1, resetsAt in Unix seconds.</summary>
    internal static SubscriptionUsageReading? FiveHourOf(string provider, JsonObject? w)
    {
        if (w?["utilization"] is not JsonValue uv || !uv.TryGetValue<double>(out var u)) return null;
        long? resets = w["resetsAt"] is JsonValue rv && rv.TryGetValue<long>(out var r) ? r : null;
        return SubscriptionUsageMonitor.FromBridge(provider, u, resets);
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static bool Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}
