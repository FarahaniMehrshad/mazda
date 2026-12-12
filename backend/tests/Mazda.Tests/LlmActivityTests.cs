using Mazda.Application.Common.Usage;
using Mazda.Domain.Modules.Usage;
using Mazda.Infrastructure.Llm;
using OpenAI.Chat;
using Xunit;

namespace Mazda.Tests;

/// <summary>The calls waiting for the AI, which every page shows so a long wait does not look like a hang.</summary>
public class LlmActivityTests
{
    [Fact]
    public async Task A_call_is_listed_while_it_waits_and_marked_ended_after()
    {
        await Task.Run(async () =>
        {
            var owner = Guid.NewGuid();
            var subject = Guid.NewGuid();
            LlmUsageContext.Begin(owner, LlmUsageKinds.Catalogue, subject, "tart: generate functions");
            var activity = new LlmActivity();
            var answer = new TaskCompletionSource<LlmCompletion>();
            var chat = new MeteredChat(new WaitingChat(answer.Task), "generate catalogue", LlmPricing.Defaults,
                new NullRecorder(), activity, timeoutSeconds: 600);

            var call = chat.CompleteChatSafeAsync(new List<ChatMessage> { new UserChatMessage("hi") }, new ChatCompletionOptions());

            var waiting = Assert.Single(activity.For(owner));
            Assert.Null(waiting.EndedAt);
            Assert.Equal(("generate catalogue", LlmUsageKinds.Catalogue, subject, 600),
                (waiting.Purpose, waiting.Kind, waiting.SubjectId, waiting.TimeoutSeconds));
            Assert.Equal(("codex", "gpt"), (waiting.Provider, waiting.Model));
            Assert.Empty(activity.For(Guid.NewGuid()));   // nobody else sees it

            answer.SetResult(new LlmCompletion("{}", new LlmUsage(10, 0, 0, 7, 0, "gpt", null)));
            await call;

            var ended = Assert.Single(activity.For(owner));
            Assert.NotNull(ended.EndedAt);
            Assert.Equal((true, 7L), (ended.Ok, ended.OutputTokens));
        });
    }

    [Fact]
    public async Task A_failed_call_ends_too()
    {
        await Task.Run(async () =>
        {
            var owner = Guid.NewGuid();
            LlmUsageContext.Begin(owner, LlmUsageKinds.Run);
            var activity = new LlmActivity();
            var chat = new MeteredChat(new WaitingChat(Task.FromException<LlmCompletion>(new LlmException("at capacity"))),
                "plan", LlmPricing.Defaults, new NullRecorder(), activity);

            await Assert.ThrowsAsync<LlmException>(() =>
                chat.CompleteChatSafeAsync(new List<ChatMessage> { new UserChatMessage("hi") }, new ChatCompletionOptions()));

            var ended = Assert.Single(activity.For(owner));
            Assert.NotNull(ended.EndedAt);
            Assert.False(ended.Ok);
        });
    }

    [Fact]
    public void Waiting_calls_come_first()
    {
        Task.Run(() =>
        {
            var owner = Guid.NewGuid();
            LlmUsageContext.Begin(owner, LlmUsageKinds.RecordingAnalysis);
            var activity = new LlmActivity();
            using (var done = activity.Start("analyze recording", "codex", "", 0)) done.Succeeded(1);
            using var open = activity.Start("generate catalogue", "codex", "", 0);

            var list = activity.For(owner);
            Assert.Equal(new[] { "generate catalogue", "analyze recording" }, list.Select(c => c.Purpose));
        }).Wait();
    }

    private sealed class NullRecorder : ILlmUsageRecorder
    {
        public Task RecordAsync(LlmCall call, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class WaitingChat(Task<LlmCompletion> answer) : ILlmChat
    {
        public string Provider => "codex";
        public string Model => "gpt";
        public Task<LlmCompletion> CompleteChatSafeAsync(IEnumerable<ChatMessage> messages, ChatCompletionOptions options, CancellationToken ct = default)
            => answer;
    }
}
