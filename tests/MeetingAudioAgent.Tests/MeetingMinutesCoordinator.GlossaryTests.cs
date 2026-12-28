using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Tests;

public sealed partial class MeetingMinutesCoordinatorTests
{
    [Fact]
    public async Task Only_matching_glossary_entries_are_frozen_and_settings_do_not_rebill_history_or_the_day()
    {
        await using var host = new Host();
        host.Settings.AutoGenerateMinutes = true;
        host.Settings.EnableLongMeetingSplit = true;
        host.Settings.MinutesGlossary = "第一部分=首段,无关别名\n内部未提及";
        var id = host.Seed(RecordingState.Completed, name: "20261117_093000_测试.wav");
        var day = new DateOnly(2026, 11, 17);
        await host.Start();
        Assert.Equal(0, host.Generator.MeetingRequests);
        await host.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await host.Minutes.GetDayAsync(day)).Highlights.Count == 1);
        var repo = new MeetingMinutesRepository(host.Paths);
        var version = (await host.Minutes.GetMeetingAsync(id)).CurrentVersion!;
        var jobs = repo.GetJobs();
        var saved = JsonSerializer.Deserialize<TextApiConfiguration>(Assert.Single(jobs,
            job => job.Kind == MinutesJobKind.Meeting).ConfigurationJson)!;
        Assert.True(saved.EnableLongMeetingSplit);
        Assert.Equal("第一部分=首段", saved.MinutesGlossary);
        var digest = JsonSerializer.Deserialize<TextApiConfiguration>(Assert.Single(jobs,
            job => job.Kind == MinutesJobKind.Day).ConfigurationJson)!;
        Assert.Null(digest.MinutesGlossary);
        Assert.False(digest.EnableLongMeetingSplit);

        host.Settings.EnableLongMeetingSplit = false;
        host.Settings.MinutesGlossary = "其他业务";
        host.Minutes.NotifySettingsChanged();
        await host.Restart();
        var after = (await host.Minutes.GetMeetingAsync(id)).CurrentVersion!;
        Assert.Equal(version.Id, after.Id);
        Assert.Equal(version.Artifact.DataJson, after.Artifact.DataJson);
        var dashboard = await host.Minutes.GetDayAsync(day);
        Assert.Equal(MinutesJobState.Completed, dashboard.Status);
        Assert.Single(dashboard.Highlights);
        Assert.False(dashboard.IsUpdatePending);
        Assert.Equal(1, host.Generator.MeetingRequests);
        Assert.Equal(1, host.Generator.DayRequests);
        Assert.Equal(2, repo.GetJobs().Count);
        Assert.Equal(0, host.Asr.Requests);
    }
}
