using Mazda.Application.Common.Abstractions;
using Mazda.Domain.Modules.Generations;
using Mazda.Domain.Modules.Signatures;
using Mazda.Infrastructure.Llm;
using OpenAI.Chat;
using Xunit;

namespace Mazda.Tests;

/// <summary>The runtime planner's output: English reasoning, and a no-steps plan is a decline.</summary>
public class PlannerTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("Add the line chart (index 8), then assign two fields: 1 → 0, 14 → 1.", true)]
    [InlineData("Café naïve: Latin letters with accents are still English text.", true)]
    [InlineData("Assign ناحیه to the axis.", false)]
    [InlineData("گزینهٔ نمودار ترکیبی موجود است.", false)]
    [InlineData("ﻧﻤﻮدار داﯾﺮه‌ای", false)]
    public void English_only_means_every_letter_is_latin(string? text, bool english)
        => Assert.Equal(english, LlmPlanGenerator.IsEnglishOnly(text));

    [Fact]
    public async Task A_reasoning_in_another_language_is_rewritten_in_english()
    {
        var chat = new ScriptedChat(
            """{"reasoning":"گزینهٔ نمودار خطی موجود است.","steps":[{"id":"s1","call":"AddCard","args":{"index":8}}]}""",
            "The line chart option is available.");
        var plan = await new LlmPlanGenerator(new Gateway(chat)).GeneratePlanAsync(RunScope.ForSignature(Sig(), null), State(), "draw a line chart");

        Assert.Equal("The line chart option is available.", plan.Plan.Reasoning);
        Assert.Single(plan.Plan.Steps);
        Assert.Equal(2, chat.Calls);
        // Both calls count toward the run's tokens.
        Assert.Equal(2 * 15, plan.TokensUsed);
    }

    [Fact]
    public async Task An_english_reasoning_costs_no_second_call()
    {
        var chat = new ScriptedChat("""{"reasoning":"Add the line chart.","steps":[{"id":"s1","call":"AddCard","args":{"index":8}}]}""");
        var plan = await new LlmPlanGenerator(new Gateway(chat)).GeneratePlanAsync(RunScope.ForSignature(Sig(), null), State(), "draw a line chart");

        Assert.Equal("Add the line chart.", plan.Plan.Reasoning);
        Assert.Equal(1, chat.Calls);
    }

    [Fact]
    public void A_plan_with_no_steps_is_declined_not_failed()
    {
        var gen = Generation.Create(Guid.NewGuid(), Guid.NewGuid(), "show sales per region");
        var plan = new Plan("The catalogue cannot set a filter value.", []);
        gen.MarkDeclined(plan.NothingToDo!, 120);

        Assert.Equal(GenerationStatus.Declined, gen.Status);
        Assert.Equal("The plan has no steps, so nothing was done. The planner said: The catalogue cannot set a filter value.", gen.FailureReason);
        Assert.Equal(120, gen.TokensUsed);
    }

    private static Signature Sig()
    {
        var sig = Signature.Create(Guid.NewGuid(), "charts", null, null);
        sig.AddFunction(SignatureFunction.Create("AddCard", FunctionKind.Action, "adds a card",
            """{"type":"object","properties":{"index":{"type":"integer"}}}""", "{}", "await page.click('x');", 0));
        return sig;
    }

    private static GatheredState State() => new("charts@0.1.0", DateTime.UtcNow, "{}");

    private sealed class Gateway(ILlmChat chat) : ILlmGateway
    {
        public Task<ILlmChat> ChatAsync(LlmTier tier, string purpose, CancellationToken ct = default) => Task.FromResult(chat);
    }

    /// <summary>Answers with the given texts in order; each answer uses 15 tokens.</summary>
    internal sealed class ScriptedChat(params string[] answers) : ILlmChat
    {
        public int Calls { get; private set; }
        public string Provider => "openai";
        public string Model => "m";
        public Task<LlmCompletion> CompleteChatSafeAsync(IEnumerable<ChatMessage> messages, ChatCompletionOptions options, CancellationToken ct = default)
            => Task.FromResult(new LlmCompletion(answers[Calls++], new LlmUsage(10, 0, 0, 5, 0, "m", null)));
    }
}
