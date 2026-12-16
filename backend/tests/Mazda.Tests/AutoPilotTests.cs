using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Mazda.Application.Common.Abstractions;
using Mazda.Application.Modules.Recordings;
using Mazda.Application.Modules.Signatures;
using Mazda.Domain.Modules.Recordings;
using Mazda.Domain.Modules.Signatures;
using Mazda.Domain.Modules.Validation;
using Xunit;
using Fake = Mazda.Tests.ValidationTests.Fake;

namespace Mazda.Tests;

/// <summary>AutoPilot: the mode, learning from each recording by itself, and each function's last verdict.</summary>
public class AutoPilotTests
{
    private const string Used = "button.add";
    private const string NeverUsed = "button.export";

    private static string Proposal() => JsonSerializer.Serialize(new RecordingAnalysisResult(
        new[]
        {
            new ProposedElement(Used, "interactive", "button", "Adds a card.", "", null, new[] { 0 }),
            new ProposedElement(NeverUsed, "interactive", "button", "Exports.", "", null, Array.Empty<int>(), Untried: true),
        },
        "", "", 10));

    private static RecordingSession Completed(Signature sig, int actions = 3)
    {
        var r = RecordingSession.Start(sig.OwnerId, sig.Id, null, null, "https://app.example.com", "[]", true, false, 9222, "tab");
        r.MarkCompleted("[{\"i\":0}]", 10, actions, false, null);
        return r;
    }

    private sealed record Kit(AutoPilotLearning Learning, List<IEnumerable<SignatureElement>> Replaced);

    /// <summary>A learner over one signature and its recordings, with in-memory repositories.</summary>
    private static Kit Learner(Signature sig, params RecordingSession[] recs) => Learner(sig, null, recs);

    /// <param name="stopWith">Thrown by any other recording-repository call (e.g. a cancellation mid-analysis).</param>
    private static Kit Learner(Signature sig, Exception? stopWith, params RecordingSession[] recs)
    {
        var replaced = new List<IEnumerable<SignatureElement>>();
        var services = new ServiceCollection();
        services.AddScoped(_ => Fake.Of<IRecordingRepository>((m, a) => m.Name switch
        {
            nameof(IRecordingRepository.FindByIdUnscopedAsync) => Task.FromResult(recs.FirstOrDefault(r => r.Id == (Guid)a![0]!)),
            nameof(IRecordingRepository.FindByIdAsync) => Task.FromResult(recs.FirstOrDefault(r => r.Id == (Guid)a![0]! && r.OwnerId == (Guid)a[1]!)),
            _ => throw stopWith ?? new NotSupportedException(m.Name),
        }));
        services.AddScoped(_ => Fake.Of<ISignatureRepository>((m, a) => m.Name switch
        {
            nameof(ISignatureRepository.FindByIdAsync) => Task.FromResult<Signature?>(sig.Id == (Guid)a![0]! ? sig : null),
            nameof(ISignatureRepository.ReplaceElementsAsync) => Replace(replaced, (IEnumerable<SignatureElement>)a![1]!),
            _ => throw new NotSupportedException(m.Name),
        }));
        services.AddScoped(_ => Fake.Of<IUnitOfWork>((m, a) => m.Name switch
        {
            nameof(IUnitOfWork.SaveChangesAsync) => Task.FromResult(0),
            nameof(IUnitOfWork.InTransactionAsync) => ((Func<CancellationToken, Task<int>>)a![0]!)(CancellationToken.None),
            _ => throw new NotSupportedException(m.Name),
        }));
        services.AddScoped(_ => Fake.Of<IRecordingAnalyzer>((m, _) => throw new NotSupportedException("no analysis expected")));
        return new Kit(new AutoPilotLearning(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>()), replaced);
    }

    private static Task Replace(List<IEnumerable<SignatureElement>> into, IEnumerable<SignatureElement> elements)
    {
        into.Add(elements.ToList());
        return Task.CompletedTask;
    }

    private static Signature Sig(string mode)
    {
        var sig = Signature.Create(Guid.NewGuid(), "dashboards", "recorded", "component");
        sig.SetMode(mode);
        return sig;
    }

    // ── The mode ─────────────────────────────────────────────────────

    [Fact]
    public void A_new_signature_is_manual_and_the_mode_is_read_in_any_case()
    {
        var sig = Signature.Create(Guid.NewGuid(), "x", null, null);
        Assert.Equal(SignatureModes.Manual, sig.Mode);
        Assert.False(sig.IsAutoPilot);
        sig.SetMode("autopilot");
        Assert.Equal(SignatureModes.AutoPilot, sig.Mode);
        Assert.True(sig.IsAutoPilot);
        Assert.Throws<ArgumentException>(() => sig.SetMode("expert"));
        Assert.Null(SignatureModes.Parse(null));
        Assert.Equal(SignatureModes.Manual, SignatureModes.Parse(" MANUAL "));
    }

