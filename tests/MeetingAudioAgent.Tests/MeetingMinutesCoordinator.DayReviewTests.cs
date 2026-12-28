using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Tests;

public sealed partial class MeetingMinutesCoordinatorTests
{
    private static readonly DateOnly FixtureDay = new(2026, 11, 17);
    private const string FixtureDayKey = "Asia/Shanghai|2026-11-17";

    private static void EditTestDatabase(Host host, string sql)
    {
        using var connection = SqliteDatabase.Open(host.Paths.MeetingsDatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static async Task WaitForSettingsScan(Host host)
    {
        var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, EventArgs args) => scanned.TrySetResult();
        host.Minutes.Changed += Changed;
        try
        {
            host.Minutes.NotifySettingsChanged();
            await scanned.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally { host.Minutes.Changed -= Changed; }
    }

    [Theory]
    [InlineData("key")]
    [InlineData("model")]
    [InlineData("legacy")]
    public async Task A_pending_day_never_uses_a_new_account_and_legacy_rows_require_review(string change)
    {
        var clock = new DigestClock(DateTimeOffset.Parse("2026-11-17T02:25:00Z"));
        await using var host = new Host { Clock = clock, DayInterval = TimeSpan.FromHours(1) };
        var id = host.Seed(RecordingState.Completed, name: "20261117_100000_pending.wav");
        var credentials = new SettingsService(host.Paths);
        var address = host.Settings.TextApiBaseUrl;
        credentials.SaveTextApiKey(FixtureKeyA, address);
        var handler = new BoundHandler();
        using var http = new HttpClient(handler);
        using var transport = new TextCompletionClient(host.Settings, credentials, http);
        var generator = new MinutesGenerator(transport, host.Settings);
        await StartBoundHost(host, credentials, generator, automaticDay: true);
        await host.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await host.Minutes.GetDayAsync(FixtureDay)).IsUpdatePending);
        var repo = new MeetingMinutesRepository(host.Paths);
        var pending = repo.GetPendingDayDigest(FixtureDayKey)!;
        Assert.Equal(TextServiceHistory.SavedBinding(credentials, address), pending.CredentialBinding);
        Assert.NotNull(pending.CredentialBinding);
        Assert.DoesNotContain(FixtureKeyA, JsonSerializer.Serialize(pending));
        Assert.DoesNotContain(TextServiceHistory.SavedScope(credentials, address)!, JsonSerializer.Serialize(pending));
        await host.Minutes.DisposeAsync();
        handler.ReturnDay = true;
        if (change == "key") credentials.SaveTextApiKey(FixtureKeyB, address);
        if (change == "model") host.Settings.TextApiModel = "new-model";
        if (change == "legacy") EditTestDatabase(host, "ALTER TABLE day_digest_pending DROP COLUMN context_json");
        clock.Advance(TimeSpan.FromHours(1));
        await StartBoundHost(host, new(host.Paths), generator, automaticDay: true);
        await WaitForSettingsScan(host);
        await Until(() => Task.FromResult(repo.GetDueDayDigests(clock.GetUtcNow().UtcTicks).Count == 0));
        Assert.True(repo.GetPendingDayDigest(FixtureDayKey)!.Held);
        Assert.DoesNotContain(repo.GetJobs(), job => job.Kind == MinutesJobKind.Day);
        Assert.Equal([FixtureKeyA], handler.Requests.ToArray());
        var row = await host.Minutes.GetDayAsync(FixtureDay);
        Assert.True(row.CanRetryDay);
        Assert.False(row.IsUpdatePending);
        Assert.Contains("核对", row.DayError);
        var old = Assert.IsType<DayRequestReview>(row.Review);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Minutes.RetryDayAsync(FixtureDay));
        credentials.SaveTextApiKey("synthetic-revised-during-review", address);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Minutes.QueueReviewedDayAsync(FixtureDay, old.ReviewKey));
        Assert.Single(handler.Requests);
        var review = (await host.Minutes.GetDayAsync(FixtureDay)).Review!;
        await host.Minutes.QueueReviewedDayAsync(FixtureDay, review.ReviewKey);
        await Until(async () => (await host.Minutes.GetDayAsync(FixtureDay)).Status == MinutesJobState.Completed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Minutes.QueueReviewedDayAsync(FixtureDay, review.ReviewKey));
        Assert.Null(repo.GetPendingDayDigest(FixtureDayKey));
        Assert.Equal([FixtureKeyA, "synthetic-revised-during-review"], handler.Requests.ToArray());
        Assert.Equal(0, host.Asr.Requests);
    }

    [Theory]
    [InlineData(MinutesJobState.Failed, "legacy")]
    [InlineData(MinutesJobState.Uncertain, "legacy")]
    [InlineData(MinutesJobState.NotRequested, "legacy")]
    [InlineData(MinutesJobState.Failed, "key")]
    [InlineData(MinutesJobState.Uncertain, "key")]
    [InlineData(MinutesJobState.NotRequested, "key")]
    [InlineData(MinutesJobState.Uncertain, "model")]
    public async Task An_unsuccessful_day_remains_held_across_configurations_until_explicit_review(
        MinutesJobState priorState, string change)
    {
        var clock = new DigestClock(DateTimeOffset.Parse("2026-11-17T02:25:00Z"));
        await using var host = new Host { Clock = clock, DayInterval = TimeSpan.FromHours(1) };
        var id = host.Seed(RecordingState.Completed, name: "20261117_100000_retry.wav");
        var credentials = new SettingsService(host.Paths);
        var address = host.Settings.TextApiBaseUrl;
        credentials.SaveTextApiKey(FixtureKeyA, address);
        var handler = new BoundHandler();
        using var http = new HttpClient(handler);
        using var transport = new TextCompletionClient(host.Settings, credentials, http);
        var generator = new MinutesGenerator(transport, host.Settings);
        await StartBoundHost(host, credentials, generator, automaticDay: true);
        await host.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await host.Minutes.GetDayAsync(FixtureDay)).IsUpdatePending);
        handler.RejectOnce = true;
        handler.ReturnDay = true;
        await host.Minutes.RetryDayAsync(FixtureDay);
        await Until(async () => (await host.Minutes.GetDayAsync(FixtureDay)).Status == MinutesJobState.Failed);
        await host.Minutes.DisposeAsync();
        var repo = new MeetingMinutesRepository(host.Paths);
        var original = Assert.Single(repo.GetJobs(), job => job.Kind == MinutesJobKind.Day);
        repo.SetJobState(original.Id, priorState, "private provider details");
        repo.SaveStep(new(original.Id, "day-old", "old", CheckpointState.ResponseSaved, "previous result"));
        if (change == "key") credentials.SaveTextApiKey(FixtureKeyB, address);
        if (change == "model") host.Settings.TextApiModel = "replacement-model";
        if (change == "legacy")
            EditTestDatabase(host, "UPDATE jobs SET payload=json_remove(payload,'$.CredentialBinding') WHERE kind=1");
        await StartBoundHost(host, new(host.Paths), generator, automaticDay: true);
        await WaitForSettingsScan(host);
        clock.Advance(TimeSpan.FromHours(2));
        await WaitForSettingsScan(host);
        var dashboard = await host.Minutes.GetDayAsync(FixtureDay);
        var review = Assert.IsType<DayRequestReview>(dashboard.Review);
        Assert.Equal(priorState, dashboard.Status);
        Assert.True(dashboard.CanRetryDay);
        Assert.Equal(priorState == MinutesJobState.Uncertain, review.Uncertain);
        Assert.Contains(host.Settings.TextApiModel, review.Destination);
        Assert.DoesNotContain("private provider", dashboard.DayError);
        Assert.Null(repo.GetPendingDayDigest(FixtureDayKey));
        Assert.Single(repo.GetJobs(), job => job.Kind == MinutesJobKind.Day);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Minutes.RetryDayAsync(FixtureDay));
        host.Settings.TextApiModel = "changed-during-review";
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Minutes.QueueReviewedDayAsync(FixtureDay, review.ReviewKey));
        Assert.Equal([FixtureKeyA, FixtureKeyA], handler.Requests.ToArray());
        var accepted = (await host.Minutes.GetDayAsync(FixtureDay)).Review!;
        await host.Minutes.QueueReviewedDayAsync(FixtureDay, accepted.ReviewKey);
        await Until(async () => (await host.Minutes.GetDayAsync(FixtureDay)).Status == MinutesJobState.Completed);
        Assert.Equal(priorState, repo.GetJob(original.Id)!.State);
        Assert.Equal("previous result", repo.GetStep(original.Id, "day-old")!.Response);
        var replacement = Assert.Single(repo.GetJobs(), job => job.Kind == MinutesJobKind.Day && job.Id != original.Id);
        Assert.Equal(original.InputVersion, replacement.InputVersion);
        Assert.Null(repo.GetStep(replacement.Id, "day-old"));
        Assert.NotNull(replacement.CredentialBinding);
        Assert.Equal([FixtureKeyA, FixtureKeyA, change == "key" ? FixtureKeyB : FixtureKeyA], handler.Requests.ToArray());
        Assert.Equal(0, host.Asr.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Partial_attempts_require_fresh_consent_even_on_retry_or_a_different_model(bool changeModel)
    {
        await using var host = new Host();
        var id = host.Seed(RecordingState.Partial, threeChunks: true);
        await host.Start();
        host.Generator.FinalFailure = _ => new("测试", uncertain: true);
        await host.Minutes.QueueMeetingAsync(id, allowPartial: true);
        await Until(async () => (await host.Minutes.GetMeetingAsync(id)).Status == MinutesJobState.Uncertain);
        host.Generator.FinalFailure = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Minutes.RetryMeetingAsync(id));
        Assert.Equal(1, host.Generator.MeetingRequests);
        if (changeModel)
        {
            host.Settings.TextApiModel = "new-model";
            var review = (await host.Minutes.GetMeetingAsync(id)).Meeting.PreviousService!;
            Assert.True(review.Uncertain);
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.Minutes.QueueReviewedMeetingAsync(id, review.ReviewKey));
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.Minutes.QueueMeetingAsync(id, allowPartial: true));
            await host.Minutes.QueueReviewedMeetingAsync(id, review.ReviewKey, allowPartial: true);
        }
        else await host.Minutes.RetryMeetingAsync(id, allowPartial: true);
        await Until(async () => (await host.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        Assert.True((await host.Minutes.GetMeetingAsync(id)).Meeting.IsPartialMinutes);
        Assert.Equal(2, host.Generator.MeetingRequests);
        Assert.Equal(changeModel ? 2 : 1, host.Generator.ExtractRequests);
        Assert.Equal(0, host.Asr.Requests);
    }
}
