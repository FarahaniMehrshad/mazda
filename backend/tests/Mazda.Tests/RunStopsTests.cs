using Mazda.Application.Common.Abstractions;
using Mazda.Application.Common.Tracing;
using Mazda.Application.Modules.Generations;
using Mazda.Application.Modules.Workspaces;
using Mazda.Domain.Modules.Generations;
using Mazda.Domain.Modules.Identity;
using Mazda.Domain.Modules.Signatures;
using Xunit;
using Fake = Mazda.Tests.ValidationTests.Fake;

namespace Mazda.Tests;

/// <summary>Stopping a run from the Run page: its planning, or its execution in the browser.</summary>
public class RunStopsTests
{
    [Fact]
    public async Task Stopping_a_plan_mid_answer_marks_it_stopped_not_failed()
    {
        var owner = Guid.NewGuid();
        var sig = Signature.Create(owner, "Tart", "recorded", "component");
        sig.AddFunction(SignatureFunction.Create("AddCard", FunctionKind.Action, "Adds a card.", "{}", "{}", "await page.click('x');", 0));
        Generation? saved = null;
        var asked = new TaskCompletionSource();
        var stops = new RunStops();

        var sigs = Fake.Of<ISignatureRepository>((m, a) => Task.FromResult<Signature?>(sig));
        var workspaces = Fake.Of<IWorkspaceRepository>((m, a) => throw new NotSupportedException(m.Name));
        var effective = Fake.Of<IEffectiveSignatureResolver>((m, a) => Task.FromResult<IReadOnlyList<Signature>?>(null));
        var handler = new PlanRunHandler(
            sigs,
            workspaces,
            Fake.Of<IGenerationRepository>((m, a) => { saved = (Generation)a![0]!; return Task.CompletedTask; }),
            new RunScopeLoader(sigs, effective, new WorkspaceScopeResolver(workspaces, sigs, effective)),
            Fake.Of<IStateGatherer>((m, a) => Task.FromResult(new GatheredState("Tart@1", DateTime.UtcNow, "{}"))),
            Fake.Of<IPlanGenerator>((m, a) =>
            {
                // The AI is "thinking" until the call is cancelled.
                asked.TrySetResult();
                var ct = (CancellationToken)a![^1]!;
                return Task.Delay(Timeout.Infinite, ct).ContinueWith<PlanGenerationResult>(
                    _ => throw new OperationCanceledException(ct), TaskScheduler.Default);
            }),
            Fake.Of<IScopeSelector>((m, a) => throw new NotSupportedException(m.Name)),
            Fake.Of<IUserSettingsRepository>((m, a) => Task.FromResult(UserSettings.CreateDefault(owner))),
            Fake.Of<ICdpClient>((m, a) => throw new NotSupportedException(m.Name)),
            Fake.Of<ITraceStore>((m, a) => Task.CompletedTask),
            Fake.Of<ICurrentUser>((m, a) => m.Name == "get_UserId" ? owner : null),
            Fake.Of<IUnitOfWork>((m, a) => Task.FromResult(1)),
            stops);

        var planning = handler.Handle(new PlanRunCommand(sig.Id, "add a bar chart"), CancellationToken.None);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(stops.StopPlan(Guid.NewGuid(), sig.Id));   // someone else's planning: no
        Assert.True(stops.StopPlan(owner, sig.Id));
        var result = await planning.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.IsSuccess);
        Assert.Equal("Stopped", result.Value.Status.ToString());
        Assert.Equal(GenerationStatus.Stopped, saved!.Status);
        Assert.Contains("stopped", saved.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(stops.StopPlan(owner, sig.Id));            // it is over: nothing left to stop
    }

    [Fact]
    public void A_stop_cancels_the_token_and_says_it_was_the_author()
    {
        var stops = new RunStops();
        var run = Guid.NewGuid();
        Assert.False(stops.StopExecution(run));

        using var s = stops.BeginExecution(run);
        Assert.True(stops.IsExecuting(run));
        Assert.True(stops.StopExecution(run));
        Assert.True(s.Token.IsCancellationRequested);
        Assert.True(s.Stopped);
    }

    [Fact]
    public void A_lost_request_cancels_but_is_not_a_stop()
    {
        var stops = new RunStops();
        using var request = new CancellationTokenSource();
        using var s = stops.BeginPlan(Guid.NewGuid(), Guid.NewGuid(), request.Token);

        request.Cancel();

        Assert.True(s.Token.IsCancellationRequested);
        Assert.False(s.Stopped);
    }

    [Fact]
    public void An_ended_run_cannot_be_stopped_and_an_older_one_does_not_unregister_a_newer()
    {
        var stops = new RunStops();
        var owner = Guid.NewGuid();
        var sig = Guid.NewGuid();
        var run = Guid.NewGuid();

        var older = stops.BeginPlan(owner, sig);
        using var newer = stops.BeginPlan(owner, sig);
        older.Dispose();
        Assert.True(stops.StopPlan(owner, sig));
        Assert.True(newer.Stopped);

        var exec = stops.BeginExecution(run);
        exec.Dispose();
        Assert.False(stops.IsExecuting(run));
        Assert.False(stops.StopExecution(run));
    }
}