    [Fact]
    public async Task Switching_the_mode_refuses_an_unknown_one()
    {
        var owner = Guid.NewGuid();
        var handler = new SetSignatureModeHandler(
            Fake.Of<ISignatureRepository>((m, _) => throw new NotSupportedException(m.Name)),
            Fake.Of<ICurrentUser>((m, _) => m.Name == "get_UserId" ? owner : throw new NotSupportedException(m.Name)),
            Fake.Of<IUnitOfWork>((m, _) => throw new NotSupportedException(m.Name)),
            new AutoPilotLearning(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>()));
        var result = await handler.Handle(new SetSignatureModeCommand(Guid.NewGuid(), "expert"), CancellationToken.None);
        Assert.True(result.IsFailure);
        Assert.Contains("AutoPilot or Manual", result.Error.Message);
    }

    // ── Learning from a recording by itself ──────────────────────────

    [Fact]
    public async Task An_autopilot_recording_is_applied_with_the_elements_some_recording_used()
    {
        var sig = Sig(SignatureModes.AutoPilot);
        var rec = Completed(sig);
        rec.SetProposal(Proposal());
        var kit = Learner(sig, rec);

        Assert.True(await kit.Learning.LearnAsync(rec.Id, CancellationToken.None));

        Assert.NotNull(rec.AppliedAt);
        Assert.Equal("", rec.LearnError);
        var applied = Assert.Single(kit.Replaced).Select(e => e.ElementSelector).ToList();
        Assert.Contains(Used, applied);
        Assert.DoesNotContain(NeverUsed, applied);
        Assert.False(kit.Learning.IsLearning(rec.Id));

        // The page shows what was done, step by step, for a while after.
        var steps = kit.Learning.StepsOf(rec.Id)!;
        Assert.Equal(new[] { "read", "understand", "add" }, steps.Select(s => s.Key));
        Assert.All(steps, s => { Assert.NotNull(s.EndedAt); Assert.False(s.Failed); });
        Assert.Contains("1 new part", steps[^1].Detail);
    }

    [Fact]
    public async Task A_manual_signature_is_left_to_its_author()
    {
        var sig = Sig(SignatureModes.Manual);
        var rec = Completed(sig);
        rec.SetProposal(Proposal());
        var kit = Learner(sig, rec);

        Assert.False(await kit.Learning.LearnAsync(rec.Id, CancellationToken.None));
        Assert.Null(rec.AppliedAt);
        Assert.Empty(kit.Replaced);
    }

    [Fact]
    public void Only_a_finished_recording_of_the_user_with_actions_waits_to_be_learned_from()
    {
        var sig = Sig(SignatureModes.AutoPilot);
        Assert.True(AutoPilotLearning.NeedsLearning(Completed(sig)));
        Assert.False(AutoPilotLearning.NeedsLearning(Completed(sig, actions: 0)));

        var section = Completed(sig);
        section.LinkAutoLearnSection(Guid.NewGuid());
        Assert.False(AutoPilotLearning.NeedsLearning(section));   // its run applies it

        var applied = Completed(sig);
        applied.MarkApplied();
        Assert.False(AutoPilotLearning.NeedsLearning(applied));

        var failed = Completed(sig);
        failed.SetLearnError("the analyzer is down");
        Assert.False(AutoPilotLearning.NeedsLearning(failed));    // waits for "Try again"

        var live = RecordingSession.Start(sig.OwnerId, sig.Id, null, null, "https://app.example.com", "[]", true, false, 9222, "tab");
        Assert.False(AutoPilotLearning.NeedsLearning(live));
    }

    [Fact]
    public async Task A_recording_that_cannot_be_learned_from_says_why()
    {
        var sig = Sig(SignatureModes.AutoPilot);
        var rec = Completed(sig);
        rec.SetProposal("{ not json");
        var kit = Learner(sig, rec);

        Assert.False(await kit.Learning.LearnAsync(rec.Id, CancellationToken.None));
        Assert.Null(rec.AppliedAt);
        Assert.Contains("could not be read", rec.LearnError);
        Assert.Empty(kit.Replaced);
        var failedStep = Assert.Single(kit.Learning.StepsOf(rec.Id)!, s => s.Failed);
        Assert.Equal("add", failedStep.Key);
    }

