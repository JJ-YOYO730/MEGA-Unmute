using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class MicrophoneFilterTests : IAsyncLifetime
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("unmute-filter-");
    private readonly Guid _self = Guid.NewGuid();
    private readonly AppPaths _paths;
    private readonly SqliteRepository _store;
    private readonly AgentEngine _engine;

    public MicrophoneFilterTests()
    {
        _paths = new(_folder.FullName);
        _store = new(_paths);
        _store.Initialize();
        // Filter status must not ask for persons, audio or an ASR client.
        _engine = new(_paths, new(), _store, null!, null!, null!);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        _folder.Delete(recursive: true);
    }

    [Fact]
    public async Task UnchangedStartupAndReadOnlyPreviewFireNoWriteTriggers()
    {
        var (recording, _, _, _) = CreatePair();
        var empty = _store.SaveRecording(new(Guid.NewGuid(), "无过滤历史", null, null, "fixture", RecordingState.Completed));
        var first = await Read();
        Assert.True(first[recording.Id].Applied);
        Assert.Null(first[empty.Id].Requested);
        Assert.Null(first[empty.Id].Applied);
        Sql("""
            CREATE TRIGGER probe_insert BEFORE INSERT ON microphone_filter BEGIN SELECT RAISE(ABORT,'unexpected insert'); END;
            CREATE TRIGGER probe_update BEFORE UPDATE ON microphone_filter BEGIN SELECT RAISE(ABORT,'unexpected update'); END;
            """);
        var restart = await Read();
        Assert.Equal(first[recording.Id], restart[recording.Id]);
        Assert.Equal(first[empty.Id], restart[empty.Id]);
        _store.SaveRecording(recording with { MicrophoneSelfOnlyRequested = false });
        var preview = await Read(first, review: true);
        Assert.False(preview[recording.Id].Applied);
        Assert.Equal("当前为只读预览", preview[recording.Id].Lock);
        Assert.Equal(1, Sql("SELECT sum(applied) FROM microphone_filter"));
    }

    [Fact]
    public async Task OlderFilterTableKeepsItsRowsAndExtraColumnsAndGetsTheMissingView()
    {
        var (recording, _, _, _) = CreatePair();
        Sql($"""
            CREATE TABLE microphone_filter(recording_id TEXT PRIMARY KEY, requested INTEGER, applied INTEGER, reason TEXT, legacy TEXT);
            INSERT INTO microphone_filter VALUES('{recording.Id}',1,1,NULL,'保留');
            CREATE TABLE writes(id TEXT);
            CREATE TRIGGER probe_update AFTER UPDATE ON microphone_filter BEGIN INSERT INTO writes VALUES(NEW.recording_id); END;
            """);
        var current = await Read();
        Assert.Equal(0, Sql("SELECT count(*) FROM writes"));
        Assert.Equal(1, Sql("SELECT sum(recordings) FROM microphone_filter_counts WHERE requested=1 AND applied=1"));
        _store.SaveRecording(recording with { MicrophoneSelfOnlyRequested = false });
        var off = await Read(current);
        Assert.False(off[recording.Id].Enabled);
        Assert.False(off[recording.Id].Applied);
        Assert.Null(off[recording.Id].Reason);
        Assert.Equal(1, Sql("SELECT count(*) FROM writes"));
        Assert.Equal(1, Sql("SELECT count(*) FROM microphone_filter WHERE requested=0 AND applied=0 AND legacy='保留'"));
        _store.SaveRecording(recording);
        Assert.True((await Read(off))[recording.Id].Applied);
        Assert.Equal(2, Sql("SELECT count(*) FROM writes"));
    }

    [Fact]
    public async Task OnlyEditedRecordingLosesCachedEvidenceEvenIfCountsDidNotChange()
    {
        var (a, mic, _, _) = CreatePair();
        var (b, _, _, _) = CreatePair();
        var summaries = await _engine.GetRecordingsAsync();
        var initial = _engine.GetMicrophoneFilterFacts(summaries);
        var unchanged = _engine.GetMicrophoneFilterFacts(summaries);
        Assert.Same(initial[a.Id], unchanged[a.Id]);
        Assert.True(initial[a.Id].Applied);
        _store.SaveUtterances([mic with { ManualPersonId = null }]);
        var changed = _engine.GetMicrophoneFilterFacts(summaries);
        Assert.NotSame(initial[a.Id], changed[a.Id]);
        Assert.Same(initial[b.Id], changed[b.Id]);
        Assert.False(changed[a.Id].Applied);
        Assert.True(changed[a.Id].CannotVerifySelf);
        var noRows = _engine.GetMicrophoneFilterFacts([]);
        Assert.Empty(noRows);
        Assert.NotSame(initial[b.Id], _engine.GetMicrophoneFilterFacts(summaries)[b.Id]);
    }

    [Fact]
    public async Task ManualEditsVoiceRejectionAndRestoreReevaluateTheOriginalSafetyRule()
    {
        var (recording, mic, playback, _) = CreatePair();
        var summaries = await _engine.GetRecordingsAsync();
        async Task<MicrophoneFilter> Change(Utterance line)
        {
            _store.SaveUtterances([line]);
            var state = (await MicrophoneFilter.ReadAsync(_engine, _paths, summaries, false, []))[recording.Id];
            var speech = TranscriptSpeechProjection.Build(recording, _store.GetChunks(recording.Id), _store.GetUtterances(recording.Id));
            Assert.Equal(speech.MicrophoneFilterApplied, state.Applied);
            Assert.Equal(speech.MicrophoneFilterSafetyReason != null, state.SafetyBypassed);
            return state;
        }
        var echo = mic with { ManualPersonId = null, ConfirmedEchoOfUtteranceId = playback.Id };
        Assert.True((await Change(echo)).SafetyBypassed);
        Assert.False((await Change(echo with { EditedText = "人工修正" })).SafetyBypassed);
        Assert.False((await Change(echo with { MicrophoneFilterRestored = true })).SafetyBypassed);
        Assert.True((await Change(echo with { IsVerifiedWeakEcho = true })).Applied);
        var other = Guid.NewGuid();
        var matched = mic with { ManualPersonId = null, SuggestedPersonId = other, VerifiedMicrophonePersonId = other, MicrophoneSelfScore = .9f };
        Assert.True((await Change(matched)).SafetyBypassed);
        Assert.False((await Change(matched with { RejectedVoicePersonIds = [other] })).SafetyBypassed);
        Assert.True((await Change(matched with { SuggestedPersonId = _self, VerifiedMicrophonePersonId = _self })).Applied);
        Assert.True((await Change(mic)).Applied);
    }

    [Fact]
    public async Task ShortLowScoreAndPendingChannelAreNotEvidence()
    {
        var (recording, mic, _, computer) = CreatePair();
        _store.SaveUtterances([mic with { ManualPersonId = null, MicrophoneSelfScore = .08f }]);
        var shortTurn = (await Read())[recording.Id];
        Assert.False(shortTurn.Applied);
        Assert.Contains("无法核实本人发言", shortTurn.Reason);
        Assert.False(shortTurn.SafetyBypassed);
        _store.SaveRecording(recording with { State = RecordingState.Transcribing });
        _store.SaveChunk(computer with { State = ChunkState.Pending });
        var pending = (await Read())[recording.Id];
        Assert.Null(pending.Applied);
        Assert.Null(pending.Reason);
        Assert.Contains("正在转写", pending.Lock);
        _store.SaveUtterances([mic]);
        Assert.Null((await Read())[recording.Id].Applied);
        _store.SaveChunk(computer);
        Assert.True((await Read())[recording.Id].Applied);
    }

    [Fact]
    public async Task FailureReasonSurvivesProjectionAndIsClearedOnRecovery()
    {
        var (recording, mic, _, _) = CreatePair();
        _store.SaveRecording(recording with
        {
            SpeechProcessingNote = "本次未应用麦克风过滤。模型不可用，使用普通混合转写。"
        });
        _store.SaveUtterances([mic with { ManualPersonId = null }]);
        var failure = await Read();
        Assert.Equal("模型不可用、无法核实本人发言", failure[recording.Id].Reason);
        Assert.Equal("检查本地模型", failure[recording.Id].Action);
        _store.SaveRecording(recording);
        _store.SaveUtterances([mic]);
        var recovered = (await Read(failure))[recording.Id];
        Assert.True(recovered.Applied);
        Assert.Null(recovered.Reason);
        Assert.Null(recovered.Action);
        Assert.Equal(1, Sql("SELECT count(*) FROM microphone_filter WHERE reason IS NULL AND applied=1"));
    }

    [Fact]
    public async Task MixedOnlyAndRetiredAudioRetainTheirDistinctRecoveryActions()
    {
        var recording = _store.SaveRecording(new Recording(Guid.NewGuid(), "已混合", null, null, "fixture", RecordingState.Completed)
        {
            ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer,
            MicrophoneSelfOnlyRequested = true
        });
        _store.SaveChunk(Chunk(recording.Id, 0, AudioChannel.Mixed));
        var available = await Read(review: true);
        Assert.Equal("按声道重新转写", available[recording.Id].Action);
        Assert.Equal(0, Sql("SELECT count(*) FROM sqlite_master WHERE name='microphone_filter'"));
        _store.SaveRecording(recording with { AudioRetiredAtUtc = DateTimeOffset.UnixEpoch });
        var retired = (await Read(available))[recording.Id];
        Assert.Equal("本场是混合转写，无法过滤", retired.Reason);
        Assert.Null(retired.Action);
        Assert.Equal(1, Sql("SELECT count(*) FROM microphone_filter WHERE requested=1 AND applied=0"));
    }

    [Fact]
    public async Task CombinedRecordingUsesCompletePartsAndRechecksSegmentRequests()
    {
        var (first, _, _, _) = CreatePair();
        var (second, _, _, _) = CreatePair();
        var parent = _store.SaveRecording(new Recording(Guid.NewGuid(), "合并", null, null, "fixture", RecordingState.Completed)
        {
            SegmentRecordingIds = [first.Id, second.Id],
            ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer
        });
        var mixed = Chunk(parent.Id, 2, AudioChannel.Mixed) with { SourceRecordingId = second.Id };
        _store.SaveChunk(mixed);
        var previous = await Read();
        Assert.True(previous[parent.Id].Requested);
        _store.SaveRecording(first with { MicrophoneSelfOnlyRequested = false });
        _store.SaveRecording(second with { MicrophoneSelfOnlyRequested = false });
        var off = await Read(previous);
        Assert.False(off[parent.Id].Requested);
        var mic = Chunk(parent.Id, 0, AudioChannel.Microphone) with { SourceRecordingId = first.Id };
        _store.SaveChunk(mic);
        _store.SaveChunk(Chunk(parent.Id, 1, AudioChannel.Computer) with { SourceRecordingId = first.Id });
        _store.SaveUtterances([Line(mic) with { ManualPersonId = _self }]);
        var combined = (await Read(off))[parent.Id];
        Assert.True(combined.Applied);
        Assert.Equal("部分片段为混合转写或尚未完成", combined.Reason);
        Assert.Contains("合并录音", combined.Lock);
    }

    [Theory]
    [InlineData("DROP TRIGGER revision_utterances_UPDATE")]
    [InlineData("DELETE FROM recording_source_revisions")]
    public async Task MissingInvalidationDataNeverReusesCachedResults(string change)
    {
        var (recording, mic, _, _) = CreatePair();
        var summaries = await _engine.GetRecordingsAsync();
        var initial = _engine.GetMicrophoneFilterFacts(summaries);
        Assert.True(initial[recording.Id].Applied);
        Sql(change);
        _store.SaveUtterances([mic with { ManualPersonId = null }]);
        var current = _engine.GetMicrophoneFilterFacts(summaries);
        Assert.False(current[recording.Id].Applied);
        Assert.Null(current[recording.Id].Revision);
        Sql("DROP TABLE recording_source_revisions");
        Assert.False(_engine.GetMicrophoneFilterFacts(summaries)[recording.Id].Applied);
    }

    [Fact]
    public async Task StaleSummariesCannotExposeExcludedOrMissingRecordings()
    {
        var (recording, _, _, _) = CreatePair();
        var summaries = await _engine.GetRecordingsAsync();
        var initial = _engine.GetMicrophoneFilterFacts(summaries);
        Assert.True(initial[recording.Id].Applied);
        Sql($"INSERT INTO recording_exclusions VALUES('{recording.Id}',1,'{{}}')");
        Assert.Throws<KeyNotFoundException>(() => _engine.GetMicrophoneFilterFacts(summaries));
        var error = Assert.Throws<InvalidOperationException>(() => _engine.GetMicrophoneFilterFacts([summaries[0] with { Id = Guid.NewGuid() }]));
        Assert.Equal(AgentEngine.MissingTranscriptRecordingMessage, error.Message);
    }

    private async Task<Dictionary<Guid, MicrophoneFilter>> Read(Dictionary<Guid, MicrophoneFilter>? previous = null, bool review = false) =>
        await MicrophoneFilter.ReadAsync(_engine, _paths, await _engine.GetRecordingsAsync(), review, previous ?? []);

    private (Recording Recording, Utterance Mic, Utterance Remote, Chunk Computer) CreatePair()
    {
        var recording = _store.SaveRecording(new Recording(Guid.NewGuid(), "双轨测试", null, null, "fixture", RecordingState.Completed)
        {
            ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer,
            MicrophoneSelfOnlyRequested = true, MicrophoneSelfPersonId = _self
        });
        var left = Chunk(recording.Id, 0, AudioChannel.Microphone);
        var right = Chunk(recording.Id, 1, AudioChannel.Computer);
        _store.SaveChunk(left);
        _store.SaveChunk(right);
        var mic = Line(left) with { ManualPersonId = _self };
        var remote = Line(right);
        _store.SaveUtterances([mic, remote]);
        return (recording, mic, remote, right);
    }

    private Chunk Chunk(Guid recording, int index, AudioChannel lane) =>
        new(Guid.NewGuid(), recording, index, "fixture", "fixture", 0, 16000 * 5, 16000, "fixture", ChunkState.Completed)
        { Channel = lane, MicrophoneSelfPersonId = lane == AudioChannel.Microphone ? _self : null };

    private static Utterance Line(Chunk chunk) =>
        new(Guid.NewGuid(), chunk.RecordingId, chunk.Id, 0, "模拟发言", null, "speaker", 100, 950, 100, 950);

    private long Sql(string sql)
    {
        using var db = SqliteDatabase.Open(_paths.DatabasePath);
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
