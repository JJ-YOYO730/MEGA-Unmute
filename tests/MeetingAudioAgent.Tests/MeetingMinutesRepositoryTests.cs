using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.TextProcessing;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Tests;

public sealed class MeetingMinutesRepositoryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "minutes-store-" + Guid.NewGuid());
    private AppPaths Paths => new(root);
    private MeetingMinutesRepository Open() { var store = new MeetingMinutesRepository(Paths); store.Initialize(); return store; }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Expired_orphan_is_reclaimed_but_live_holder_is_preserved(bool startup)
    {
        var store = Open();
        var job = store.EnsureJob(Job() with { State = MinutesJobState.Generating,
            StageStartedAtUtc = DateTimeOffset.UtcNow.AddHours(-1), OwnerProcessId = Environment.ProcessId });
        MeetingMinutesRepository.HoldJob(job.Id);
        try
        {
            if (startup) store.RecoverInterruptedJobs();
            Assert.Null(store.TryClaimNextJob());
            Assert.Equal(MinutesJobState.Generating, store.GetJob(job.Id)!.State);
        }
        finally { MeetingMinutesRepository.ReleaseJob(job.Id); }
        if (startup) store.RecoverInterruptedJobs();
        Assert.Equal(job.Id, store.TryClaimNextJob()!.Id);
    }

    [Fact]
    public async Task Invalid_response_is_retained_without_an_automatic_request()
    {
        var store = Open(); var job = store.EnsureJob(Job()); store.TryClaimNextJob();
        var checkpoint = new DurableGenerationCheckpoint(store, job.Id); var calls = 0;
        await checkpoint.GetOrRequestAsync("bad", "fp", _ => { calls++; return Task.FromResult("raw invalid response"); });
        await checkpoint.InvalidateAsync("bad");
        Assert.Equal("raw invalid response", store.GetStep(job.Id, "bad")!.Response);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Shared_database_opener_enables_WAL_and_fifteen_second_timeout()
    {
        var asr = new SqliteRepository(Paths); asr.Initialize(); Open();
        foreach (var path in new[] { Paths.DatabasePath, Paths.MeetingsDatabasePath })
        {
            using var connection = SqliteDatabase.Open(path);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode"; Assert.Equal("wal", command.ExecuteScalar());
            command.CommandText = "PRAGMA busy_timeout"; Assert.Equal(15000L, command.ExecuteScalar());
            Assert.Equal(15, command.CommandTimeout);
        }
    }

    [Fact]
    public void Independent_database_does_not_migrate_or_replace_the_ASR_database()
    {
        var asr = new SqliteRepository(Paths); asr.Initialize();
        var recording = new Recording(Guid.NewGuid(), "历史录音", "hash", "snapshot", "asr", RecordingState.Completed);
        asr.SaveRecording(recording); var before = File.ReadAllBytes(Paths.DatabasePath);
        Open(); Open();
        Assert.Equal(before, File.ReadAllBytes(Paths.DatabasePath));
        Assert.Equal(recording, new SqliteRepository(Paths).GetRecording(recording.Id));
        using var c = new SqliteConnection($"Data Source={Paths.DatabasePath};Pooling=false"); c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA user_version"; Assert.Equal(3L, cmd.ExecuteScalar());
        Assert.True(File.Exists(Paths.MeetingsDatabasePath));
    }

    [Fact]
    public async Task Unique_job_and_transaction_claim_prevent_duplicate_concurrent_work()
    {
        var first = Open(); var second = Open(); var seed = Job();
        var returned = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() =>
            (i % 2 == 0 ? first : second).EnsureJob(seed with { Id = Guid.NewGuid() }))));
        Assert.Single(returned.Select(j => j.Id).Distinct()); Assert.Single(first.GetJobs());
        var claims = await Task.WhenAll(Task.Run(first.TryClaimNextJob), Task.Run(second.TryClaimNextJob));
        Assert.Single(claims, j => j is not null);
    }

    [Theory]
    [InlineData("extract-0001", true)]
    [InlineData("extract-0001-task-retry", false)]
    [InlineData("day-extract-0002", false)]
    [InlineData("day-merge-2-0001", true)]
    [InlineData("long-extract-0002", true)]
    [InlineData("long-merge-0001", false)]
    public async Task Rejected_receipt_blocks_recovery_until_manual_retry_and_preserves_successful_steps(string key, bool startup)
    {
        var store = Open();
        var job = store.EnsureJob(Job() with
        {
            Kind = key.StartsWith("day-", StringComparison.Ordinal) ? MinutesJobKind.Day : MinutesJobKind.Meeting,
            State = MinutesJobState.Generating, StageStartedAtUtc = DateTimeOffset.UtcNow.AddHours(-1)
        });
        var calls = 0;
        Task<string> Request(CancellationToken _) => Task.FromResult(++calls == 1 ? "malformed" : "replacement");
        var checkpoint = new DurableGenerationCheckpoint(store, job.Id);
        await checkpoint.GetOrRequestAsync("saved", "first", _ => Task.FromResult("evidence"));
        await checkpoint.GetOrRequestAsync(key, "second", Request);
        await checkpoint.InvalidateAsync(key); // Simulate interruption before the job is marked failed.
        var rejected = store.GetStep(job.Id, key)!;
        Assert.Equal(CheckpointState.Invalid, rejected.State);
        Assert.NotNull(rejected.Error);

        var reopened = Open();
        if (startup) reopened.RecoverInterruptedJobs();
        Assert.Null(reopened.TryClaimNextJob());
        var recovered = reopened.GetJob(job.Id)!;
        Assert.Equal(MinutesJobState.Failed, recovered.State);
        Assert.Contains("手动重试", recovered.Error);
        var resumed = new DurableGenerationCheckpoint(reopened, job.Id);
        Assert.Equal("malformed", await resumed.GetOrRequestAsync(key, "second", Request));
        await Assert.ThrowsAsync<GenerationFailureException>(() => resumed.GetOrRequestAsync(key, "changed", Request));
        Assert.Equal(rejected, reopened.GetStep(job.Id, key));
        Assert.Equal(1, calls);

        reopened.RetryJob(job.Id);
        Assert.Equal(job.Id, reopened.TryClaimNextJob()!.Id);
        Assert.Equal("evidence", await resumed.GetOrRequestAsync("saved", "first", Request));
        Assert.Equal("replacement", await resumed.GetOrRequestAsync(key, "second", Request));
        Assert.Equal("replacement", await resumed.GetOrRequestAsync(key, "second", Request));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Restart_preserves_uncertainty_and_manual_retry_reuses_all_other_steps()
    {
        var store = Open(); var job = store.EnsureJob(Job()); store.TryClaimNextJob();
        var checkpoint = new DurableGenerationCheckpoint(store, job.Id); var calls = 0;
        await checkpoint.GetOrRequestAsync("saved", "one", _ => { calls++; return Task.FromResult("evidence"); });
        store.BeginStep(job.Id, "unknown", "two", out var started); Assert.True(started);
        var reopened = Open(); reopened.RecoverInterruptedJobs();
        Assert.Equal(MinutesJobState.Uncertain, reopened.GetJob(job.Id)!.State); Assert.Null(reopened.TryClaimNextJob());
        var recovered = new DurableGenerationCheckpoint(reopened, job.Id);
        await Assert.ThrowsAsync<GenerationFailureException>(() => recovered.GetOrRequestAsync("unknown", "two", _ => { calls++; return Task.FromResult("new"); }));
        Assert.Equal(1, calls);
        reopened.RetryJob(job.Id); Assert.NotNull(reopened.TryClaimNextJob());
        await recovered.GetOrRequestAsync("saved", "one", _ => { calls++; return Task.FromResult("wrong"); });
        await recovered.GetOrRequestAsync("unknown", "two", _ => { calls++; return Task.FromResult("new"); });
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Unsent_canceled_step_can_resume_and_uses_earlier_saved_responses()
    {
        var store = Open(); var job = store.EnsureJob(Job()); store.TryClaimNextJob();
        var checkpoint = new DurableGenerationCheckpoint(store, job.Id);
        await checkpoint.GetOrRequestAsync("saved", "one", _ => Task.FromResult("evidence"));
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAsync<TextRequestNotSentException>(() => checkpoint.GetOrRequestAsync("extract-0001", "two", token =>
        {
            cancel.Cancel();
            throw new TextRequestNotSentException(token);
        }, cancel.Token));
        var unsent = store.GetStep(job.Id, "extract-0001")!;
        Assert.Equal(CheckpointState.Invalid, unsent.State);
        Assert.Null(unsent.Error);

        store.RecoverInterruptedJob(job.Id);
        Assert.Equal(MinutesJobState.Queued, store.GetJob(job.Id)!.State);
        Assert.NotNull(store.TryClaimNextJob());
        Assert.Equal("evidence", await checkpoint.GetOrRequestAsync("saved", "one", _ => Task.FromResult("wrong")));
        Assert.Equal("new response", await checkpoint.GetOrRequestAsync("extract-0001", "two", _ => Task.FromResult("new response")));
    }

    [Fact]
    public async Task Two_checkpoint_instances_cannot_send_the_same_step_twice()
    {
        var store = Open(); var job = store.EnsureJob(Job()); store.TryClaimNextJob();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var calls = 0;
        var first = new DurableGenerationCheckpoint(store, job.Id).GetOrRequestAsync("same", "fingerprint", async _ =>
        { Interlocked.Increment(ref calls); entered.SetResult(); await release.Task; return "done"; });
        await entered.Task;
        try
        {
            var second = new DurableGenerationCheckpoint(Open(), job.Id);
            await Assert.ThrowsAsync<GenerationFailureException>(() => second.GetOrRequestAsync("same", "fingerprint", _ => { Interlocked.Increment(ref calls); return Task.FromResult("duplicate"); }));
        }
        finally { release.SetResult(); }
        await first; Assert.Equal(1, calls);
    }

    [Fact]
    public void Generated_version_is_adopted_atomically_and_manual_history_and_confirmations_survive_reopen()
    {
        var store = Open(); var meetingId = Guid.NewGuid(); var source = Source(meetingId);
        store.SaveMeeting(new(meetingId, "fixture", null, null, null, null, source, RecordingState.Completed, false));
        var firstJob = store.EnsureJob(Job() with { Target = meetingId.ToString() });
        var artifact = MinutesTestData.Artifact(source);
        var first = new MinutesVersion(Guid.NewGuid(), meetingId, DateTimeOffset.UtcNow, "input", "config", "template", artifact);
        store.SaveGeneratedVersion(firstJob, first);
        var question = Assert.Single(store.GetQuestions(meetingId)); store.SetQuestionConfirmed(question.Id, true);
        var edited = store.SaveManualVersion(meetingId, artifact, 0, DateTimeOffset.UtcNow, first.Id);
        Assert.Throws<InvalidOperationException>(() => store.SaveManualVersion(meetingId, artifact, 0, DateTimeOffset.UtcNow, first.Id));
        var nextJob = store.EnsureJob(Job() with { JobKey = "next", Target = meetingId.ToString(), InputVersion = "new-input" });
        var next = first with { Id = Guid.NewGuid(), InputVersion = "new-input" }; store.SaveGeneratedVersion(nextJob, next);
        var reopened = Open(); Assert.Equal(next.Id, reopened.GetMeeting(meetingId)!.CurrentVersionId);
        Assert.Null(reopened.GetMeeting(meetingId)!.CandidateVersionId); Assert.Equal(3, reopened.GetVersions(meetingId).Count);
        Assert.True(Assert.Single(reopened.GetQuestions(meetingId)).Confirmed);
        reopened.UseVersion(meetingId, edited.Id);
        reopened.SaveGeneratedVersion(nextJob, next with { Id = Guid.NewGuid() }); // A replay cannot overwrite a later restore.
        Assert.Equal(edited.Id, reopened.GetMeeting(meetingId)!.CurrentVersionId);
        Assert.Equal(3, reopened.GetVersions(meetingId).Count);
        Assert.True(Assert.Single(reopened.GetQuestions(meetingId)).Confirmed);
    }

    [Fact]
    public async Task Reader_snapshot_keeps_the_current_pointer_and_history_consistent_during_generation()
    {
        var writer = Open();
        var reader = Open();
        var id = Guid.NewGuid();
        var source = Source(id);
        var artifact = MinutesTestData.Artifact(source);
        writer.SaveMeeting(new(id, "fixture", null, null, null, null, source, RecordingState.Completed, false));
        Save(0);

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = Task.Run(async () =>
        {
            await start.Task;
            for (var index = 1; index <= 16; index++) Save(index);
        });
        var reading = Task.Run(async () =>
        {
            await start.Task;
            for (var index = 0; index < 48; index++)
            {
                var snapshot = reader.ReadMeetingWithVersions(id);
                Assert.Equal(snapshot.Versions[0].Id, snapshot.Meeting.CurrentVersionId);
            }
        });
        start.SetResult();
        await Task.WhenAll(writing, reading);
        Assert.Equal(17, reader.ReadMeetingWithVersions(id).Versions.Count);

        void Save(int index)
        {
            var job = writer.EnsureJob(Job() with { Target = id.ToString(), JobKey = $"replacement-{index}" });
            writer.SaveGeneratedVersion(job, new(Guid.NewGuid(), id, DateTimeOffset.UtcNow, "input", "config", "template", artifact));
        }
    }

    [Fact]
    public void ASR_snapshot_orders_first_middle_last_and_uses_local_edits_without_rerunning_ASR()
    {
        var asr = new SqliteRepository(Paths); asr.Initialize(); var id = Guid.NewGuid();
        asr.SaveRecording(new(id, "fixture", "hash", "snapshot", "config", RecordingState.Completed));
        foreach (var index in new[] { 2, 0, 1 })
        {
            var chunk = new Chunk(Guid.NewGuid(), id, index, "config", "unused.wav", index * 16000, 16000, 16000, "hash", ChunkState.Completed);
            asr.SaveChunk(chunk);
            asr.SaveUtterances([new(Guid.NewGuid(), id, chunk.Id, 0, "original " + index, "edited " + index,
                "0", index * 1000, (index + 1) * 1000, 0, 1000)]);
        }
        var snapshot = Assert.Single(asr.GetRecordingTranscriptSnapshots());
        Assert.Equal(new[] { 0, 1, 2 }, snapshot.Chunks.Select(c => c.Index));
        Assert.Equal(new[] { "edited 0", "edited 1", "edited 2" }, snapshot.Utterances.Select(u => u.DisplayText));
        Assert.Empty(asr.GetAttempts());
    }

    [Fact]
    public void Question_confirmation_follows_content_and_evidence_not_model_order_or_number()
    {
        var store = Open(); var id = Guid.NewGuid(); var source = Source(id);
        store.SaveMeeting(new(id, "fixture", null, null, null, null, source, RecordingState.Completed, false));
        var artifact = MinutesTestData.Artifact(source);
        void Adopt(params EvidencePoint[] questions)
        {
            var job = store.EnsureJob(Job() with { JobKey = Guid.NewGuid().ToString(), Target = id.ToString() });
            var version = new MinutesVersion(Guid.NewGuid(), id, DateTimeOffset.UtcNow, "input", "config", "template",
                artifact with { Auxiliary = artifact.Auxiliary with { Questions = questions } });
            store.SaveGeneratedVersion(job, version); store.UseVersion(id, version.Id);
        }
        Adopt(new("U1", "确认接口", ["line-1"]), new("U2", "确认期限", ["line-2"]));
        var original = store.GetQuestions(id).Single(q => q.Text == "确认接口"); store.SetQuestionConfirmed(original.Id, true);
        Adopt(new("U1", "确认期限", ["line-2"]), new("U9", "确认接口", ["line-1"]));
        Assert.True(store.GetQuestions(id).Single(q => q.IsCurrent && q.Text == "确认接口").Confirmed);
        Assert.False(store.GetQuestions(id).Single(q => q.IsCurrent && q.Text == "确认期限").Confirmed);
        Assert.Equal(original.Id, store.GetQuestions(id).Single(q => q.IsCurrent && q.Text == "确认接口").Id);
        Adopt(new("U9", "完全不同的新问题", ["line-1"]), new("U1", "确认接口", ["line-2"]));
        Assert.All(store.GetQuestions(id).Where(q => q.IsCurrent), q => Assert.False(q.Confirmed));
        var historical = store.GetQuestions(id).Single(q => q.Id == original.Id);
        Assert.True(historical.Confirmed); Assert.False(historical.IsCurrent);
        Assert.Equal(4, store.GetQuestions(id).Count);
    }

    [Fact]
    public void Stale_editor_cannot_overwrite_another_adopted_version_with_the_same_edit_revision()
    {
        var store = Open(); var id = Guid.NewGuid(); var source = Source(id);
        store.SaveMeeting(new(id, "fixture", null, null, null, null, source, RecordingState.Completed, false));
        var artifact = MinutesTestData.Artifact(source);
        var firstJob = store.EnsureJob(Job() with { Target = id.ToString() });
        var first = new MinutesVersion(Guid.NewGuid(), id, DateTimeOffset.UtcNow, "input", "config", "template", artifact);
        store.SaveGeneratedVersion(firstJob, first);
        var secondJob = store.EnsureJob(Job() with { Target = id.ToString(), JobKey = "second" });
        var second = first with { Id = Guid.NewGuid() }; store.SaveGeneratedVersion(secondJob, second); store.UseVersion(id, second.Id);
        Assert.Equal(0, first.EditRevision); Assert.Equal(0, second.EditRevision);
        Assert.Throws<InvalidOperationException>(() => store.SaveManualVersion(id, artifact, 0, DateTimeOffset.UtcNow, first.Id));
        Assert.Equal(second.Id, store.GetMeeting(id)!.CurrentVersionId); Assert.Equal(2, store.GetVersions(id).Count);
    }

    private static MinutesJob Job() => new(Guid.NewGuid(), MinutesJobKind.Meeting, Guid.NewGuid().ToString(), "same-job-key",
        MinutesJobState.Queued, "input", "config", "template", "{}", "{}", DateTimeOffset.UtcNow);
    internal static MeetingTranscript Source(Guid id) => new(id, "fixture", null, null, 3000, "Asia/Shanghai", true,
        "全部完成", "input", [new("line-1", Guid.NewGuid(), 0, 0, 0, 1000, "甲", "Manual", "需要确认这件事", true)]);
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(root)) Directory.Delete(root, true); }
}

internal static class MinutesTestData
{
    public static MinutesArtifact Artifact(MeetingTranscript source)
    {
        var summary = string.Join("；", source.Lines.Select(l => l.Text));
        var data = JsonSerializer.Serialize(new
        {
            title = "会议纪要", date = "", meta = "",
            board = new { title = "", summary = Array.Empty<string>(), cardsTitle = "", cards = Array.Empty<object>(), tableTitle = "", columns = Array.Empty<string>(), rows = Array.Empty<object>() },
            lead = summary, topics = Array.Empty<object>(), flow = (object?)null, chapters = Array.Empty<object>(),
            decisions = Array.Empty<object>(), actions = Array.Empty<object>(), quotes = Array.Empty<object>()
        });
        var ids = source.Lines.Take(1).Select(l => l.Id).ToArray();
        var aux = new MeetingAuxiliary("会议纪要", summary, [new("highlight-1", summary, ids)], [new("question-1", "需要确认", ids)]);
        return ApprovedMinutesTemplate.Rebuild(data, source, aux);
    }
}
