using FluentValidation;
using MediatR;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Common.Usage;
using Mazda.Domain.Common;
using Mazda.Domain.Modules.Settings;

namespace Mazda.Application.Modules.Settings;

// ── What .env says, and what is in effect ────────────────────────────

/// <summary>The LLM settings from the environment (.env), the fallback for every empty saved field.</summary>
public sealed record LlmEnvironment(
    string Provider,
    string OpenAiBaseUrl,
    string OpenAiApiKey,
    string OpenAiAnalyzerModel,
    string OpenAiGeneratorModel,
    string ClaudeBridgeUrl,
    string ClaudeBridgeToken,
    string ClaudeAnalyzerModel,
    string ClaudeGeneratorModel,
    int TimeoutSeconds);

/// <summary>The settings in effect: saved values where given, .env otherwise.</summary>
public sealed record ResolvedLlmSettings(
    string Provider,
    string OpenAiBaseUrl,
    string OpenAiApiKey,
    string OpenAiAnalyzerModel,
    string OpenAiGeneratorModel,
    string ClaudeBridgeUrl,
    string ClaudeBridgeToken,
    string ClaudeAnalyzerModel,
    string ClaudeGeneratorModel,
    int TimeoutSeconds)
{
    /// <summary>The price list for estimating API-key costs (saved, or the built-in defaults).</summary>
    public IReadOnlyList<LlmPrice> Prices { get; init; } = LlmPricing.Defaults;

    /// <summary>The model Claude Code learns automatically with (saved, or the Claude generator model).</summary>
    public string ClaudeAgentModel { get; init; } = string.Empty;
    /// <summary>Claude Code's <c>--effort</c> for learning automatically; empty for its default.</summary>
    public string ClaudeAgentEffort { get; init; } = string.Empty;
    /// <summary>Learning automatically stops at this percentage of Claude Code's 5-hour limit; 0 never stops for it.</summary>
    public int ClaudeAgentStopAtFiveHourPercent { get; init; }

    /// <summary>Codex models; empty lets Codex use its own default model.</summary>
    public string CodexAnalyzerModel { get; init; } = string.Empty;
    public string CodexGeneratorModel { get; init; } = string.Empty;
    /// <summary>The model Codex learns automatically with (saved, or the Codex generator model; empty = Codex's default).</summary>
    public string CodexAgentModel { get; init; } = string.Empty;
    /// <summary>Codex's <c>model_reasoning_effort</c> for learning automatically; empty for its default.</summary>
    public string CodexAgentEffort { get; init; } = string.Empty;
    /// <summary>Learning automatically with Codex stops at this percentage of its 5-hour limit; 0 never stops for it.</summary>
    public int CodexAgentStopAtFiveHourPercent { get; init; }

    public string AnalyzerModel => Provider switch
    {
        LlmProviders.ClaudeCode => ClaudeAnalyzerModel,
        LlmProviders.Codex => CodexAnalyzerModel,
        _ => OpenAiAnalyzerModel,
    };
    public string GeneratorModel => Provider switch
    {
        LlmProviders.ClaudeCode => ClaudeGeneratorModel,
        LlmProviders.Codex => CodexGeneratorModel,
        _ => OpenAiGeneratorModel,
    };

    /// <summary>The provider is a CLI on the user's computer, reached through the bridge.</summary>
    public bool IsCli => LlmProviders.IsCli(Provider);

    /// <summary>Learning automatically, for the provider in effect.</summary>
    public string AgentModel => Provider == LlmProviders.Codex ? CodexAgentModel : ClaudeAgentModel;
    public string AgentEffort => Provider == LlmProviders.Codex ? CodexAgentEffort : ClaudeAgentEffort;
    public int AgentStopAtFiveHourPercent => Provider == LlmProviders.Codex ? CodexAgentStopAtFiveHourPercent : ClaudeAgentStopAtFiveHourPercent;
}

