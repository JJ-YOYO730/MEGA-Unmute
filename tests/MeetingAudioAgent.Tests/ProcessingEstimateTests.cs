using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Tests;

public sealed class ProcessingEstimateTests
{
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    [Fact]
    public void Elapsed_time_does_not_claim_completion_or_skip_a_phase()
    {
        var estimate = new ProcessingEstimate("整理纪要", 4, 58, _now, 175);
        Assert.Equal(4, estimate.PercentAt(_now));
        Assert.InRange(estimate.PercentAt(_now.AddMinutes(1)), 5, 57);
        Assert.InRange(estimate.PercentAt(_now.AddHours(1)), 5, 57);
        Assert.Equal(4, estimate.PercentAt(_now.AddMinutes(-1)));
        Assert.Equal(99, new ProcessingEstimate("整理纪要", 100, 110).PercentAt(_now));
    }

    [Fact]
    public void Parallel_extraction_uses_batch_completion_and_only_active_jobs_have_a_bar()
    {
        var job = new MinutesJob(Guid.NewGuid(), MinutesJobKind.Meeting, "target", "key", MinutesJobState.Generating,
            "input", "configuration", "template", "{}", "{}", _now, Stage: "并行提取 3–4/5")
            { StageStartedAtUtc = _now };

        var wave = Assert.IsType<ProcessingEstimate>(MinutesProgress.For(job));
        Assert.Equal(25, wave.PercentAt(_now));
        Assert.InRange(wave.PercentAt(_now.AddHours(1)), 26, 47);
        Assert.Null(MinutesProgress.For(job with { State = MinutesJobState.Queued }));
        Assert.Null(MinutesProgress.For(job with { State = MinutesJobState.Completed }));
    }
}