    [Fact]
    public async Task A_learning_that_is_stopped_leaves_no_steps_running()
    {
        var sig = Sig(SignatureModes.AutoPilot);
        var rec = Completed(sig);    // not analyzed yet: the analysis is where it stops
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var kit = Learner(sig, new OperationCanceledException(stop.Token), rec);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => kit.Learning.LearnAsync(rec.Id, stop.Token));
        Assert.Null(kit.Learning.StepsOf(rec.Id));
        Assert.True(string.IsNullOrEmpty(rec.LearnError));   // a stop is not a failure to show
    }

    [Fact]
    public async Task Two_applies_to_one_signature_take_turns()
    {
        // Applying rewrites every element of the signature: two at once would drop one's work.
        var sig = Sig(SignatureModes.AutoPilot);
        var rec = Completed(sig);
        rec.SetProposal(Proposal());
        var kit = Learner(sig, rec);

        Task<bool> learning;
        using (await Mazda.Application.Common.SignatureLocks.AcquireAsync(sig.Id))
        {
            learning = kit.Learning.LearnAsync(rec.Id, CancellationToken.None);
            await Task.Delay(200);
            Assert.False(learning.IsCompleted);   // waits for the other writer
            Assert.Empty(kit.Replaced);
        }

        Assert.True(await learning.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(kit.Replaced);
    }

    private static RetryLearnRecordingHandler Retry(Signature sig, RecordingSession rec) => new(
        Fake.Of<IRecordingRepository>((m, a) => Task.FromResult<RecordingSession?>(rec)),
        Fake.Of<ISignatureRepository>((m, a) => Task.FromResult<Signature?>(sig)),
        // No services: the background learning it starts ends at once, touching nothing.
        new AutoPilotLearning(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>()),
        Fake.Of<ICurrentUser>((m, _) => m.Name == "get_UserId" ? sig.OwnerId : null),
        Fake.Of<IUnitOfWork>((m, _) => Task.FromResult(1)));

    [Fact]
    public async Task Trying_again_after_a_failure_analyzes_from_scratch()
    {
        var sig = Sig(SignatureModes.AutoPilot);
        var rec = Completed(sig);
        rec.SetProposal("{ not json");
        rec.SetLearnError("What Mazda learned from this recording could not be read.");

        var result = await Retry(sig, rec).Handle(new RetryLearnRecordingCommand(rec.Id), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value.Learning);
        Assert.Equal("", rec.LearnError);
        Assert.Equal("", rec.ProposalJson);   // the stored analysis may be what failed
    }

    [Fact]
    public async Task Learning_now_a_recording_that_only_waited_keeps_its_analysis()
    {
        var sig = Sig(SignatureModes.AutoPilot);
        var rec = Completed(sig);
        var proposal = Proposal();
        rec.SetProposal(proposal);

        var result = await Retry(sig, rec).Handle(new RetryLearnRecordingCommand(rec.Id), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(proposal, rec.ProposalJson);
    }

    [Fact]
    public void Applying_clears_an_earlier_learn_error()
    {
        var sig = Sig(SignatureModes.AutoPilot);
        var rec = Completed(sig);
        rec.SetLearnError("the analyzer is down");
        rec.MarkApplied();
        Assert.Equal("", rec.LearnError);
    }

    [Fact]
    public void The_default_selectors_leave_out_what_no_recording_used()
    {
        Assert.Equal(new[] { Used }, AutoPilotLearning.DefaultSelectors(Proposal()));
        Assert.Null(AutoPilotLearning.DefaultSelectors("{ not json"));
        Assert.Null(AutoPilotLearning.DefaultSelectors(""));
    }

    // ── Each function's last verdict ─────────────────────────────────

    private static SignatureFunction Fn() => SignatureFunction.Create("AddCard", FunctionKind.Action, "Adds a card.",
        "{}", "{}", "await page.click('button.add');", 0);

    private static FunctionValidation Result(SignatureFunction fn, FunctionVerdict verdict, DateTime finishedAt)
    {
        var row = FunctionValidation.Create(Guid.NewGuid(), fn.Id, fn.Name, "action", 0);
        row.Finish(verdict, "ran it", verdict == FunctionVerdict.Broken ? "the picker never opens" : null, 2, 2);
        typeof(FunctionValidation).GetProperty(nameof(FunctionValidation.FinishedAt))!.SetValue(row, finishedAt);
        return row;
    }

    [Fact]
    public void The_latest_finished_result_is_the_one_shown()
    {
        var fn = Fn();
        var older = Result(fn, FunctionVerdict.Broken, DateTime.UtcNow.AddHours(-2));
        var newer = Result(fn, FunctionVerdict.Works, DateTime.UtcNow);
        var latest = ListSignatureFunctionsHandler.LatestVerdicts(new[] { newer, older });
        Assert.Same(newer, latest[fn.Id]);

        var shown = ListSignatureFunctionsHandler.Describe(fn, newer);
        Assert.Equal("Works", shown.Verdict);
        Assert.False(shown.ChangedSince);
    }

    [Fact]
    public void A_function_changed_after_its_check_says_so_unless_the_change_was_undoing_the_fix()
    {
        var fn = Fn();   // just created: changed "now"
        var hourAgo = Result(fn, FunctionVerdict.Fixed, DateTime.UtcNow.AddHours(-1));
        Assert.True(ListSignatureFunctionsHandler.Describe(fn, hourAgo).ChangedSince);

        hourAgo.MarkUndone();
        var undone = ListSignatureFunctionsHandler.Describe(fn, hourAgo);
        Assert.True(undone.Undone);
        Assert.False(undone.ChangedSince);
    }
}