public static class LlmSettingsResolver
{
    public const string DefaultBridgeUrl = "http://host.docker.internal:8787";
    public const string DefaultClaudeAnalyzerModel = "sonnet";
    public const string DefaultClaudeGeneratorModel = "opus";

    public static ResolvedLlmSettings Resolve(LlmSettings? saved, LlmEnvironment env)
    {
        static string Pick(string? saved, string? env, string fallback = "")
            => !string.IsNullOrWhiteSpace(saved) ? saved.Trim()
             : !string.IsNullOrWhiteSpace(env) ? env.Trim()
             : fallback;

        var provider = Pick(saved?.Provider, env.Provider, LlmProviders.OpenAi);
        if (!LlmProviders.IsKnown(provider)) provider = LlmProviders.OpenAi;
        var claudeGenerator = Pick(saved?.ClaudeGeneratorModel, env.ClaudeGeneratorModel, DefaultClaudeGeneratorModel);
        var codexGenerator = Pick(saved?.CodexGeneratorModel, null);
        return new ResolvedLlmSettings(
            Provider: provider,
            OpenAiBaseUrl: Pick(saved?.OpenAiBaseUrl, env.OpenAiBaseUrl, "https://api.openai.com/v1"),
            OpenAiApiKey: Pick(saved?.OpenAiApiKey, env.OpenAiApiKey),
            OpenAiAnalyzerModel: Pick(saved?.OpenAiAnalyzerModel, env.OpenAiAnalyzerModel, "gpt-4o-mini"),
            OpenAiGeneratorModel: Pick(saved?.OpenAiGeneratorModel, env.OpenAiGeneratorModel, "gpt-4o"),
            ClaudeBridgeUrl: Pick(saved?.ClaudeBridgeUrl, env.ClaudeBridgeUrl, DefaultBridgeUrl),
            ClaudeBridgeToken: env.ClaudeBridgeToken?.Trim() ?? string.Empty,
            ClaudeAnalyzerModel: Pick(saved?.ClaudeAnalyzerModel, env.ClaudeAnalyzerModel, DefaultClaudeAnalyzerModel),
            ClaudeGeneratorModel: claudeGenerator,
            TimeoutSeconds: saved is { TimeoutSeconds: > 0 } ? saved.TimeoutSeconds : env.TimeoutSeconds > 0 ? env.TimeoutSeconds : 600)
        {
            Prices = LlmPricing.Parse(saved?.PricesJson) ?? LlmPricing.Defaults,
            ClaudeAgentModel = Pick(saved?.ClaudeAgentModel, null, claudeGenerator),
            ClaudeAgentEffort = saved?.ClaudeAgentEffort ?? string.Empty,
            ClaudeAgentStopAtFiveHourPercent = saved?.ClaudeAgentStopAtFiveHourPercent ?? 0,
            CodexAnalyzerModel = Pick(saved?.CodexAnalyzerModel, null),
            CodexGeneratorModel = codexGenerator,
            CodexAgentModel = Pick(saved?.CodexAgentModel, null, codexGenerator),
            CodexAgentEffort = saved?.CodexAgentEffort ?? string.Empty,
            CodexAgentStopAtFiveHourPercent = saved?.CodexAgentStopAtFiveHourPercent ?? 0,
        };
    }
}

/// <summary>
/// The settings every LLM call uses. Cached; <see cref="Invalidate"/> after
/// saving so the next call picks the change up.
/// </summary>
public interface ILlmSettingsStore
{
    LlmEnvironment Environment { get; }
    Task<ResolvedLlmSettings> GetAsync(CancellationToken ct = default);
    void Invalidate();
}

public sealed record LlmTestResult(bool Ok, string Provider, string Model, string? Reply, long Ms, int Tokens, string? Error);

/// <summary>Sends one tiny prompt through the settings in effect.</summary>
public interface ILlmConnectionTester
{
    Task<LlmTestResult> TestAsync(CancellationToken ct = default);
}

