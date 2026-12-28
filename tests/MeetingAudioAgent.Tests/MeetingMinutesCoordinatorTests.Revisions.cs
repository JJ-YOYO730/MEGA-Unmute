using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Tests;

public sealed partial class MeetingMinutesCoordinatorTests
{
    [Fact]
    public async Task Reopen_imports_only_updated_sources_and_preserves_unrelated_manual_title()
    {
        await using var h = new Host();
        var first = h.Seed(RecordingState.Completed, name: "20261117_171200_first.wav");
        var second = h.Seed(RecordingState.Completed, name: "20261117_173500_second.wav");
        await h.Start();
        await h.Minutes.SetMeetingMetadataAsync(second, "保留人工标题", DateTimeOffset.Now, null);
        var before = h.Store.ReadSourceRevisions();
        var other = new SqliteRepository(h.Paths);
        var line = Assert.Single(other.GetUtterances(first));
        other.SaveUtterances([line with { EditedText = "更正后的内容" }]);
        var after = h.Store.ReadSourceRevisions();
        Assert.Equal(before[second], after[second]);
        Assert.NotEqual(before[first], after[first]);
        Assert.Equal(first, Assert.Single(other.GetRecordingTranscriptSnapshots(null, [first])).Recording.Id);
        Assert.Empty(other.GetRecordingTranscriptSnapshots(null, []));
        await h.Restart();
        Assert.Equal("更正后的内容", Assert.Single((await h.Minutes.GetMeetingAsync(first)).Source.Lines).Text);
        Assert.Equal("保留人工标题", (await h.Minutes.GetMeetingAsync(second)).Meeting.Title);
        Assert.Equal(0, h.Generator.MeetingRequests);
    }

    [Fact]
    public async Task Sqlite_change_cache_never_reuses_a_failed_load_or_a_value_across_commits()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start();
        using var cache = new SqliteReadCache<object>(h.Paths.DatabasePath);
        var one = cache.Read(() => new object());
        Assert.Same(one, cache.Read(() => new object()));
        using var db = SqliteDatabase.Open(h.Paths.DatabasePath);
        var before = h.Store.ReadSourceRevisions()[id];
        using (var tx = db.BeginTransaction())
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE utterances SET payload=payload";
            cmd.ExecuteNonQuery();
            tx.Rollback();
        }
        Assert.Same(one, cache.Read(() => new object()));
        Assert.Equal(before, h.Store.ReadSourceRevisions()[id]);
        h.Store.SaveChunk(Assert.Single(h.Store.GetChunks(id)) with { Error = "changed" });
        Assert.Throws<IOException>(() => cache.Read(() => throw new IOException("test")));
        Assert.NotSame(one, cache.Read(() => new object()));
    }

    [Fact]
    public async Task Summary_cache_refreshes_after_another_connection_updates_a_title()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "20261117_120000_fixture.wav");
        await h.Start();
        var day = new DateOnly(2026, 11, 17);
        Assert.Single((await h.Minutes.GetDayAsync(day)).Meetings);
        var other = new MeetingMinutesRepository(h.Paths);
        other.UpdateMeeting(id, m => m with { UserTitle = "新的标题" });
        Assert.Equal("新的标题", Assert.Single(await h.Minutes.GetMeetingSummariesAsync()).Title);
        Assert.Equal("新的标题", Assert.Single((await h.Minutes.GetDayAsync(day)).Meetings).Title);
        await h.Restart();
        Assert.Equal("新的标题", Assert.Single(await h.Minutes.GetMeetingSummariesAsync()).Title);
    }

    [Fact]
    public async Task Recovery_reads_latest_unfinished_attempt_and_only_exceptional_completed_chunks()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Transcribing, threeChunks: true);
        await h.Start();
        var chunks = h.Store.GetChunks(id);
        foreach (var chunk in chunks)
        {
            h.Store.SaveAttempt(new(Guid.NewGuid(), chunk.Id, 1, AttemptState.InFlight, DateTimeOffset.UtcNow));
            h.Store.SaveAttempt(new(Guid.NewGuid(), chunk.Id, 2, AttemptState.Completed, DateTimeOffset.UtcNow, HttpStatus: 200));
        }
        var attempts = h.Store.GetRecoveryAttempts(default);
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts, row => Assert.Equal(2, row.Attempt.Number));
        var done = chunks.Single(chunk => chunk.State == ChunkState.Completed);
        h.Store.SaveAttempt(new(Guid.NewGuid(), done.Id, 3, AttemptState.Completed, DateTimeOffset.UtcNow, HttpStatus: 400));
        Assert.Contains(h.Store.GetRecoveryAttempts(default), row => row.Attempt.Number == 3 && row.Chunk.Id == done.Id);
        Assert.Equal(id, Assert.Single(h.Store.GetRecoveryRecordings(RecordingState.Transcribing)).Id);
        Assert.Empty(h.Store.GetRecoveryRecordings(RecordingState.Preprocessing));
    }
}
