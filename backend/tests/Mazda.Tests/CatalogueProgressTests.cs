using Mazda.Application.Common;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Modules.Signatures;
using Mazda.Domain.Modules.Signatures;
using Mazda.Infrastructure.Llm;
using Xunit;

namespace Mazda.Tests;

/// <summary>The steps the page shows while Mazda builds a signature's functions.</summary>
public class CatalogueProgressTests
{
    private const string State = """{"name":"GetCards","kind":"state","description":"Cards.","body":"async (page) => page.locator('.card').allTextContents()"}""";
    private const string CleanAction = """{"name":"AddCard","kind":"action","description":"Adds a card.","body":"async (page) => { await page.locator('button.add').click(); }"}""";
    private const string WaitingAction = """{"name":"AddCard","kind":"action","description":"Adds a card.","body":"async (page) => { await page.locator('button.add').click(); await page.waitForTimeout(500); }"}""";

    private static Signature Sig()
    {
        var sig = Signature.Create(Guid.NewGuid(), "cards", "recorded", "component");
        sig.ReplaceElements(new[] { SignatureElement.Create("button.add", ElementCategory.Interactive, "button", "Adds a card.", 0) });
        return sig;
    }

    private static (StepProgress Progress, ICatalogueProgress Reporter) Reporting()
    {
        var p = new StepProgress();
        p.Begin("gather", "Gathering what Mazda learned");
        return (p, new CatalogueBuilds.Reporter(p));
    }

    [Fact]
    public async Task A_clean_catalogue_is_written_then_reviewed_with_nothing_to_fix()
    {
        var chat = new PlannerTests.ScriptedChat($$"""{"functions":[{{State}},{{CleanAction}}]}""");
        var (p, reporter) = Reporting();

        await new LlmFunctionCatalogueGenerator(new WorkspaceTests.Gateway(chat)).GenerateAsync(Sig(), progress: reporter);

        var steps = p.Snapshot();
        Assert.Equal(new[] { "gather", "write", "review" }, steps.Select(s => s.Key));
        Assert.Equal("Wrote 2 functions: 1 that reads the page, 1 that acts on it.", steps[1].Detail);
        Assert.Equal("Every function follows the rules.", steps[2].Detail);
        Assert.Equal(1, chat.Calls);
    }

    [Fact]
    public async Task A_function_that_breaks_a_rule_gets_a_fix_step()
    {
        var chat = new PlannerTests.ScriptedChat(
            $$"""{"functions":[{{State}},{{WaitingAction}}]}""",
            $$"""{"functions":[{{CleanAction}}]}""");
        var (p, reporter) = Reporting();

        await new LlmFunctionCatalogueGenerator(new WorkspaceTests.Gateway(chat)).GenerateAsync(Sig(), progress: reporter);

        var steps = p.Snapshot();
        Assert.Equal(new[] { "gather", "write", "review", "fix" }, steps.Select(s => s.Key));
        Assert.StartsWith("1 needs a fix", steps[2].Detail);
        Assert.Equal("Fixing 1 function", steps[3].Text);
        Assert.Equal("All 1 fixed.", steps[3].Detail);
    }

    [Fact]
    public void Builds_are_kept_per_user_and_signature()
    {
        var builds = new CatalogueBuilds();
        var (owner, other, sig) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var p = builds.Start(owner, sig);
        p.Begin("gather", "Gathering what Mazda learned");

        Assert.Single(builds.StepsOf(owner, sig)!);
        Assert.Null(builds.StepsOf(other, sig));
        Assert.Null(builds.StepsOf(owner, Guid.NewGuid()));

        // A new build replaces the last one's steps.
        builds.Start(owner, sig).Begin("gather", "Gathering what Mazda learned", "again");
        Assert.Equal("again", builds.StepsOf(owner, sig)![0].Detail);
    }

    [Fact]
    public void A_build_that_stops_early_is_not_left_running()
    {
        var builds = new CatalogueBuilds();
        var (owner, sig) = (Guid.NewGuid(), Guid.NewGuid());
        var mine = builds.Start(owner, sig);
        mine.Begin("gather", "Gathering what Mazda learned");

        CatalogueBuilds.EndIfOpen(mine);

        var step = Assert.Single(builds.StepsOf(owner, sig)!);
        Assert.True(step.Failed);
        Assert.NotNull(step.EndedAt);
        Assert.Contains("stopped before it finished", step.Detail);
    }

