using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Tests;

public sealed class MinutesJobUpgradeTests : IDisposable
{
    private readonly AppPaths paths = new(Path.Combine(Path.GetTempPath(), "meeting-job-upgrade-tests-" + Guid.NewGuid()));

    [Fact]
    public void A_queued_old_job_with_saved_work_is_preserved_without_replaying_its_requests()
    {
        var store = new MeetingMinutesRepository(paths);
        store.Initialize();
        var job = store.EnsureJob(NewJob(MinutesJobKind.Meeting, "old"));
        var step = store.BeginStep(job.Id, "extract-0001", "original-fingerprint", out _);
        store.SaveStep(step with { State = CheckpointState.ResponseSaved, Response = "saved extraction" });

        store.UpgradeQueuedJobs("new");

        Assert.Null(store.TryClaimNextJob());
        Assert.Equal(MinutesJobState.Failed, store.GetJob(job.Id)!.State);
        Assert.Equal("saved extraction", store.GetStep(job.Id, step.Key)!.Response);
    }

    [Fact]
    public void An_unstarted_old_job_keeps_its_frozen_input_and_is_rekeyed_to_the_new_template()
    {
        var store = new MeetingMinutesRepository(paths);
        store.Initialize();
        var job = store.EnsureJob(NewJob(MinutesJobKind.Day, "old"));
        var manual = store.EnsureForcedMeetingJob(NewJob(MinutesJobKind.Meeting, "old"));

        store.UpgradeQueuedJobs("new");

        var current = NewJob(MinutesJobKind.Day, "new");
        Assert.Equal(job.Id, store.EnsureJob(current).Id);
        var migrated = store.GetJob(job.Id)!;
        Assert.Equal("new", migrated.TemplateVersion);
        Assert.Equal(job.InputJson, migrated.InputJson);
        Assert.Equal(job.ConfigurationJson, migrated.ConfigurationJson);
        Assert.EndsWith("|new|manual|" + manual.Id.ToString("N"), store.GetJob(manual.Id)!.JobKey);
    }

    [Fact]
    public void Whole_meeting_upgrade_stops_segment_dispatch_and_holds_a_related_final_job_with_existing_receipts()
    {
        var store = new MeetingMinutesRepository(paths);
        store.Initialize();
        var id = Guid.NewGuid();
        var old = MinutesGenerator.SegmentedFactsTemplateVersion;
        var current = MinutesGenerator.SpeakerCodeTemplateVersion;
        var segment = store.EnsureJob(NewJob(MinutesJobKind.MeetingSegment, old) with { Target = id.ToString() });
        var unsent = store.EnsureJob(NewJob(MinutesJobKind.MeetingSegment, old) with { Target = id.ToString(), JobKey = "unsent" });
        var final = store.EnsureJob(NewJob(MinutesJobKind.Meeting, old) with { Target = id.ToString() });
        var receipt = store.BeginStep(segment.Id, "extract-0001", "original-fingerprint", out _)
            with { State = CheckpointState.ResponseSaved, Response = "saved transcript facts" };
        store.SaveStep(receipt);

        store.UpgradeQueuedJobs(current);

        Assert.True(store.HasLegacySegmentRequests(id));
        Assert.Null(store.TryClaimNextJob());
        Assert.Equal(MinutesJobState.NotRequested, store.GetJob(unsent.Id)!.State);
        Assert.Equal(MeetingMinutesRepository.UpgradedJobWithSteps, store.GetJob(final.Id)!.Error);
        Assert.Equal(MinutesJobState.Failed, store.GetJob(final.Id)!.State);
        Assert.Equal(receipt, store.GetStep(segment.Id, receipt.Key));
        var approved = store.EnsureJob(NewJob(MinutesJobKind.Meeting, current) with { Target = id.ToString() });
        Assert.Equal(approved.Id, store.TryClaimNextJob()!.Id);
    }

    private static MinutesJob NewJob(MinutesJobKind kind, string version) =>
        new(Guid.NewGuid(), kind, "fixture", $"{kind}|fixture|fixed-input|fixed-config|{version}", MinutesJobState.Queued,
            "fixed-input", "fixed-config", version, "frozen input", "frozen configuration", DateTimeOffset.UtcNow);

    public void Dispose()
    {
        if (Directory.Exists(paths.DataRoot)) Directory.Delete(paths.DataRoot, recursive: true);
    }
}
