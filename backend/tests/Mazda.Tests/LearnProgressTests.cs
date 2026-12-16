using Mazda.Application.Common;
using Mazda.Application.Modules.Recordings;
using Mazda.Application.Modules.Signatures;
using Mazda.Domain.Modules.Recordings;
using Xunit;

namespace Mazda.Tests;

/// <summary>The steps the Learn page shows while Mazda learns from a recording.</summary>
public class LearnProgressTests
{
    [Fact]
    public void Starting_a_step_ends_the_one_before()
    {
        var p = new StepProgress();
        p.Begin("read", "Reading your recording", "63 steps.");
        p.Begin("understand", "Understanding what you did");
        p.Detail("The AI found 23 parts of the page and 9 ways to move between them.");

        var steps = p.Snapshot();
        Assert.Equal(new[] { "read", "understand" }, steps.Select(s => s.Key));
        Assert.NotNull(steps[0].EndedAt);
        Assert.Null(steps[1].EndedAt);
        Assert.Contains("23 parts", steps[1].Detail);
        Assert.Null(p.FinishedAt);
    }

    [Fact]
    public void A_failure_marks_the_step_it_happened_in()
    {
        var p = new StepProgress();
        p.Begin("read", "Reading your recording");
        p.Begin("understand", "Understanding what you did");
        p.Finish(false, "The AI did not answer in time.");

        var steps = p.Snapshot();
        Assert.False(steps[0].Failed);
        Assert.True(steps[1].Failed);
        Assert.Equal("The AI did not answer in time.", steps[1].Detail);
        Assert.All(steps, s => Assert.NotNull(s.EndedAt));
        Assert.NotNull(p.FinishedAt);
    }

    [Fact]
    public void Reading_says_how_long_the_recording_is_and_what_was_shortened()
    {
        var rec = RecordingSession.Start(Guid.NewGuid(), Guid.NewGuid(), "r", null, "https://app.test", "[]", true, false, 9222, "t");
        rec.MarkCompleted("""{"episodes":[{"i":0},{"i":1},{"i":2}],"briefEpisodes":2}""", 30, 3, true, null);

        var text = AutoPilotLearning.ReadDetail(rec);
        Assert.StartsWith("3 steps over ", text);
        Assert.Contains("2 repeated or long ones shortened to fit", text);
    }

    [Fact]
    public void Adding_says_what_was_new()
    {
        var sig = (SignatureDto)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SignatureDto));
        Assert.Equal("Added 12 new parts of the page, improved 9 Mazda already knew, learned 1 new way to move through it.",
            AutoPilotLearning.AddedDetail(new ApplyRecordingResultDto(sig, 12, 9, 0, 1, false)));
        Assert.StartsWith("Nothing new", AutoPilotLearning.AddedDetail(new ApplyRecordingResultDto(sig, 0, 0, 0, 0, false)));
    }
}
