using Mazda.Application.Common.Usage;
using Mazda.Application.Modules.Settings;
using Mazda.Domain.Modules.Settings;
using Mazda.Infrastructure.Llm;
using Xunit;

namespace Mazda.Tests;

/// <summary>Learning automatically: model, effort and the 5-hour usage stop.</summary>
public class ClaudeAgentSettingsTests
{
    private static readonly LlmEnvironment Env = new(
        Provider: "claude-code", OpenAiBaseUrl: "", OpenAiApiKey: "", OpenAiAnalyzerModel: "", OpenAiGeneratorModel: "",
        ClaudeBridgeUrl: "", ClaudeBridgeToken: "tok", ClaudeAnalyzerModel: "", ClaudeGeneratorModel: "", TimeoutSeconds: 0);

    [Fact]
    public void Agent_model_falls_back_to_the_generator_model()
    {
        var s = LlmSettings.CreateDefault();
        s.Update(LlmProviders.ClaudeCode, "", null, false, "", "", "", "", "sonnet", 0);
        var r = LlmSettingsResolver.Resolve(s, Env);
        Assert.Equal("sonnet", r.ClaudeAgentModel);
        Assert.Equal("", r.ClaudeAgentEffort);
        Assert.Equal(0, r.ClaudeAgentStopAtFiveHourPercent);

        s.SetAgent("haiku", "High", 80);
        r = LlmSettingsResolver.Resolve(s, Env);
        Assert.Equal("haiku", r.ClaudeAgentModel);
        Assert.Equal("high", r.ClaudeAgentEffort);
        Assert.Equal(80, r.ClaudeAgentStopAtFiveHourPercent);
    }

    [Theory]
    [InlineData("turbo", 0)]
    [InlineData("", 101)]
    [InlineData("", -1)]
    public void Agent_settings_reject_unknown_effort_and_bad_percentages(string effort, int percent)
        => Assert.ThrowsAny<ArgumentException>(() => LlmSettings.CreateDefault().SetAgent("", effort, percent));

    [Fact]
    public void Validator_rejects_bad_agent_settings()
    {
        var v = new UpdateLlmSettingsValidator();
        var ok = new UpdateLlmSettingsCommand("claude-code", "", "", false, "", "", "", "", "", 0)
            { ClaudeAgentEffort = "xhigh", ClaudeAgentStopAtFiveHourPercent = 90 };
        Assert.True(v.Validate(ok).IsValid);
        Assert.False(v.Validate(ok with { ClaudeAgentEffort = "huge" }).IsValid);
        Assert.False(v.Validate(ok with { ClaudeAgentStopAtFiveHourPercent = 150 }).IsValid);
    }

    [Fact]
    public void Monitor_stops_only_at_or_over_the_limit_and_forgets_a_reset_window()
    {
        const string claude = LlmProviders.ClaudeCode;
        var m = new SubscriptionUsageMonitor();
        Assert.Null(m.StopReason(claude, 50));               // nothing known yet

        m.Report(new SubscriptionUsageReading(claude, 49.5, DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow));
        Assert.Null(m.StopReason(claude, 50));
        Assert.Null(m.StopReason(claude, 0));                // 0 = never stop

        m.Report(new SubscriptionUsageReading(claude, 50, DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow));
        Assert.Contains("50%", m.StopReason(claude, 50));
        Assert.Null(m.StopReason(LlmProviders.Codex, 50));   // each CLI has its own window

        m.Report(new SubscriptionUsageReading(claude, 95, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow));
        Assert.Null(m.Current(claude));                      // the window has reset since
        Assert.Null(m.StopReason(claude, 50));
    }

    [Fact]
    public void Agent_stream_reads_the_five_hour_usage()
    {
        var st = new AgentStreamState();
        var events = AgentStream.Read("""{"type":"rate_limit","fiveHour":{"utilization":0.42,"resetsAt":4102444800}}""", st).ToList();
        var e = Assert.Single(events);
        Assert.Equal(AgentStream.UsageEvent, e.Type);
        Assert.NotNull(st.FiveHour);
        Assert.Equal(42, st.FiveHour!.FiveHourPercent, 3);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(4102444800), st.FiveHour.ResetsAt);

        Assert.Empty(AgentStream.Read("""{"type":"rate_limit","fiveHour":{}}""", new AgentStreamState()));

        var codex = new AgentStreamState { Provider = LlmProviders.Codex };
        var ce = Assert.Single(AgentStream.Read("""{"type":"rate_limit","fiveHour":{"utilization":0.27,"resetsAt":4102444800}}""", codex));
        Assert.Equal(LlmProviders.Codex, codex.FiveHour!.Provider);
        Assert.StartsWith("Codex's 5-hour usage is at 27%", ce.Text);
    }

    [Fact]
    public void Codex_provider_has_its_own_models_and_agent_settings()
    {
        var s = LlmSettings.CreateDefault();
        s.Update(LlmProviders.Codex, "", null, false, "", "", "", "", "", 0);
        var r = LlmSettingsResolver.Resolve(s, Env);
        Assert.True(r.IsCli);
        Assert.Equal("", r.AnalyzerModel);                   // Codex picks its own default model
        Assert.Equal("", r.AgentModel);

        s.SetCodex("gpt-small", "gpt-big", "", "XHigh", 70);
        s.SetAgent("haiku", "max", 10);                      // Claude's settings don't leak into Codex's
        r = LlmSettingsResolver.Resolve(s, Env);
        Assert.Equal("gpt-small", r.AnalyzerModel);
        Assert.Equal("gpt-big", r.GeneratorModel);
        Assert.Equal("gpt-big", r.AgentModel);               // falls back to the Codex generator model
        Assert.Equal("xhigh", r.AgentEffort);
        Assert.Equal(70, r.AgentStopAtFiveHourPercent);

        Assert.ThrowsAny<ArgumentException>(() => s.SetCodex("", "", "", "max", 0));   // a Claude-only level
        var v = new UpdateLlmSettingsValidator();
        Assert.True(v.Validate(new UpdateLlmSettingsCommand("codex", "", "", false, "", "", "", "", "", 0) { CodexAgentEffort = "minimal" }).IsValid);
        Assert.False(v.Validate(new UpdateLlmSettingsCommand("codex", "", "", false, "", "", "", "", "", 0) { CodexAgentEffort = "max" }).IsValid);
    }
}