// ── DTOs ─────────────────────────────────────────────────────────────

/// <summary>
/// Saved values (empty = not saved, .env applies) next to the .env values
/// the UI shows as placeholders. API keys and the bridge token never leave
/// the server: only whether one is set.
/// </summary>
public record LlmSettingsDto(
    string Provider,
    string OpenAiBaseUrl,
    bool OpenAiApiKeySaved,
    string OpenAiAnalyzerModel,
    string OpenAiGeneratorModel,
    string ClaudeBridgeUrl,
    string ClaudeAnalyzerModel,
    string ClaudeGeneratorModel,
    int TimeoutSeconds,
    LlmDefaultsDto Defaults,
    LlmEffectiveDto Effective)
{
    /// <summary>The price list in effect.</summary>
    public IReadOnlyList<LlmPrice> Prices { get; init; } = LlmPricing.Defaults;
    /// <summary>False while the built-in defaults apply.</summary>
    public bool PricesCustomized { get; init; }
    public IReadOnlyList<LlmPrice> DefaultPrices { get; init; } = LlmPricing.Defaults;

    /// <summary>Learning automatically: saved model ("" = the Claude generator model).</summary>
    public string ClaudeAgentModel { get; init; } = string.Empty;
    /// <summary>Learning automatically: saved effort ("" = Claude Code's default).</summary>
    public string ClaudeAgentEffort { get; init; } = string.Empty;
    /// <summary>Learning automatically: stop at this percentage of the 5-hour limit (0 = never).</summary>
    public int ClaudeAgentStopAtFiveHourPercent { get; init; }

    /// <summary>Codex: saved models ("" = Codex's own default).</summary>
    public string CodexAnalyzerModel { get; init; } = string.Empty;
    public string CodexGeneratorModel { get; init; } = string.Empty;
    /// <summary>Codex, learning automatically: saved model ("" = the Codex generator model).</summary>
    public string CodexAgentModel { get; init; } = string.Empty;
    /// <summary>Codex, learning automatically: saved effort ("" = Codex's default).</summary>
    public string CodexAgentEffort { get; init; } = string.Empty;
    /// <summary>Codex, learning automatically: stop at this percentage of the 5-hour limit (0 = never).</summary>
    public int CodexAgentStopAtFiveHourPercent { get; init; }
}

public record LlmDefaultsDto(
    string Provider,
    string OpenAiBaseUrl,
    bool OpenAiApiKeySet,
    string OpenAiAnalyzerModel,
    string OpenAiGeneratorModel,
    string ClaudeBridgeUrl,
    bool ClaudeBridgeTokenSet,
    string ClaudeAnalyzerModel,
    string ClaudeGeneratorModel,
    int TimeoutSeconds);

public record LlmEffectiveDto(string Provider, string AnalyzerModel, string GeneratorModel, bool Ready, string? NotReadyReason);

