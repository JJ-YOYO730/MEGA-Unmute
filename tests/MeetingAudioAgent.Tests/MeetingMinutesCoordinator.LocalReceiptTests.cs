using System.Text.Json.Nodes;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Meetings.Storage;

namespace MeetingAudioAgent.Tests;

public sealed partial class MeetingMinutesCoordinatorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Local_receipts_alone_do_not_schedule_a_day_on_restart_but_allow_manual_generation(bool published)
    {
        var clock = new DigestClock(DateTimeOffset.Parse("2026-11-17T02:25:00Z"));
        await using var host = new Host { Clock = clock, DayInterval = TimeSpan.FromHours(1) };
        var first = host.Seed(RecordingState.Completed, name: "20261117_090000_first.wav");
        var second = host.Seed(RecordingState.Completed, name: "20261117_100000_second.wav");
        await host.Start();
        var repo = new MeetingMinutesRepository(host.Paths);
        if (published)
        {
            await host.Minutes.QueueMeetingAsync(first);
            await Until(async () => (await host.Minutes.GetDayAsync(FixtureDay)).IsUpdatePending);
            clock.Advance(TimeSpan.FromHours(1));
            host.Minutes.NotifySettingsChanged();
            await Until(() => Task.FromResult(repo.GetDay(FixtureDayKey) is not null));
            Assert.Equal(first, Assert.Single(Assert.Single(host.Generator.DayInputs)).MeetingId);
        }

        await host.Minutes.DisposeAsync();
        var previous = repo.GetDay(FixtureDayKey)?.InputVersion;
        if (!published) StoreLocalReceipt(host, first);
        StoreLocalReceipt(host, second);
        await host.Start();
        await WaitForSettingsScan(host);
        clock.Advance(TimeSpan.FromHours(1));
        await WaitForSettingsScan(host);

        var count = published ? 1 : 0;
        Assert.Null(repo.GetPendingDayDigest(FixtureDayKey));
        Assert.Equal(previous, repo.GetDay(FixtureDayKey)?.InputVersion);
        Assert.Equal(count, repo.GetJobs().Count(job => job.Kind == MinutesJobKind.Day));
        Assert.Equal(count, host.Generator.DayRequests);
        Assert.Equal(count, host.Generator.MeetingRequests);
        Assert.True((await host.Minutes.GetMeetingAsync(second)).CurrentVersion!.RestoredLocally);

        await host.Minutes.RetryDayAsync(FixtureDay);
        await Until(() => Task.FromResult(repo.GetDay(FixtureDayKey)?.InputVersion is { } next && next != previous));
        Assert.Equal(count + 1, host.Generator.DayRequests);
        Assert.Equal(new[] { first, second }, host.Generator.DayInputs.Last().Select(input => input.MeetingId));
        Assert.Equal(0, host.Asr.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_meeting_or_an_edit_of_restored_minutes_still_triggers_the_hourly_day(bool edit)
    {
        var clock = new DigestClock(DateTimeOffset.Parse("2026-11-17T02:25:00Z"));
        await using var host = new Host { Clock = clock, DayInterval = TimeSpan.FromHours(1) };
        var restored = host.Seed(RecordingState.Completed, name: "20261117_090000_recovered.wav");
        var other = host.Seed(RecordingState.Completed, name: "20261117_100000_other.wav");
        await host.Start();
        await host.Minutes.DisposeAsync();
        StoreLocalReceipt(host, restored);
        await host.Start();
        await WaitForSettingsScan(host);
        Assert.False((await host.Minutes.GetDayAsync(FixtureDay)).IsUpdatePending);

        if (edit)
        {
            var version = (await host.Minutes.GetMeetingAsync(restored)).CurrentVersion!;
            var data = JsonNode.Parse(version.Artifact.DataJson)!;
            data["lead"] = "已补充测试清单";
            await host.Minutes.SaveMinutesEditAsync(restored, data.ToJsonString(), version.EditRevision, version.Id);
        }
        else await host.Minutes.QueueMeetingAsync(other);

        await Until(async () => (await host.Minutes.GetDayAsync(FixtureDay)).IsUpdatePending);
        clock.Advance(TimeSpan.FromHours(1));
        host.Minutes.NotifySettingsChanged();
        await Until(async () => (await host.Minutes.GetDayAsync(FixtureDay)).Status == MinutesJobState.Completed);
        var inputs = Assert.Single(host.Generator.DayInputs);
        if (edit) Assert.Contains("已补充测试清单", Assert.Single(inputs).Summary);
        else Assert.Equal(new[] { restored, other }, inputs.Select(input => input.MeetingId));
        Assert.Equal(1, host.Generator.DayRequests);
        Assert.Equal(edit ? 0 : 1, host.Generator.MeetingRequests);
        Assert.Equal(0, host.Asr.Requests);
    }

    [Fact]
    public async Task A_queued_day_keeps_its_original_input_when_another_meeting_is_restored_offline()
    {
        var clock = new DigestClock(DateTimeOffset.Parse("2026-11-17T02:25:00Z"));
        await using var host = new Host { Clock = clock, DayInterval = TimeSpan.FromHours(1) };
        host.Settings.TextConcurrency = 1;
        var first = host.Seed(RecordingState.Completed, name: "20261117_090000_first.wav");
        var restored = host.Seed(RecordingState.Completed, name: "20261117_100000_restored.wav");
        var unrelated = host.Seed(RecordingState.Completed, name: "undated.wav");
        await host.Start();
        var repo = new MeetingMinutesRepository(host.Paths);
        await host.Minutes.QueueMeetingAsync(first);
        await Until(async () => (await host.Minutes.GetDayAsync(FixtureDay)).IsUpdatePending);

        // Occupy the only worker so the hourly scan can queue the day without sending it.
        host.Generator.FinalHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await host.Minutes.QueueMeetingAsync(unrelated);
            await Until(() => Task.FromResult(Volatile.Read(ref host.Generator.MeetingRequests) == 2));
            clock.Advance(TimeSpan.FromHours(1));
            host.Minutes.NotifySettingsChanged();
            await Until(() => Task.FromResult(repo.GetJobs().Any(job =>
                job.Kind == MinutesJobKind.Day && job.State == MinutesJobState.Queued)));
        }
        finally
        {
            var stopping = host.Minutes.DisposeAsync();
            host.Generator.FinalHold.TrySetResult();
            await stopping;
        }

        var queued = Assert.Single(repo.GetJobs(), job => job.Kind == MinutesJobKind.Day);
        Assert.Equal(MinutesJobState.Queued, queued.State);
        Assert.Equal(0, host.Generator.DayRequests);
        StoreLocalReceipt(host, restored);
        await host.Start();
        await Until(() => Task.FromResult(repo.GetJob(queued.Id)!.State is not (MinutesJobState.Queued or MinutesJobState.Generating)));
        await WaitForSettingsScan(host);
        clock.Advance(TimeSpan.FromHours(1));
        await WaitForSettingsScan(host);

        var finished = Assert.Single(repo.GetJobs(), job => job.Kind == MinutesJobKind.Day);
        Assert.Equal(queued.Id, finished.Id);
        Assert.Equal(MinutesJobState.Completed, finished.State);
        Assert.Equal(queued.InputVersion, repo.GetDay(FixtureDayKey)!.InputVersion);
        Assert.Equal(first, Assert.Single(Assert.Single(host.Generator.DayInputs)).MeetingId);
        Assert.Equal(1, host.Generator.DayRequests);
        Assert.Null(repo.GetPendingDayDigest(FixtureDayKey));
    }

    [Fact]
    public async Task Adding_a_local_receipt_does_not_resubmit_an_uncertain_day_with_mixed_inputs()
    {
        var clock = new DigestClock(DateTimeOffset.Parse("2026-11-17T02:25:00Z"));
        await using var host = new Host { Clock = clock, DayInterval = TimeSpan.FromHours(1) };
        var first = host.Seed(RecordingState.Completed, name: "20261117_090000_restored.wav");
        var regular = host.Seed(RecordingState.Completed, name: "20261117_093000_regular.wav");
        var last = host.Seed(RecordingState.Completed, name: "20261117_100000_restored.wav");
        await host.Start();
        await host.Minutes.DisposeAsync();
        StoreLocalReceipt(host, first);
        await host.Start();
        await WaitForSettingsScan(host);
        var repo = new MeetingMinutesRepository(host.Paths);
        Assert.Null(repo.GetPendingDayDigest(FixtureDayKey));
        host.Generator.DayHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Generator.DayHold.SetException(new GenerationFailureException("测试响应丢失", uncertain: true));
        await host.Minutes.QueueMeetingAsync(regular);
        await Until(async () => (await host.Minutes.GetDayAsync(FixtureDay)).IsUpdatePending);
        clock.Advance(TimeSpan.FromHours(1));
        host.Minutes.NotifySettingsChanged();
        await Until(async () => (await host.Minutes.GetDayAsync(FixtureDay)).Status == MinutesJobState.Uncertain);
        await host.Minutes.DisposeAsync();
        host.Generator.DayHold = null;
        var original = Assert.Single(repo.GetJobs(), job => job.Kind == MinutesJobKind.Day);
        Assert.Equal(new[] { first, regular }, Assert.Single(host.Generator.DayInputs).Select(input => input.MeetingId));
        Assert.Null(repo.GetDay(FixtureDayKey));

        StoreLocalReceipt(host, last);
        await host.Start();
        await WaitForSettingsScan(host);
        clock.Advance(TimeSpan.FromHours(1));
        await WaitForSettingsScan(host);

        var remaining = Assert.Single(repo.GetJobs(), job => job.Kind == MinutesJobKind.Day);
        Assert.Equal(original.Id, remaining.Id);
        Assert.Equal(MinutesJobState.Uncertain, remaining.State);
        Assert.Equal(CheckpointState.Uncertain, repo.GetStep(original.Id, "day")!.State);
        Assert.Null(repo.GetDay(FixtureDayKey));
        Assert.Null(repo.GetPendingDayDigest(FixtureDayKey));
        Assert.Equal(1, host.Generator.DayRequests);
        Assert.Equal(1, host.Generator.MeetingRequests);
        Assert.Equal(0, host.Asr.Requests);
    }

    [Fact]
    public async Task A_failed_job_cannot_restore_over_an_existing_current_version_of_the_same_transcript()
    {
        await using var host = new Host { Clock = new DigestClock(DateTimeOffset.Parse("2026-11-17T02:25:00Z")) };
        var id = host.Seed(RecordingState.Completed);
        await host.Start();
        await host.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await host.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        await host.Minutes.DisposeAsync();
        var repo = new MeetingMinutesRepository(host.Paths);
        var current = Assert.Single(repo.GetVersions(id));
        Assert.Equal(current.Id, repo.GetMeeting(id)!.CurrentVersionId);

        Assert.Throws<InvalidOperationException>(() => StoreLocalReceipt(host, id));

        Assert.Equal(current.Id, repo.GetMeeting(id)!.CurrentVersionId);
        Assert.Equal(current.Id, Assert.Single(repo.GetVersions(id)).Id);
        var failed = Assert.Single(repo.GetJobs(), job => job.State == MinutesJobState.Failed);
        Assert.Equal(id.ToString(), failed.Target);
        Assert.Equal(current.InputVersion, failed.InputVersion);
    }

    [Fact]
    public async Task A_pending_hour_omits_a_later_local_receipt_but_the_next_new_meeting_includes_it()
    {
        var clock = new DigestClock(DateTimeOffset.Parse("2026-11-17T02:25:00Z"));
        await using var host = new Host { Clock = clock, DayInterval = TimeSpan.FromHours(1) };
        var first = host.Seed(RecordingState.Completed, name: "20261117_090000_first.wav");
        var restored = host.Seed(RecordingState.Completed, name: "20261117_100000_restored.wav");
        var later = host.Seed(RecordingState.Completed, name: "20261117_101000_later.wav");
        var repo = await RestoreWhileDayIsPending(host, first, restored);
        var original = repo.GetPendingDayDigest(FixtureDayKey)!;

        clock.Advance(TimeSpan.FromMinutes(34));
        await WaitForSettingsScan(host);
        Assert.Equal(original, repo.GetPendingDayDigest(FixtureDayKey));
        Assert.Equal(0, host.Generator.DayRequests);
        clock.Advance(TimeSpan.FromMinutes(1));
        host.Minutes.NotifySettingsChanged();
        await Until(() => Task.FromResult(repo.GetDay(FixtureDayKey) is not null));
        var published = repo.GetDay(FixtureDayKey)!;
        Assert.Equal(first, Assert.Single(Assert.Single(host.Generator.DayInputs)).MeetingId);
        Assert.Equal(first, Assert.Single(published.SourceExclusionVersions!.Keys));

        clock.Advance(TimeSpan.FromHours(1));
        await WaitForSettingsScan(host);
        Assert.Null(repo.GetPendingDayDigest(FixtureDayKey));
        Assert.Single(repo.GetJobs(), job => job.Kind == MinutesJobKind.Day);
        Assert.Equal(1, host.Generator.DayRequests);

        await host.Minutes.QueueMeetingAsync(later);
        await Until(async () => (await host.Minutes.GetDayAsync(FixtureDay)).IsUpdatePending);
        Assert.NotEqual(original.Id, repo.GetPendingDayDigest(FixtureDayKey)!.Id);
        clock.Advance(TimeSpan.FromHours(1));
        host.Minutes.NotifySettingsChanged();
        await Until(() => Task.FromResult(repo.GetDay(FixtureDayKey)?.InputVersion is { } next && next != published.InputVersion));
        Assert.Equal(new[] { first, restored, later }, host.Generator.DayInputs.Last().Select(input => input.MeetingId));
        Assert.Equal(2, host.Generator.DayRequests);
        Assert.Equal(2, host.Generator.MeetingRequests);
        Assert.Null(repo.GetPendingDayDigest(FixtureDayKey));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_day_generation_or_an_edit_can_include_a_receipt_restored_during_a_pending_hour(bool edit)
    {
        var clock = new DigestClock(DateTimeOffset.Parse("2026-11-17T02:25:00Z"));
        await using var host = new Host { Clock = clock, DayInterval = TimeSpan.FromHours(1) };
        var first = host.Seed(RecordingState.Completed, name: "20261117_090000_first.wav");
        var restored = host.Seed(RecordingState.Completed, name: "20261117_100000_restored.wav");
        var repo = await RestoreWhileDayIsPending(host, first, restored);

        if (edit)
        {
            var version = (await host.Minutes.GetMeetingAsync(restored)).CurrentVersion!;
            var data = JsonNode.Parse(version.Artifact.DataJson)!;
            data["lead"] = "补充文具清单";
            await host.Minutes.SaveMinutesEditAsync(restored, data.ToJsonString(), version.EditRevision, version.Id);
            clock.Advance(TimeSpan.FromMinutes(35));
            host.Minutes.NotifySettingsChanged();
        }
        else await host.Minutes.RetryDayAsync(FixtureDay);

        await Until(() => Task.FromResult(repo.GetDay(FixtureDayKey) is not null));
        clock.Advance(TimeSpan.FromHours(1));
        await WaitForSettingsScan(host);
        var inputs = Assert.Single(host.Generator.DayInputs);
        Assert.Equal(new[] { first, restored }, inputs.Select(input => input.MeetingId));
        if (edit) Assert.Contains("补充文具清单", inputs[1].Summary);
        Assert.Equal(1, host.Generator.DayRequests);
        Assert.Null(repo.GetPendingDayDigest(FixtureDayKey));
    }

    private static async Task<MeetingMinutesRepository> RestoreWhileDayIsPending(Host host, Guid first, Guid restored)
    {
        await host.Start();
        await host.Minutes.QueueMeetingAsync(first);
        await Until(async () => (await host.Minutes.GetDayAsync(FixtureDay)).IsUpdatePending);
        await host.Minutes.DisposeAsync();
        var repo = new MeetingMinutesRepository(host.Paths);
        var original = Assert.IsType<PendingDayContext>(repo.GetPendingDayDigest(FixtureDayKey));
        StoreLocalReceipt(host, restored);
        await host.Start();
        await WaitForSettingsScan(host);
        Assert.Equal(original, repo.GetPendingDayDigest(FixtureDayKey));
        Assert.Equal(original.Id, (await host.Minutes.GetMeetingAsync(restored)).CurrentVersion!.RestoredDuringDayRequest);
        Assert.DoesNotContain(repo.GetJobs(), job => job.Kind == MinutesJobKind.Day);
        Assert.Equal(0, host.Generator.DayRequests);
        return repo;
    }

    private static void StoreLocalReceipt(Host host, Guid id)
    {
        var repo = new MeetingMinutesRepository(host.Paths);
        var source = repo.GetMeeting(id)!.Source;
        var now = host.Clock!.GetUtcNow();
        var job = repo.EnsureJob(new(Guid.NewGuid(), MinutesJobKind.Meeting, id.ToString(), "local-" + id,
            MinutesJobState.Failed, source.InputVersion, "fixture", host.Generator.TemplateVersion, "{}", "{}", now));
        Assert.Equal(MinutesJobState.Failed, repo.GetJob(job.Id)!.State);
        repo.SaveGeneratedVersion(job, new(Guid.NewGuid(), id, now, source.InputVersion, job.ConfigurationVersion,
            job.TemplateVersion, MinutesTestData.Artifact(source))
        {
            RestoredLocally = true,
            RestoredDuringDayRequest = repo.GetPendingDayDigest(FixtureDayKey)?.Id
        });
    }
}
