using Mazda.Domain.Common;

namespace Mazda.Domain.Modules.Settings;

/// <summary>Which kind of LLM connection Mazda uses.</summary>
public static class LlmProviders
{
    /// <summary>An OpenAI-compatible HTTP API with an API key (OpenAI, OpenRouter, Ollama, vLLM, …).</summary>
    public const string OpenAi = "openai";

    /// <summary>The Claude Code CLI on the user's computer, reached through the host bridge.</summary>
    public const string ClaudeCode = "claude-code";

    /// <summary>The Codex CLI on the user's computer, reached through the same host bridge.</summary>
    public const string Codex = "codex";

    public static bool IsKnown(string? provider) => provider is OpenAi or ClaudeCode or Codex;

    /// <summary>A coding-agent CLI on the user's computer (subscription login, through the bridge).</summary>
    public static bool IsCli(string? provider) => provider is ClaudeCode or Codex;

    /// <summary>The name people know the provider by.</summary>
    public static string DisplayName(string? provider) => provider switch
    {
        ClaudeCode => "Claude Code",
        Codex => "Codex",
        _ => "API key",
    };
}

/// <summary>Claude Code's <c>--effort</c> levels.</summary>
public static class ClaudeEffortLevels
{
    public static readonly IReadOnlyList<string> All = ["low", "medium", "high", "xhigh", "max"];

    public static bool IsKnown(string? level) => level is not null && All.Contains(level);
}

/// <summary>Codex's <c>model_reasoning_effort</c> levels (a model may support only some of them).</summary>
public static class CodexEffortLevels
{
    public static readonly IReadOnlyList<string> All = ["minimal", "low", "medium", "high", "xhigh"];

    public static bool IsKnown(string? level) => level is not null && All.Contains(level);
}

/// <summary>
/// The language-model connection, chosen in the UI. One row for the whole
/// installation: the LLM services are shared and Mazda runs as a local tool.
///
/// Every field is optional. An empty value means "use what .env says"
/// (<c>LLM_*</c>, <c>CLAUDE_BRIDGE_*</c>), so an installation that never
/// opens Settings keeps working exactly as before.
/// </summary>
public class LlmSettings : Entity
{
    public const int MaxUrl = 2000;
    public const int MaxModel = 200;
    public const int MaxApiKey = 2000;

    /// <summary><see cref="LlmProviders"/> value, or empty for the .env default.</summary>
    public string Provider { get; private set; } = string.Empty;

    public string OpenAiBaseUrl { get; private set; } = string.Empty;
    public string OpenAiApiKey { get; private set; } = string.Empty;
    public string OpenAiAnalyzerModel { get; private set; } = string.Empty;
    public string OpenAiGeneratorModel { get; private set; } = string.Empty;

    public string ClaudeBridgeUrl { get; private set; } = string.Empty;
    public string ClaudeAnalyzerModel { get; private set; } = string.Empty;
    public string ClaudeGeneratorModel { get; private set; } = string.Empty;

    /// <summary>The model Claude Code explores with when learning automatically; empty for the generator model.</summary>
    public string ClaudeAgentModel { get; private set; } = string.Empty;

    /// <summary><see cref="ClaudeEffortLevels"/> value for learning automatically; empty for Claude Code's default.</summary>
    public string ClaudeAgentEffort { get; private set; } = string.Empty;

    /// <summary>
    /// Learning automatically stops once Claude Code's 5-hour usage reaches
    /// this percentage (1–100); 0 never stops for it.
    /// </summary>
    public int ClaudeAgentStopAtFiveHourPercent { get; private set; }

    /// <summary>Codex models; empty for the model Codex itself defaults to.</summary>
    public string CodexAnalyzerModel { get; private set; } = string.Empty;
    public string CodexGeneratorModel { get; private set; } = string.Empty;

    /// <summary>The model Codex explores with when learning automatically; empty for the Codex generator model.</summary>
    public string CodexAgentModel { get; private set; } = string.Empty;

    /// <summary><see cref="CodexEffortLevels"/> value for learning automatically; empty for Codex's default.</summary>
    public string CodexAgentEffort { get; private set; } = string.Empty;

    /// <summary>Learning automatically with Codex stops once its 5-hour usage reaches this percentage; 0 never stops for it.</summary>
    public int CodexAgentStopAtFiveHourPercent { get; private set; }

    /// <summary>Seconds one LLM call may take; 0 for the .env default.</summary>
    public int TimeoutSeconds { get; private set; }