internal static class LlmSettingsMapping
{
    public static LlmSettingsDto ToDto(LlmSettings? s, LlmEnvironment env)
    {
        var d = LlmSettingsResolver.Resolve(null, env);
        var r = LlmSettingsResolver.Resolve(s, env);
        string? notReady = r.IsCli
            ? (string.IsNullOrEmpty(r.ClaudeBridgeToken) ? "CLAUDE_BRIDGE_TOKEN is not set in .env for the API." : null)
            : (string.IsNullOrEmpty(r.OpenAiApiKey) ? "No API key: save one here or set LLM_API_KEY in .env." : null);
        return new LlmSettingsDto(
            Provider: s?.Provider ?? "",
            OpenAiBaseUrl: s?.OpenAiBaseUrl ?? "",
            OpenAiApiKeySaved: !string.IsNullOrEmpty(s?.OpenAiApiKey),
            OpenAiAnalyzerModel: s?.OpenAiAnalyzerModel ?? "",
            OpenAiGeneratorModel: s?.OpenAiGeneratorModel ?? "",
            ClaudeBridgeUrl: s?.ClaudeBridgeUrl ?? "",
            ClaudeAnalyzerModel: s?.ClaudeAnalyzerModel ?? "",
            ClaudeGeneratorModel: s?.ClaudeGeneratorModel ?? "",
            TimeoutSeconds: s?.TimeoutSeconds ?? 0,
            Defaults: new LlmDefaultsDto(
                d.Provider, d.OpenAiBaseUrl, !string.IsNullOrEmpty(d.OpenAiApiKey), d.OpenAiAnalyzerModel, d.OpenAiGeneratorModel,
                d.ClaudeBridgeUrl, !string.IsNullOrEmpty(d.ClaudeBridgeToken), d.ClaudeAnalyzerModel, d.ClaudeGeneratorModel,
                d.TimeoutSeconds),
            Effective: new LlmEffectiveDto(r.Provider, r.AnalyzerModel, r.GeneratorModel, notReady is null, notReady))
        {
            Prices = r.Prices,
            PricesCustomized = LlmPricing.Parse(s?.PricesJson) is not null,
            ClaudeAgentModel = s?.ClaudeAgentModel ?? "",
            ClaudeAgentEffort = s?.ClaudeAgentEffort ?? "",
            ClaudeAgentStopAtFiveHourPercent = s?.ClaudeAgentStopAtFiveHourPercent ?? 0,
            CodexAnalyzerModel = s?.CodexAnalyzerModel ?? "",
            CodexGeneratorModel = s?.CodexGeneratorModel ?? "",
            CodexAgentModel = s?.CodexAgentModel ?? "",
            CodexAgentEffort = s?.CodexAgentEffort ?? "",
            CodexAgentStopAtFiveHourPercent = s?.CodexAgentStopAtFiveHourPercent ?? 0,
        };
    }
}

// ── Get ──────────────────────────────────────────────────────────────

public record GetLlmSettingsQuery : IRequest<Result<LlmSettingsDto>>;

public class GetLlmSettingsHandler(ILlmSettingsRepository repo, ILlmSettingsStore store)
    : IRequestHandler<GetLlmSettingsQuery, Result<LlmSettingsDto>>
{
    public async Task<Result<LlmSettingsDto>> Handle(GetLlmSettingsQuery q, CancellationToken ct)
        => Result.Success(LlmSettingsMapping.ToDto(await repo.GetAsync(ct), store.Environment));
}

// ── Update ───────────────────────────────────────────────────────────

/// <summary>Empty strings fall back to .env. <c>OpenAiApiKey</c> null/empty keeps the saved key.</summary>
public record UpdateLlmSettingsCommand(
    string Provider,
    string? OpenAiBaseUrl,
    string? OpenAiApiKey,
    bool ClearOpenAiApiKey,
    string? OpenAiAnalyzerModel,
    string? OpenAiGeneratorModel,
    string? ClaudeBridgeUrl,
    string? ClaudeAnalyzerModel,
    string? ClaudeGeneratorModel,
    int TimeoutSeconds) : IRequest<Result<LlmSettingsDto>>
{
    /// <summary>The new price list; null keeps the current one.</summary>
    public IReadOnlyList<LlmPrice>? Prices { get; init; }
    /// <summary>Go back to the built-in price list.</summary>
    public bool ResetPrices { get; init; }

    /// <summary>Learning automatically: model ("" = the Claude generator model). Null keeps the saved value.</summary>
    public string? ClaudeAgentModel { get; init; }
    /// <summary>Learning automatically: effort ("" = Claude Code's default). Null keeps the saved value.</summary>
    public string? ClaudeAgentEffort { get; init; }
    /// <summary>Learning automatically: stop at this percentage of the 5-hour limit (0 = never). Null keeps the saved value.</summary>
    public int? ClaudeAgentStopAtFiveHourPercent { get; init; }

    /// <summary>Codex models ("" = Codex's own default). Null keeps the saved value.</summary>
    public string? CodexAnalyzerModel { get; init; }
    public string? CodexGeneratorModel { get; init; }
    /// <summary>Codex, learning automatically: model ("" = the Codex generator model). Null keeps the saved value.</summary>
    public string? CodexAgentModel { get; init; }
    /// <summary>Codex, learning automatically: effort ("" = Codex's default). Null keeps the saved value.</summary>
    public string? CodexAgentEffort { get; init; }
    /// <summary>Codex, learning automatically: stop at this percentage of the 5-hour limit (0 = never). Null keeps the saved value.</summary>
    public int? CodexAgentStopAtFiveHourPercent { get; init; }
}

