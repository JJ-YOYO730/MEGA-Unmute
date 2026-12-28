using System.Text.Json;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Tests;

public sealed partial class MeetingMinutesCoordinatorTests
{
    [Fact]
    public async Task Minutes_projection_preserves_public_snapshots_manual_text_and_source_identity()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, threeChunks: true);
        var person = new PersonProfile(Guid.NewGuid(), "林工", 1, null);
        h.Voice.People = [person];
        var chunk = h.Store.GetChunks(id).Single(c => c.Index == 1);
        var rich = h.Store.GetUtterances(id).Single(u => u.ChunkId == chunk.Id) with
        {
            OriginalText = "PAB 旧值 \"10\" 📝",
            EditedText = "手工更正 25 ms\n第二行",
            OriginalSentenceText = "逐句原始字段 \"25\"",
            OriginalWordsJson = JsonSerializer.Serialize(new[] { new { text = new string('字', 20000) } }),
            ManualPersonId = person.Id, IdentitySource = IdentitySource.Manual, IsLocked = true,
            MeetingSpeakerNumber = 2, MeetingSpeakerKey = "cluster-2", VoiceConfirmationBasis = "manual-lines"
        };
        h.Store.SaveUtterances([rich]);
        var original = h.Store.ReadSourceRevisions()[id];
        var full = Assert.Single(await h.Engine.GetMeetingSourceSnapshotsAsync()).Recording;
        var projected = Assert.Single(h.Engine.GetMeetingSourceSnapshots(
            await h.Engine.GetMeetingPersonNamesAsync(default), default, forMinutesImport: true)).Recording;
        var expected = full with
        {
            Utterances = full.Utterances.Select(u => u with { OriginalSentenceText = null, OriginalWordsJson = null }).ToArray()
        };
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(projected));
        Assert.Equal(rich.OriginalWordsJson, full.Utterances[1].OriginalWordsJson);
        await h.Start();
        var detail = await h.Minutes.GetMeetingAsync(id);
        var middle = detail.Source.Lines[1];
        Assert.Equal((rich.Id, 1, rich.StartMs, rich.EndMs), (middle.UtteranceId, middle.ChunkIndex, middle.StartMs, middle.EndMs));
        Assert.Equal(rich.EditedText, middle.Text);
        Assert.Equal(person.Name, middle.Speaker);
        Assert.Equal("person:" + person.Id.ToString("N"), middle.SpeakerIdentity);
        Assert.Equal(original, h.Store.ReadSourceRevisions()[id]);
        var reopened = Assert.Single(h.Store.GetRecordingTranscriptSnapshots()).Utterances[1];
        Assert.Equal(rich.OriginalSentenceText, reopened.OriginalSentenceText);
        Assert.Equal(rich.OriginalWordsJson, reopened.OriginalWordsJson);
        await h.Minutes.SetMeetingMetadataAsync(id, "我的手工标题", null, null);
        await h.Minutes.DisposeAsync();
        var repository = new MeetingMinutesRepository(h.Paths);
        var (before, stamp) = repository.ReadForImport(id);
        var external = new SqliteRepository(h.Paths);
        external.SaveUtterances([rich with { OriginalWordsJson = "外部补齐的逐词材料", OriginalSentenceText = null }]);
        Assert.NotEqual(original, external.ReadSourceRevisions()[id]);
        await h.Start();
        var (after, latest) = repository.ReadForImport(id);
        Assert.Equal(stamp, latest);
        Assert.Equal(before!.Source.InputVersion, after!.Source.InputVersion);
        Assert.Equal("我的手工标题", after.UserTitle);
        Assert.Equal("外部补齐的逐词材料", Assert.Single(await h.Engine.GetMeetingSourceSnapshotsAsync()).Recording.Utterances[1].OriginalWordsJson);
        Assert.Equal(0, h.Generator.MeetingRequests);
    }

    [Fact]
    public async Task Minutes_projection_keeps_merged_speaker_exclusions_and_deduplicates_selected_recordings()
    {
        await using var h = new Host();
        var merged = h.Seed(RecordingState.Completed, threeChunks: true);
        var parts = new[] { h.Seed(RecordingState.Completed), h.Seed(RecordingState.Completed) };
        var hidden = h.Seed(RecordingState.Completed);
        var recording = h.Store.GetRecordings().Single(r => r.Id == merged);
        var start = DateTimeOffset.UtcNow;
        h.Store.SaveRecording(recording with
        {
            SegmentRecordingIds = parts,
            Capture = new(h.Settings.OutputDirectory, "会议", start, start.AddSeconds(3), false)
            {
                DingTalkSpeakerSamples = [new(300, false, null) { WrongOutputUntilMs = 800 }]
            }
        });
        var chunks = h.Store.GetChunks(merged);
        foreach (var chunk in chunks)
            h.Store.SaveChunk(chunk with { SourceRecordingId = parts[chunk.Index == 0 ? 0 : 1], MergedOrigin = MergedChunkOrigin.From("hash", chunk) });
        var first = chunks.Single(c => c.Index == 0);
        h.Store.SaveUtterances(h.Store.GetUtterances(merged).Select(u => u with
        {
            OriginalSentenceText = "合并前的原始语句", OriginalWordsJson = "合并前的词级信息"
        }));
        h.Store.SaveRecordingExclusions([RecordingExclusion.Filtered(hidden, start, "fixture")]);
        var db = h.Store;
        Assert.True(db.SetSpeakerExclusion(merged, $"chunk:{first.Id:N}:0", true, new Dictionary<Guid, string>()));
        var full = Assert.Single(db.GetRecordingTranscriptSnapshots(merged));
        var lean = Assert.Single(db.GetRecordingTranscriptSnapshots(null, [merged, hidden, merged], forMinutesImport: true));
        Assert.Equal(["中段", "尾段"], lean.Utterances.Select(u => u.DisplayText));
        Assert.Equal(full.SpeakerExclusionVersion, lean.SpeakerExclusionVersion);
        Assert.NotNull(lean.SpeakerExclusionVersion);
        Assert.NotNull(full.MeetingPageAttributionTimeline);
        Assert.NotNull(lean.MeetingPageAttributionTimeline);
        Assert.Equal(full.MeetingPageAttributionTimeline.Select(u => u.Id), lean.MeetingPageAttributionTimeline.Select(u => u.Id));
        Assert.All(lean.MeetingPageAttributionTimeline, u => Assert.Null(u.OriginalWordsJson));
        Assert.All(full.MeetingPageAttributionTimeline, u => Assert.Equal("合并前的词级信息", u.OriginalWordsJson));
        Assert.Empty(db.GetRecordingTranscriptSnapshots(hidden, forMinutesImport: true));
        Assert.Empty(db.GetRecordingTranscriptSnapshots(null, [], forMinutesImport: true));
        var result = Assert.Single(h.Engine.GetMeetingSourceSnapshots(new Dictionary<Guid, string>(), default,
            merged, forMinutesImport: true)).Recording;
        Assert.Null(result.MeetingPageAttributionTimeline);
        Assert.Null(result.Recording.Capture!.DingTalkSpeakerSamples);
        Assert.All(result.Chunks, c => Assert.Null(c.MergedOrigin));
        Assert.All(full.Chunks, c => Assert.NotNull(c.MergedOrigin));
        Assert.Equal(full.Utterances.Select(u => u.Id), result.Utterances.Select(u => u.Id));
    }

    [Theory]
    [InlineData("UTF-16le")]
    [InlineData("UTF-16be")]
    public async Task Minutes_projection_keeps_unicode_in_existing_utf16_databases(string encoding)
    {
        await using var h = new Host();
        var paths = new Core.Settings.AppPaths(Path.Combine(h.Paths.DataRoot, encoding));
        paths.EnsureDirectories();
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={paths.DatabasePath};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"PRAGMA encoding='{encoding}'; CREATE TABLE probe(i); DROP TABLE probe; PRAGMA encoding";
            Assert.Equal(encoding, cmd.ExecuteScalar());
        }
        var store = new SqliteRepository(paths);
        store.Initialize();
        var id = Guid.NewGuid();
        store.SaveRecording(new(id, "录音", "hash", "unused.wav", "asr", RecordingState.Completed));
        var chunk = new Chunk(Guid.NewGuid(), id, 0, "asr", "unused.wav", 0, 16000, 16000, "hash", ChunkState.Completed);
        store.SaveChunk(chunk);
        store.SaveUtterances([new(Guid.NewGuid(), id, chunk.Id, 0, "第一行 📝", null, "0", 0, 900, 0, 900, OriginalWordsJson: "原始")]);
        var line = Assert.Single(Assert.Single(store.GetRecordingTranscriptSnapshots(id, forMinutesImport: true)).Utterances);
        Assert.Equal("第一行 📝", line.OriginalText);
        Assert.Null(line.OriginalWordsJson);
        Assert.Equal("原始", Assert.Single(store.GetUtterances(id)).OriginalWordsJson);
    }

    [Fact]
    public async Task Minutes_projection_observes_only_committed_edits_and_honors_cancellation()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        using var db = SqliteDatabase.Open(h.Paths.DatabasePath);
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE utterances SET payload=json_set(payload,'$.EditedText','外部更正') WHERE recording_id=$id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        Assert.Equal(1, cmd.ExecuteNonQuery());
        string ReadLine() => Assert.Single(Assert.Single(h.Store.GetRecordingTranscriptSnapshots(null, [id],
            forMinutesImport: true)).Utterances).DisplayText;
        Assert.Equal("首段", ReadLine());
        tx.Commit();
        Assert.Equal("外部更正", ReadLine());
        Assert.Throws<OperationCanceledException>(() => h.Store.GetRecordingTranscriptSnapshots(null,
            forMinutesImport: true, ct: new CancellationToken(canceled: true)));
    }
}
