using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Tests;

public sealed partial class MeetingMinutesCoordinatorTests
{
    private const string FixtureKeyA = "synthetic-queue-key-A";
    private const string FixtureKeyB = "synthetic-queue-key-B";

    private sealed class BoundHandler : HttpMessageHandler
    {
        internal bool RejectOnce;
        internal bool ReturnDay;
        internal readonly System.Collections.Concurrent.ConcurrentQueue<string> Requests = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request.Headers.Authorization!.Parameter!);
            if (RejectOnce)
            {
                RejectOnce = false;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") });
            }
            const string facts = """
              {"title":"测试会议","overview":"首段","topics":[{"id":"P1","title":"首段","refs":["L001"]}],
               "items":[{"id":"I1","topic_id":"P1","kind":"report","text":"首段","evidence":["L001"]}],"tasks":[]}
              """;
            const string day = """{"day":"2026-11-17","mode":"today","coverage":"测试会议","overview":null,"items":[]}""";
            var response = new { choices = new[] { new { finish_reason = "stop", message = new { content = ReturnDay ? day : facts } } } };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(response)) });
        }
    }

    private static async Task StartBoundHost(Host host, SettingsService credentials, IMinutesGenerator generator,
        bool automaticDay = false)
    {
        host.Minutes = new(host.Paths, host.Settings, host.Engine, credentials, generator,
            timeProvider: host.Clock, dayDigestInterval: host.DayInterval, enableAutomaticDayDigest: automaticDay);
        await host.Minutes.InitializeAsync();
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("corrupt")]
    [InlineData("read-only")]
    public async Task A_binding_error_during_startup_preserves_the_library_without_scheduling_another_account(string failure)
    {
        await using var host = new Host();
        host.Settings.AutoGenerateMinutes = true;
        var id = host.Seed(RecordingState.Transcribing, threeChunks: true);
        var historic = host.Seed(RecordingState.Completed, name: "historic.wav");
        var credentials = new SettingsService(host.Paths);
        var address = host.Settings.TextApiBaseUrl;
        credentials.SaveTextApiKey(FixtureKeyA, address);
        var history = TextServiceHistory.For(credentials);
        if (failure == "read-only")
            history.Observe(TextServiceHistory.SavedScope(credentials, address)!, "fixture", false, DateTimeOffset.UtcNow);
        else Assert.NotNull(TextServiceHistory.SavedBinding(credentials, address, create: true));
        var historyPath = Path.Combine(host.Paths.DataRoot, "text-service-status.dpapi");
        var bytes = File.ReadAllBytes(historyPath);
        var attributes = File.GetAttributes(historyPath);
        var stamp = File.GetLastWriteTimeUtc(historyPath);
        var handler = new BoundHandler();
        using var http = new HttpClient(handler);
        using var transport = new TextCompletionClient(host.Settings, credentials, http);
        var generator = new MinutesGenerator(transport, host.Settings);
        await StartBoundHost(host, credentials, generator);
        var repo = new MeetingMinutesRepository(host.Paths);
        Assert.True(repo.GetMeeting(id)!.AutoEligible);
        await host.Minutes.DisposeAsync();
        host.Complete(id);
        if (failure == "corrupt")
        {
            File.WriteAllBytes(historyPath, [1, 2, 3]);
            File.SetLastWriteTimeUtc(historyPath, stamp);
        }
        if (failure == "read-only") File.SetAttributes(historyPath, attributes | FileAttributes.ReadOnly);
        string oldReview;
        try
        {
            using var locked = failure == "locked" ? File.Open(historyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
            await StartBoundHost(host, credentials, generator);
            var detail = await host.Minutes.GetMeetingAsync(id);
            Assert.True(detail.Source.IsComplete);
            Assert.Equal(3, detail.Source.Lines.Count);
            Assert.Equal(MinutesJobState.NotRequested, detail.Status);
            Assert.Contains("未发送", detail.Meeting.Error);
            Assert.True(detail.Meeting.RequiresGenerationConfirmation);
            Assert.False(detail.Meeting.CanRetryFailedMinutes);
            var rows = await host.Minutes.GetMeetingSummariesAsync();
            Assert.Equal(2, rows.Count);
            Assert.Null(Assert.Single(rows, row => row.Id == historic).Error);
            var held = Assert.Single(rows, row => row.Id == id);
            Assert.Equal(detail.Meeting.PreviousService, held.PreviousService);
            oldReview = held.PreviousService!.ReviewKey;
            Assert.False(repo.GetMeeting(id)!.AutoEligible);
            Assert.NotNull(repo.GetMeeting(id)!.UnsentAutomaticReview);
            Assert.Empty(repo.GetJobs());
            Assert.Empty(handler.Requests);
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.Minutes.QueueReviewedMeetingAsync(id, oldReview));
            await host.Minutes.DisposeAsync();
        }
        finally { File.SetAttributes(historyPath, attributes); }
        Assert.Equal(failure == "corrupt" ? new byte[] { 1, 2, 3 } : bytes, File.ReadAllBytes(historyPath));
        if (failure == "corrupt") File.WriteAllBytes(historyPath, bytes);
        credentials.SaveTextApiKey(FixtureKeyB, address);
        await StartBoundHost(host, credentials, generator);
        await WaitForSettingsScan(host);
        var reopened = (await host.Minutes.GetMeetingAsync(id)).Meeting;
        Assert.Contains("未发送", reopened.Error);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Minutes.QueueMeetingAsync(id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Minutes.QueueReviewedMeetingAsync(id, oldReview));
        Assert.Empty(repo.GetJobs());
        Assert.Empty(handler.Requests);
        await host.Minutes.QueueReviewedMeetingAsync(id, reopened.PreviousService!.ReviewKey);
        await Until(async () => (await host.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        Assert.Null(repo.GetMeeting(id)!.UnsentAutomaticReview);
        Assert.Equal([FixtureKeyB], handler.Requests.ToArray());
        Assert.Equal(0, host.Asr.Requests);
    }

    [Fact]
    public async Task A_new_job_records_only_an_opaque_binding_and_can_retry_after_restoring_its_original_credential()
    {
        await using var host = new Host();
        var id = host.Seed(RecordingState.Completed);
        var credentials = new SettingsService(host.Paths);
        var address = host.Settings.TextApiBaseUrl;
        credentials.SaveTextApiKey(FixtureKeyA, address);
        var handler = new BoundHandler { RejectOnce = true };
        using var http = new HttpClient(handler);
        using var transport = new TextCompletionClient(host.Settings, credentials, http);
        await StartBoundHost(host, credentials, new MinutesGenerator(transport, host.Settings));
        await host.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await host.Minutes.GetMeetingAsync(id)).Meeting.Status == MinutesJobState.Failed);
        var repository = new MeetingMinutesRepository(host.Paths);
        var job = Assert.Single(repository.GetJobs());
        Assert.NotNull(job.CredentialBinding);
        Assert.Equal(TextServiceHistory.SavedBinding(new(host.Paths), address), job.CredentialBinding);
        var payload = JsonSerializer.Serialize(job);
        Assert.DoesNotContain(FixtureKeyA, payload);
        Assert.DoesNotContain(TextServiceHistory.SavedScope(credentials, address)!, payload);
        Assert.Equal(JsonSerializer.Serialize(TextApiConfiguration.From(host.Settings)), job.ConfigurationJson);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(job.ConfigurationJson))), job.ConfigurationVersion);
        credentials.SaveTextApiKey(FixtureKeyB, address);
        var row = Assert.Single(await host.Minutes.GetMeetingSummariesAsync());
        Assert.NotNull(row.PreviousService);
        Assert.False(row.CanRetryFailedMinutes);
        Assert.Equal(0, await host.Minutes.RetryFailedMinutesAsync(new Dictionary<Guid, string> { [id] = job.AttemptKey }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Minutes.RetryMeetingAsync(id));
        Assert.Equal([FixtureKeyA], handler.Requests.ToArray());

        credentials.SaveTextApiKey(FixtureKeyA, address);
        await host.Minutes.RetryMeetingAsync(id);
        await Until(async () => (await host.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        Assert.Equal([FixtureKeyA, FixtureKeyA], handler.Requests.ToArray());
        Assert.Equal(job.Id, Assert.Single(repository.GetJobs()).Id);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_recovered_job_never_sends_to_another_account_without_a_fresh_explicit_review(bool legacy, bool partial)
    {
        await using var host = new Host();
        var id = host.Seed(partial ? RecordingState.Partial : RecordingState.Completed, threeChunks: partial);
        var credentials = new SettingsService(host.Paths);
        var address = host.Settings.TextApiBaseUrl;
        credentials.SaveTextApiKey(FixtureKeyA, address);
        var handler = new BoundHandler();
        using var http = new HttpClient(handler);
        using var transport = new TextCompletionClient(host.Settings, credentials, http);
        var generator = new MinutesGenerator(transport, host.Settings);
        await StartBoundHost(host, credentials, generator);
        var source = (await host.Minutes.GetMeetingAsync(id)).Source;
        await host.Minutes.DisposeAsync();
        var repository = new MeetingMinutesRepository(host.Paths);
        var serialized = JsonSerializer.Serialize(TextApiConfiguration.From(host.Settings));
        var version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialized)));
        var key = $"meeting|{id:N}|{source.InputVersion}|{version}|{generator.TemplateVersion}";
        var original = repository.EnsureJob(new(Guid.NewGuid(), MinutesJobKind.Meeting, id.ToString(), key,
            MinutesJobState.Queued, source.InputVersion, version, generator.TemplateVersion, JsonSerializer.Serialize(source),
            serialized, DateTimeOffset.UtcNow, AllowPartial: partial)
        {
            CredentialBinding = legacy ? null : TextServiceHistory.SavedBinding(credentials, address, create: true)
        });
        repository.SaveStep(new(original.Id, "long-extract-0001", "old", CheckpointState.ResponseSaved, "private receipt from A"));
        credentials.SaveTextApiKey(FixtureKeyB, address);
        await StartBoundHost(host, new(host.Paths), generator);
        await Until(async () => (await host.Minutes.GetMeetingAsync(id)).Meeting.PreviousService is not null);
        var failed = (await host.Minutes.GetMeetingAsync(id)).Meeting;
        Assert.Empty(handler.Requests);
        Assert.True(failed.RequiresGenerationConfirmation);
        Assert.True(failed.PreviousService!.ChangedCredential);
        var oldReview = failed.PreviousService.ReviewKey;
        credentials.SaveTextApiKey("synthetic-queue-key-C", address);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Minutes.QueueReviewedMeetingAsync(id, oldReview, partial));
        Assert.Empty(handler.Requests);
        credentials.SaveTextApiKey(FixtureKeyB, address);
        var review = (await host.Minutes.GetMeetingAsync(id)).Meeting.PreviousService!;
        if (partial)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.Minutes.QueueReviewedMeetingAsync(id, review.ReviewKey));
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.Minutes.QueueMeetingAsync(id, allowPartial: true));
            Assert.Empty(handler.Requests);
        }
        await host.Minutes.QueueReviewedMeetingAsync(id, review.ReviewKey, allowPartial: partial);
        await Until(async () => (await host.Minutes.GetMeetingAsync(id)).CurrentVersion is not null);
        Assert.Equal([FixtureKeyB], handler.Requests.ToArray());
        Assert.Equal("private receipt from A", repository.GetStep(original.Id, "long-extract-0001")!.Response);
        var replacement = Assert.Single(repository.GetJobs(), j => j.State == MinutesJobState.Completed);
        Assert.NotEqual(original.Id, replacement.Id);
        Assert.Equal(partial, replacement.AllowPartial);
        Assert.Equal(partial, (await host.Minutes.GetMeetingAsync(id)).CurrentVersion!.IsPartial);
        Assert.NotNull(replacement.CredentialBinding);
        Assert.Null(repository.GetStep(replacement.Id, "long-extract-0001"));
        credentials.SaveTextApiKey(FixtureKeyA, address);
        Assert.False((await host.Minutes.GetMeetingAsync(id)).Meeting.NeedsUpdate);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task An_irrelevant_glossary_and_split_toggle_keep_summary_rows_and_retry_attempts_current()
    {
        await using var host = new Host();
        var done = host.Seed(RecordingState.Completed);
        var pending = host.Seed(RecordingState.Completed);
        host.Generator.FinalFailure = source => source.MeetingId == pending ? new GenerationFailureException("offline failure") : null;
        await host.Start();
        await host.Minutes.QueueMeetingAsync(done);
        await host.Minutes.QueueMeetingAsync(pending);
        await Until(async () => (await host.Minutes.GetMeetingAsync(done)).CurrentVersion is not null &&
            (await host.Minutes.GetMeetingAsync(pending)).Meeting.CanRetryFailedMinutes);
        var original = (await host.Minutes.GetMeetingAsync(pending)).Meeting.ProcessingAttempt!;
        host.Settings.MinutesGlossary = "无关项目=其他写法";
        host.Settings.EnableLongMeetingSplit = true;
        host.Minutes.NotifySettingsChanged();
        await host.Restart();
        var rows = await host.Minutes.GetMeetingSummariesAsync();
        Assert.False(Assert.Single(rows, row => row.Id == done).NeedsUpdate);
        Assert.False((await host.Minutes.GetMeetingAsync(done)).Meeting.NeedsUpdate);
        var retry = Assert.Single(rows, row => row.Id == pending);
        Assert.True(retry.CanRetryFailedMinutes);
        Assert.Equal(original, retry.ProcessingAttempt);
        host.Generator.FinalFailure = null;
        Assert.Equal(1, await host.Minutes.RetryFailedMinutesAsync(new Dictionary<Guid, string> { [pending] = original }));
        await Until(async () => (await host.Minutes.GetMeetingAsync(pending)).CurrentVersion is not null);
        Assert.Equal(2, host.Generator.ExtractRequests);
        Assert.Equal(3, host.Generator.MeetingRequests);

        host.Settings.MinutesGlossary = "第一部分=首段";
        Assert.True((await host.Minutes.GetMeetingAsync(done)).Meeting.NeedsUpdate);
        Assert.True(Assert.Single(await host.Minutes.GetMeetingSummariesAsync(), row => row.Id == done).NeedsUpdate);
        Assert.Equal(3, host.Generator.MeetingRequests);
    }
}