public class UpdateLlmSettingsValidator : AbstractValidator<UpdateLlmSettingsCommand>
{
    public UpdateLlmSettingsValidator()
    {
        RuleFor(x => x.Provider).Must(p => string.IsNullOrEmpty(p) || LlmProviders.IsKnown(p))
            .WithMessage($"Provider must be '{LlmProviders.OpenAi}', '{LlmProviders.ClaudeCode}' or '{LlmProviders.Codex}'.");
        RuleFor(x => x.OpenAiBaseUrl).Must(BeEmptyOrHttpUrl).WithMessage("The API base URL must be an absolute http(s) URL.");
        RuleFor(x => x.ClaudeBridgeUrl).Must(BeEmptyOrHttpUrl).WithMessage("The bridge URL must be an absolute http(s) URL.");
        RuleFor(x => x.TimeoutSeconds).InclusiveBetween(0, 3600);
        RuleFor(x => x.OpenAiAnalyzerModel).MaximumLength(LlmSettings.MaxModel);
        RuleFor(x => x.OpenAiGeneratorModel).MaximumLength(LlmSettings.MaxModel);
        RuleFor(x => x.ClaudeAnalyzerModel).MaximumLength(LlmSettings.MaxModel);
        RuleFor(x => x.ClaudeGeneratorModel).MaximumLength(LlmSettings.MaxModel);
        RuleFor(x => x.OpenAiApiKey).MaximumLength(LlmSettings.MaxApiKey);
        RuleFor(x => x.ClaudeAgentModel).MaximumLength(LlmSettings.MaxModel);
        RuleFor(x => x.ClaudeAgentEffort)
            .Must(e => string.IsNullOrWhiteSpace(e) || ClaudeEffortLevels.IsKnown(e.Trim().ToLowerInvariant()))
            .WithMessage($"Effort must be one of {string.Join(", ", ClaudeEffortLevels.All)}, or empty for Claude Code's default.");
        RuleFor(x => x.ClaudeAgentStopAtFiveHourPercent)
            .Must(t => t is null or (>= 0 and <= 100))
            .WithMessage("The 5-hour stop percentage must be empty or between 1 and 100.");
        RuleFor(x => x.CodexAnalyzerModel).MaximumLength(LlmSettings.MaxModel);
        RuleFor(x => x.CodexGeneratorModel).MaximumLength(LlmSettings.MaxModel);
        RuleFor(x => x.CodexAgentModel).MaximumLength(LlmSettings.MaxModel);
        RuleFor(x => x.CodexAgentEffort)
            .Must(e => string.IsNullOrWhiteSpace(e) || CodexEffortLevels.IsKnown(e.Trim().ToLowerInvariant()))
            .WithMessage($"Codex effort must be one of {string.Join(", ", CodexEffortLevels.All)}, or empty for Codex's default.");
        RuleFor(x => x.CodexAgentStopAtFiveHourPercent)
            .Must(t => t is null or (>= 0 and <= 100))
            .WithMessage("The Codex 5-hour stop percentage must be empty or between 1 and 100.");
        RuleFor(x => x.Prices).Must(p => p is null || p.Count <= 500).WithMessage("At most 500 prices.");
        RuleForEach(x => x.Prices).ChildRules(p =>
        {
            p.RuleFor(x => x.Model).NotEmpty().WithMessage("Every price needs a model name.").MaximumLength(LlmSettings.MaxModel);
            p.RuleFor(x => x.InputPerM).GreaterThanOrEqualTo(0).LessThan(100_000);
            p.RuleFor(x => x.OutputPerM).GreaterThanOrEqualTo(0).LessThan(100_000);
            p.RuleFor(x => x.CachedInputPerM).GreaterThanOrEqualTo(0).LessThan(100_000).When(x => x.CachedInputPerM is not null);
            p.RuleFor(x => x.CacheWritePerM).GreaterThanOrEqualTo(0).LessThan(100_000).When(x => x.CacheWritePerM is not null);
        });
        RuleFor(x => x.Prices)
            .Must(p => p is null || p.Select(x => x.Model.Trim().ToLowerInvariant()).Distinct().Count() == p.Count)
            .WithMessage("Each model can have only one price.");
    }