    [Fact]
    public void An_earlier_build_ending_leaves_a_newer_one_running()
    {
        var builds = new CatalogueBuilds();
        var (owner, sig) = (Guid.NewGuid(), Guid.NewGuid());
        var first = builds.Start(owner, sig);
        first.Begin("gather", "Gathering what Mazda learned");
        builds.Start(owner, sig).Begin("gather", "Gathering what Mazda learned", "second");

        CatalogueBuilds.EndIfOpen(first);

        var step = Assert.Single(builds.StepsOf(owner, sig)!);
        Assert.False(step.Failed);
        Assert.Null(step.EndedAt);
        Assert.Equal("second", step.Detail);
    }

    [Fact]
    public void Gathering_says_what_the_functions_are_built_from()
    {
        Assert.Equal("1 part of the page.", GenerateFunctionCatalogueHandler.GatherDetail(Sig(), 0, 0));
        Assert.Equal("1 part of the page, and 2 recordings of how they behave (the newest 2 of 5, to keep it small).",
            GenerateFunctionCatalogueHandler.GatherDetail(Sig(), 5, 2));
    }

    [Fact]
    public async Task Functions_elsewhere_in_the_app_reach_the_generator_and_are_not_written_again()
    {
        var chat = new CapturingChat($$"""{"functions":[{{State}},{{CleanAction}}]}""");
        var elsewhere = new[] { new ExistingFunction("Charts.AddChartCard", "Action", "Adds one chart card.", "name?: string", "Tart › Cards") };

        await new LlmFunctionCatalogueGenerator(new WorkspaceTests.Gateway(chat)).GenerateAsync(Sig(), elsewhere: elsewhere);

        Assert.Contains("Functions Mazda already has elsewhere in this app", chat.User);
        Assert.Contains("- Charts.AddChartCard(name?: string) [action, in Tart › Cards]: Adds one chart card.", chat.User);
        Assert.Contains("FUNCTIONS MAZDA ALREADY HAS", chat.System);

        var plain = new CapturingChat($$"""{"functions":[{{State}},{{CleanAction}}]}""");
        await new LlmFunctionCatalogueGenerator(new WorkspaceTests.Gateway(plain)).GenerateAsync(Sig());
        Assert.DoesNotContain("Functions Mazda already has elsewhere", plain.User);
    }

    [Fact]
    public void The_block_of_functions_elsewhere_keeps_to_its_budget()
    {
        var many = Enumerable.Range(0, 400).Select(i => new ExistingFunction($"Sig{i}.Do{i}", "Action", new string('x', 80), "", "Tart")).ToList();
        var block = LlmFunctionCatalogueGenerator.ElsewhereBlock(many);
        Assert.True(block.Length <= LlmFunctionCatalogueGenerator.ElsewhereBudget + 60);
        Assert.Contains("- Sig0.Do0(", block);
        Assert.Contains("more, farther away in the app", block);
        Assert.Equal("", LlmFunctionCatalogueGenerator.ElsewhereBlock(null));
    }

    [Fact]
    public void Gathering_says_how_many_functions_will_not_be_written_again()
        => Assert.Equal("1 part of the page. 5 functions elsewhere in the app won't be written again.",
            GenerateFunctionCatalogueHandler.GatherDetail(Sig(), 0, 0, 5));

    /// <summary>Answers once and keeps what it was asked.</summary>
    private sealed class CapturingChat(string answer) : ILlmChat
    {
        public string System = "", User = "";
        public string Provider => "openai";
        public string Model => "m";
        public Task<LlmCompletion> CompleteChatSafeAsync(IEnumerable<OpenAI.Chat.ChatMessage> messages, OpenAI.Chat.ChatCompletionOptions options, CancellationToken ct = default)
        {
            foreach (var m in messages)
            {
                var text = string.Concat(m.Content.Select(c => c.Text));
                if (m is OpenAI.Chat.SystemChatMessage) System += text; else User += text;
            }
            return Task.FromResult(new LlmCompletion(answer, new LlmUsage(10, 0, 0, 5, 0, "m", null)));
        }
    }
}