    /// <summary>
    /// The price list (JSON) used to estimate what API-key calls cost; empty
    /// for the built-in defaults.
    /// </summary>
    public string PricesJson { get; private set; } = string.Empty;

    private LlmSettings() { } // EF

    public static LlmSettings CreateDefault() => new();

    /// <summary>
    /// Replaces every setting. <paramref name="openAiApiKey"/> null keeps the
    /// saved key (the UI never sees it, so it cannot send it back); use
    /// <paramref name="clearApiKey"/> to fall back to the .env key.
    /// </summary>
    public void Update(
        string provider,
        string? openAiBaseUrl, string? openAiApiKey, bool clearApiKey,
        string? openAiAnalyzerModel, string? openAiGeneratorModel,
        string? claudeBridgeUrl, string? claudeAnalyzerModel, string? claudeGeneratorModel,
        int timeoutSeconds)
    {
        if (!string.IsNullOrEmpty(provider) && !LlmProviders.IsKnown(provider))
            throw new ArgumentException($"Unknown provider '{provider}'.", nameof(provider));
        if (timeoutSeconds is < 0 or > 3600)
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds), "Timeout must be between 0 and 3600 seconds.");

        Provider = provider ?? string.Empty;
        OpenAiBaseUrl = Clean(openAiBaseUrl, MaxUrl);
        if (clearApiKey) OpenAiApiKey = string.Empty;
        else if (!string.IsNullOrWhiteSpace(openAiApiKey)) OpenAiApiKey = Clean(openAiApiKey, MaxApiKey);
        OpenAiAnalyzerModel = Clean(openAiAnalyzerModel, MaxModel);
        OpenAiGeneratorModel = Clean(openAiGeneratorModel, MaxModel);
        ClaudeBridgeUrl = Clean(claudeBridgeUrl, MaxUrl);
        ClaudeAnalyzerModel = Clean(claudeAnalyzerModel, MaxModel);
        ClaudeGeneratorModel = Clean(claudeGeneratorModel, MaxModel);
        TimeoutSeconds = timeoutSeconds;
        Touch();
    }

    /// <summary>
    /// How Claude Code runs when learning automatically. Empty model, empty
    /// effort each mean the default; a stop percentage of 0 means no stop.
    /// </summary>
    public void SetAgent(string? model, string? effort, int stopAtFiveHourPercent)
    {
        var e = effort?.Trim().ToLowerInvariant() ?? string.Empty;
        if (e.Length > 0 && !ClaudeEffortLevels.IsKnown(e))
            throw new ArgumentException($"Unknown effort level '{effort}'.", nameof(effort));
        if (stopAtFiveHourPercent is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(stopAtFiveHourPercent), "The stop percentage must be between 0 and 100.");

        ClaudeAgentModel = Clean(model, MaxModel);
        ClaudeAgentEffort = e;
        ClaudeAgentStopAtFiveHourPercent = stopAtFiveHourPercent;
        Touch();
    }

    /// <summary>
    /// The Codex provider's models, and how Codex runs when learning
    /// automatically. Empty values mean the default; a stop percentage of 0
    /// means no stop.
    /// </summary>
    public void SetCodex(string? analyzerModel, string? generatorModel,
        string? agentModel, string? agentEffort, int agentStopAtFiveHourPercent)
    {
        var e = agentEffort?.Trim().ToLowerInvariant() ?? string.Empty;
        if (e.Length > 0 && !CodexEffortLevels.IsKnown(e))
            throw new ArgumentException($"Unknown Codex effort level '{agentEffort}'.", nameof(agentEffort));
        if (agentStopAtFiveHourPercent is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(agentStopAtFiveHourPercent), "The stop percentage must be between 0 and 100.");

        CodexAnalyzerModel = Clean(analyzerModel, MaxModel);
        CodexGeneratorModel = Clean(generatorModel, MaxModel);
        CodexAgentModel = Clean(agentModel, MaxModel);
        CodexAgentEffort = e;
        CodexAgentStopAtFiveHourPercent = agentStopAtFiveHourPercent;
        Touch();
    }

    /// <summary>Replaces the price list; empty goes back to the built-in defaults.</summary>
    public void SetPrices(string? pricesJson)
    {
        PricesJson = pricesJson?.Trim() ?? string.Empty;
        Touch();
    }

    private static string Clean(string? s, int max)
    {
        var t = s?.Trim() ?? string.Empty;
        return t.Length > max ? t[..max] : t;
    }
}