    private static bool BeEmptyOrHttpUrl(string? s)
        => string.IsNullOrWhiteSpace(s)
           || (s.Trim().Length <= LlmSettings.MaxUrl
               && Uri.TryCreate(s.Trim(), UriKind.Absolute, out var u)
               && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps));
}

public class UpdateLlmSettingsHandler(ILlmSettingsRepository repo, ILlmSettingsStore store, IUnitOfWork uow)
    : IRequestHandler<UpdateLlmSettingsCommand, Result<LlmSettingsDto>>
{
    public async Task<Result<LlmSettingsDto>> Handle(UpdateLlmSettingsCommand c, CancellationToken ct)
    {
        var s = await repo.GetOrCreateAsync(ct);
        s.Update(c.Provider ?? "", c.OpenAiBaseUrl, c.OpenAiApiKey, c.ClearOpenAiApiKey,
            c.OpenAiAnalyzerModel, c.OpenAiGeneratorModel,
            c.ClaudeBridgeUrl, c.ClaudeAnalyzerModel, c.ClaudeGeneratorModel, c.TimeoutSeconds);
        s.SetAgent(c.ClaudeAgentModel ?? s.ClaudeAgentModel, c.ClaudeAgentEffort ?? s.ClaudeAgentEffort,
            c.ClaudeAgentStopAtFiveHourPercent ?? s.ClaudeAgentStopAtFiveHourPercent);
        s.SetCodex(c.CodexAnalyzerModel ?? s.CodexAnalyzerModel, c.CodexGeneratorModel ?? s.CodexGeneratorModel,
            c.CodexAgentModel ?? s.CodexAgentModel, c.CodexAgentEffort ?? s.CodexAgentEffort,
            c.CodexAgentStopAtFiveHourPercent ?? s.CodexAgentStopAtFiveHourPercent);
        if (c.ResetPrices) s.SetPrices(null);
        else if (c.Prices is not null)
            s.SetPrices(LlmPricing.Serialize(c.Prices.Select(p => p with { Model = p.Model.Trim() }).ToList()));
        await uow.SaveChangesAsync(ct);
        store.Invalidate();
        return Result.Success(LlmSettingsMapping.ToDto(s, store.Environment));
    }
}

// ── Test ─────────────────────────────────────────────────────────────

public record TestLlmConnectionCommand : IRequest<Result<LlmTestResult>>;

public class TestLlmConnectionHandler(ILlmConnectionTester tester)
    : IRequestHandler<TestLlmConnectionCommand, Result<LlmTestResult>>
{
    // A failed test is an answer (shown in the UI), not a failed request.
    public async Task<Result<LlmTestResult>> Handle(TestLlmConnectionCommand c, CancellationToken ct)
        => Result.Success(await tester.TestAsync(ct));
}
