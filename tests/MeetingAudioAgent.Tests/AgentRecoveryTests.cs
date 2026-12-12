using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
namespace MeetingAudioAgent.Tests;
public sealed class AgentRecoveryTests
{
    [Fact] public async Task Scan_never_sends_and_completed_chunks_and_local_edits_are_reused()
    {
        await using var h=new Host();await h.Engine.InitializeAsync();await h.Engine.ScanAsync();Assert.Equal(0,h.Asr.Count);
        var r=Assert.Single(await h.Engine.GetRecordingsAsync());await h.Engine.EnqueueAsync([r.Id]);await Until(async()=> (await h.Engine.GetRecordingsAsync()).Single().State==RecordingState.Completed);
        Assert.Equal(1,h.Asr.Count);var doc=await h.Engine.GetTranscriptAsync(r.Id);var u=Assert.Single(doc.Utterances);var person=Guid.NewGuid();
        await h.Engine.UpdateTextAsync(u.Id,"local edit");await h.Engine.AssignPersonAsync([u.Id],person,true);await h.Engine.RematchAsync(r.Id);await h.Engine.EnqueueAsync([r.Id]);await Task.Delay(300);
        u=Assert.Single((await h.Engine.GetTranscriptAsync(r.Id)).Utterances);Assert.Equal("local edit",u.DisplayText);Assert.Equal(person,u.PersonId);Assert.True(u.IsLocked);Assert.Equal(1,h.Asr.Count);
    }
    [Fact] public async Task Growing_discovered_file_remains_one_candidate_until_ready()
    {
        await using var h=new Host();h.Settings.StableSeconds=120;await h.Engine.InitializeAsync();await h.Engine.ScanAsync();var first=Assert.Single(await h.Engine.GetRecordingsAsync());
        WavePcm.Write(h.File,new(16000,1,16,new byte[64000]));await h.Engine.ScanAsync();Assert.Equal(first.Id,Assert.Single(await h.Engine.GetRecordingsAsync()).Id);Assert.Equal(0,h.Asr.Count);
    }

    [Fact]
    public async Task Unchanged_intake_skips_database_writes_and_state_notifications()
    {
        await using var h = new Host();
        h.Store.Initialize();
        var notifications = 0;
        h.Engine.StateChanged += (_, _) => notifications++;
        Assert.Equal(1, (await h.Engine.ScanAsync()).Ready);
        Assert.Equal(1, notifications);

        using var observer = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = h.Paths.DatabasePath,
            Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        observer.Open();
        using var version = observer.CreateCommand();
        version.CommandText = "PRAGMA data_version";
        var before = version.ExecuteScalar();

        Assert.Equal(1, (await h.Engine.ScanAsync()).Ready);
        Assert.Equal(1, (await h.Engine.ScanImportedDirectoryAsync(Path.GetDirectoryName(h.File)!)).Ready);
        Assert.Equal(before, version.ExecuteScalar());
        Assert.Equal(1, notifications);
        Assert.Equal(0, h.Asr.Count);
    }

    [Fact]
    public async Task Changed_import_alias_requires_confirmation_after_the_linked_recording_was_sent()
    {
        await using var h = new Host();
        // Establish the explicit-import alias before the startup scan can discover it.
        h.Store.Initialize();
        await h.Engine.ScanAsync();
        var original = Assert.Single(h.Store.GetRecordings());
        var imported = Path.Combine(h.Root, "archive");
        Directory.CreateDirectory(imported);
        var alias = Path.Combine(imported, "alias.wav");
        File.Copy(h.File, alias);
        h.Settings.InputDirectories.Add(imported);
        var import = await h.Engine.ScanImportedDirectoryAsync(imported);
        Assert.Equal(1, import.Duplicates);
        Assert.Contains(h.Store.GetSources(original.Id), source => source.Path == alias && source.ImportedContentAlias);

        await h.Engine.InitializeAsync();
        await h.Engine.EnqueueAsync([original.Id]);
        await Until(() => Task.FromResult(h.Store.GetRecording(original.Id).State == RecordingState.Completed));

        h.Settings.AutoProcessNewRecordings = true;
        var data = new byte[64000];
        new Random(80).NextBytes(data);
        WavePcm.Write(alias, new(16000, 1, 16, data));
        await h.Engine.ScanAsync();

        var revision = Assert.Single(h.Store.GetRecordings(), recording => recording.Id != original.Id);
        Assert.Equal(RecordingState.WaitingConfirmation, revision.State);
        await h.Engine.ConfirmCompletedAsync(revision.Id);
        Assert.Equal(RecordingState.Ready, h.Store.GetRecording(revision.Id).State);
        Assert.Equal(RecordingState.Completed, h.Store.GetRecording(original.Id).State);
        Assert.Equal(1, h.Asr.Count);
    }

    [Fact] public async Task Duplicate_files_waiting_then_ready_merge_into_one_recording_and_two_sources()
    {
        await using var h=new Host();h.Settings.StableSeconds=120;File.Copy(h.File,Path.Combine(Path.GetDirectoryName(h.File)!,"archive-copy.wav"));await h.Engine.InitializeAsync();await h.Engine.ScanAsync();Assert.Equal(2,(await h.Engine.GetRecordingsAsync()).Count);
        h.Settings.StableSeconds=0;await h.Engine.ScanAsync();var recording=Assert.Single(await h.Engine.GetRecordingsAsync());Assert.Equal(2,h.Store.GetSources(recording.Id).Count);Assert.Equal(0,h.Asr.Count);
    }
    [Fact]
    public async Task Import_stabilizes_old_audio_without_sending_and_keeps_ready_snapshot_after_restart()
    {
        await using var h = new Host();
        h.Settings.StableSeconds = 120;
        h.Settings.AutoProcessNewRecordings = true;
        File.SetLastWriteTimeUtc(h.File, DateTime.UtcNow.AddDays(-1));
        await h.Engine.InitializeAsync();
        await h.Engine.ScanAsync();
        var waiting = Assert.Single(await h.Engine.GetRecordingsAsync());
        Assert.Equal(RecordingState.WaitingStable, waiting.State);
        await h.Engine.ScanImportedDirectoryAsync(Path.GetDirectoryName(h.File)!);
        var ready = Assert.Single(await h.Engine.GetRecordingsAsync());
        Assert.Equal(waiting.Id, ready.Id);
        Assert.Equal(RecordingState.Ready, ready.State);
        Assert.True(File.Exists(ready.SnapshotPath));
        Assert.Equal(0, h.Asr.Count);
        await h.Engine.DisposeAsync();
        h.Engine = new(h.Paths, h.Settings, h.Store, new AudioService(h.Paths, h.Settings), h.Asr, h.Voice);
        await h.Engine.InitializeAsync();
        await h.Engine.ScanAsync();
        Assert.Equal(RecordingState.Ready, Assert.Single(await h.Engine.GetRecordingsAsync()).State);
        Assert.Equal(0, h.Asr.Count);
    }

    [Fact]
    public async Task Manual_merge_orders_three_captures_and_copies_transcript_and_metadata_without_ASR()
    {
        await using var h = new Host();
        h.Store.Initialize();
        var root = Path.Combine(h.Root, "capture");
        var start = new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.FromHours(8));
        var first = SeedMergePart(h, "一", 1, capture: new(root, "复盘", start, start.AddSeconds(1), false));
        var second = SeedMergePart(h, "二", 2, capture: new(root.ToUpperInvariant(), "二", start.AddSeconds(121), start.AddSeconds(122), true));
        var third = SeedMergePart(h, "三", 3, capture: new(root, "三", start.AddSeconds(280), start.AddSeconds(281), false));
        var ids = new[] { first.Id, second.Id, third.Id };
        Assert.Equal(ids, h.Engine.GetManualMergeOrder([third.Id, first.Id, second.Id, first.Id]));
        var merged = await h.Engine.CombineRecordingsAsync([third.Id, first.Id, second.Id, first.Id]);
        Assert.Equal(ids, merged.SegmentRecordingIds);
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("manual-merge:" + string.Join(':', ids.Select(id => id.ToString("N")))));
        Assert.Equal("merged-" + Convert.ToHexString(hash), merged.ContentHash);
        Assert.Equal(merged.Id, (await h.Engine.CombineRecordingsAsync([second.Id, third.Id, first.Id])).Id);
        Assert.Equal(4, h.Store.GetRecordings().Count);
        Assert.Equal(RecordingState.Completed, merged.State);
        Assert.Equal(123_000, merged.DurationMs);
        Assert.Equal(new CaptureMetadata(root, "复盘（合并录音）", start, start.AddSeconds(281), true), h.Store.GetRecording(merged.Id).Capture);
        Assert.All(ids, id => Assert.Equal(merged.Id, h.Store.GetRecording(id).CombinedRecordingId));
        var copied = (await h.Engine.GetTranscriptAsync(merged.Id)).Utterances;
        Assert.Equal(new long?[] { 100, 121_100, 122_100 }, copied.Select(u => u.StartMs));
        Assert.Equal(new long?[] { 800, 121_800, 122_800 }, copied.Select(u => u.EndMs));
        Assert.All(copied, u => Assert.Equal(100, u.LocalStartMs));
        Assert.All(ids, id => Assert.Equal(100, Assert.Single(h.Store.GetUtterances(id)).StartMs));
        Assert.Equal(0, h.Asr.Count);
        Assert.Equal(3, h.Engine.GetTranscriptPlaybackTracks(merged.Id).Count);
    }

    [Fact]
    public async Task Manual_merge_resolves_source_filename_clock_and_stitches_ready_and_completed_overlap()
    {
        await using var h = new Host();
        h.Store.Initialize();
        var first = SeedMergePart(h, "已改名", 1, sourceName: "20261125_120000.wav");
        var second = SeedMergePart(h, "20261125_120000.500_插话", 2, RecordingState.Ready);
        var merged = await h.Engine.CombineRecordingsAsync([second.Id, first.Id]);
        Assert.Equal(new[] { first.Id, second.Id }, merged.SegmentRecordingIds);
        var chunks = h.Store.GetChunks(merged.Id);
        Assert.Equal(new long[] { 0, 1000 }, chunks.Select(c => c.StartMs));
        Assert.Equal(new[] { ChunkState.Completed, ChunkState.Pending }, chunks.Select(c => c.State));
        Assert.Equal("已改名", Assert.Single(h.Store.GetUtterances(merged.Id)).OriginalText);
        Assert.Equal(RecordingState.Ready, merged.State);
        Assert.Null(h.Store.GetRecording(merged.Id).Capture);
        Assert.Equal(0, h.Asr.Count);
    }

    [Fact]
    public async Task Manual_merge_uses_durable_creation_for_order_and_tied_or_legacy_rows_keep_selection_order()
    {
        await using var h = new Host();
        h.Store.Initialize();
        var date = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        var first = SeedMergePart(h, "a", 1, createdAt: date);
        var second = SeedMergePart(h, "b", 2, createdAt: date.AddMinutes(1));
        var tied = SeedMergePart(h, "c", 3, createdAt: date);
        Assert.Equal(date, h.Store.SaveRecording(first with { CreatedAt = date.AddDays(1) }).CreatedAt);
        System.IO.File.Delete(first.SnapshotPath!);
        Assert.Equal(new[] { first.Id, second.Id }, h.Engine.GetManualMergeOrder([second.Id, first.Id]));
        Assert.Equal(new[] { tied.Id, first.Id }, h.Engine.GetManualMergeOrder([tied.Id, first.Id]));
        var merged = await h.Engine.CombineRecordingsAsync([second.Id, first.Id]);
        Assert.Equal(2000, merged.DurationMs);
        using (var db = SqliteDatabase.Open(h.Paths.DatabasePath))
        using (var legacy = db.CreateCommand())
        {
            legacy.CommandText = "UPDATE recordings SET payload=json_remove(payload,'$.CreatedAt')";
            legacy.ExecuteNonQuery();
        }
        Assert.Null(h.Store.SaveRecording(first).CreatedAt);
        Assert.Equal(new[] { second.Id, first.Id }, h.Engine.GetManualMergeOrder([second.Id, first.Id]));
    }

    [Fact]
    public async Task Manual_merge_rejects_duplicate_only_merged_inactive_and_non_library_parts()
    {
        await using var h = new Host();
        h.Store.Initialize();
        var first = SeedMergePart(h, "a", 1);
        var second = SeedMergePart(h, "b", 2);
        var merged = await h.Engine.CombineRecordingsAsync([first.Id, second.Id]);
        async Task Reject(Guid[] ids, string message) => Assert.Contains(message,
            (await Assert.ThrowsAsync<InvalidOperationException>(() => h.Engine.CombineRecordingsAsync(ids))).Message);
        await Reject([], "至少");
        await Reject([first.Id, first.Id], "至少");
        await Reject([merged.Id, first.Id], "合并录音");
        foreach (var state in new[] { RecordingState.Transcribing, RecordingState.WaitingStable, RecordingState.Failed })
        {
            h.Store.SaveRecording(second with { State = state });
            await Reject([first.Id, second.Id], "就绪");
        }
        h.Store.SaveRecording(second with { ContentHash = null });
        await Reject([first.Id, second.Id], "就绪");
        h.Store.SaveRecording(second);
        h.Store.SaveRecordingExclusions([new RecordingExclusion(second.Id, RecordingVisibility.RecentlyDeleted, DateTimeOffset.UtcNow)]);
        await Reject([first.Id, second.Id], "录音库");
        Assert.Equal(3, h.Store.GetRecordings().Count);
    }

    [Fact]
    public async Task Deleting_a_manual_merge_keeps_the_original_needed_by_another_parent()
    {
        await using var h = new Host();
        h.Store.Initialize();
        var root = Path.Combine(h.Root, "capture");
        var start = DateTimeOffset.UtcNow;
        var shared = SeedMergePart(h, "a", 1, capture: new(root, "a", start, start.AddSeconds(1), false));
        var second = SeedMergePart(h, "b", 2, capture: new(root, "b", start.AddMinutes(1), start.AddMinutes(1).AddSeconds(1), false));
        var third = SeedMergePart(h, "c", 3, capture: new(h.Root, "c", start.AddMinutes(2), start.AddMinutes(2).AddSeconds(1), false));
        var keep = await h.Engine.CombineRecordingsAsync([shared.Id, second.Id]);
        var remove = await h.Engine.CombineRecordingsAsync([third.Id, shared.Id]);
        Assert.Null(h.Store.GetRecording(remove.Id).Capture);
        await h.Engine.DeleteRecordingsAsync([remove.Id], recycleImportedAudio: false);
        Assert.Equal(RecordingVisibility.Library, h.Engine.GetRecordingVisibility(shared.Id));
        Assert.Equal(keep.Id, h.Store.GetRecording(shared.Id).CombinedRecordingId);
        await h.Engine.PermanentlyDeleteRecordingAsync(remove.Id);
        Assert.Equal(keep.Id, h.Store.GetRecording(shared.Id).CombinedRecordingId);
        Assert.Equal(2, h.Engine.GetTranscriptPlaybackTracks(keep.Id).Count);
        Assert.Equal(2, (await h.Engine.GetTranscriptAsync(keep.Id)).Utterances.Count);
        Assert.Single(h.Store.GetUtterances(shared.Id));
    }

    [Fact]
    public async Task Manual_merge_on_downgrade_rejects_only_shared_segment_cascades_before_audio_is_recycled()
    {
        await using var h = new Host();
        h.Store.Initialize();
        var a = SeedMergePart(h, "a", 1);
        var b = SeedMergePart(h, "b", 2);
        var c = SeedMergePart(h, "c", 3);
        var ordinary = await h.Engine.CombineRecordingsAsync([a.Id, b.Id]);
        using var connection = SqliteDatabase.Open(h.Paths.DatabasePath, readOnly: true);
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE type='trigger' AND name IN ('protect_shared_merge_segment','reassign_purged_merge_owner')";
        Assert.Equal(0L, query.ExecuteScalar());
        var overlapping = await h.Engine.CombineRecordingsAsync([a.Id, c.Id]);
        Assert.Equal(2L, query.ExecuteScalar());
        query.CommandText = "PRAGMA user_version";
        Assert.Equal(3L, query.ExecuteScalar());

        static RecordingExclusion Deleted(Guid id, Guid group) =>
            new(id, RecordingVisibility.RecentlyDeleted, DateTimeOffset.UtcNow) { DeletionGroup = group };
        // 0.31.7–0.31.9 write the parent and every original before recycling any files.
        var failure = Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => h.Store.SaveRecordingExclusions(
            [Deleted(ordinary.Id, ordinary.Id), Deleted(b.Id, ordinary.Id), Deleted(a.Id, ordinary.Id)]));
        Assert.Contains("此分段被多场合并会议共用", failure.Message);
        Assert.Empty(h.Store.GetRecordingExclusions());
        Assert.All(new[] { ordinary.Id, overlapping.Id }, id => Assert.Equal(2, h.Engine.GetTranscriptPlaybackTracks(id).Count));

        var d = SeedMergePart(h, "d", 4);
        var e = SeedMergePart(h, "e", 5);
        var independent = await h.Engine.CombineRecordingsAsync([d.Id, e.Id]);
        h.Store.SaveRecordingExclusions([Deleted(independent.Id, independent.Id), Deleted(d.Id, independent.Id), Deleted(e.Id, independent.Id)]);
        Assert.Equal(3, h.Store.GetRecordingExclusions().Count);
    }

    [Fact]
    public async Task Manual_merge_on_downgrade_reassigns_surviving_library_segments_when_deleted_parents_are_purged()
    {
        await using var h = new Host();
        h.Store.Initialize();
        var a = SeedMergePart(h, "a", 1);
        var b = SeedMergePart(h, "b", 2);
        var c = SeedMergePart(h, "c", 3);
        var pair = await h.Engine.CombineRecordingsAsync([a.Id, b.Id]);
        var trio = await h.Engine.CombineRecordingsAsync([a.Id, b.Id, c.Id]);
        await h.Engine.DeleteRecordingsAsync([pair.Id, trio.Id], recycleImportedAudio: false);
        var owner = h.Store.GetRecording(a.Id).CombinedRecordingId!.Value;
        var remaining = owner == pair.Id ? trio.Id : pair.Id;

        // Legacy purge removes the parent row without repairing the child's queue-owner pointer.
        h.Store.PurgeRecordingRows(owner, []);
        Assert.All(new[] { a.Id, b.Id }, id => Assert.Equal(remaining, h.Store.GetRecording(id).CombinedRecordingId));
        h.Store.PurgeRecordingRows(remaining, []);
        foreach (var id in new[] { a.Id, b.Id })
        {
            Assert.Null(h.Store.GetRecording(id).CombinedRecordingId);
            Assert.Equal(RecordingVisibility.Library, h.Engine.GetRecordingVisibility(id));
            Assert.Single((await h.Engine.GetTranscriptAsync(id)).Utterances);
        }
    }

    [Fact]
    public async Task Manual_merge_overlapping_groups_can_be_deleted_together_without_dangling_owners()
    {
        await using var h = new Host();
        h.Store.Initialize();
        var a = SeedMergePart(h, "a", 1);
        var b = SeedMergePart(h, "b", 2);
        var c = SeedMergePart(h, "c", 3);
        var pair = await h.Engine.CombineRecordingsAsync([a.Id, b.Id]);
        var trio = await h.Engine.CombineRecordingsAsync([a.Id, b.Id, c.Id]);
        await h.Engine.DeleteRecordingsAsync([pair.Id], recycleImportedAudio: false);
        Assert.Contains("恢复", (await Assert.ThrowsAsync<InvalidOperationException>(() => h.Engine.CombineRecordingsAsync([a.Id, b.Id]))).Message);
        await h.Engine.RestoreRecordingAsync(pair.Id);
        await h.Engine.DeleteRecordingsAsync([trio.Id, pair.Id], recycleImportedAudio: false);
        await h.Engine.PermanentlyDeleteRecordingAsync(pair.Id);
        Assert.All(new[] { a.Id, b.Id }, id => Assert.Equal(trio.Id, h.Store.GetRecording(id).CombinedRecordingId));
        await h.Engine.PermanentlyDeleteRecordingAsync(trio.Id);
        Assert.All(new[] { a.Id, b.Id }, id =>
        {
            Assert.Null(h.Store.GetRecording(id).CombinedRecordingId);
            Assert.Equal(RecordingVisibility.Library, h.Engine.GetRecordingVisibility(id));
        });
        Assert.Null(h.Store.FindRecording(c.Id));
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("hidden")]
    [InlineData("chunk")]
    [InlineData("source")]
    public async Task Manual_merge_validates_original_inputs_after_preparation_in_the_write_transaction(string change)
    {
        await using var h = new Host();
        h.Store.Initialize();
        var completed = SeedMergePart(h, "20261125_090000-first", 1);
        var ready = SeedMergePart(h, "20261125_090100-next", 2, RecordingState.Ready);
        var other = new SqliteRepository(h.Paths);
        await h.Engine.DisposeAsync();
        var audio = new InterleavedMergeAudio(new AudioService(h.Paths, h.Settings), () =>
        {
            switch (change)
            {
                case "queued": other.SaveRecording(ready with { State = RecordingState.Queued }); break;
                case "hidden": other.SaveRecordingExclusions([new(ready.Id, RecordingVisibility.RecentlyDeleted, DateTimeOffset.UtcNow)]); break;
                case "chunk": other.SaveChunk(other.GetChunks(completed.Id).Single() with { SampleCount = 8000 }); break;
                case "source":
                    var source = other.GetSources(ready.Id).Single();
                    other.SaveRecording(ready, source with { LastWriteUtc = source.LastWriteUtc.AddSeconds(1) });
                    break;
            }
        });
        h.Engine = new(h.Paths, h.Settings, h.Store, audio, h.Asr, h.Voice);
        Assert.Contains("已变化", (await Assert.ThrowsAsync<InvalidOperationException>(
            () => h.Engine.CombineRecordingsAsync([completed.Id, ready.Id]))).Message);
        Assert.Equal(2, h.Store.GetRecordings().Count);
        Assert.Null(h.Store.GetRecording(completed.Id).CombinedRecordingId);
    }

    private sealed class InterleavedMergeAudio(IAudioService inner, Action afterPrepare) : IAudioService
    {
        public async Task<IReadOnlyList<Chunk>> PrepareAsync(Recording recording, CancellationToken ct = default)
        {
            var chunks = await inner.PrepareAsync(recording, ct);
            afterPrepare();
            return chunks;
        }
    }

    private static Recording SeedMergePart(Host h, string name, byte seed, RecordingState state = RecordingState.Completed,
        CaptureMetadata? capture = null, string? sourceName = null, DateTimeOffset? createdAt = null)
    {
        var path = Path.Combine(h.Root, "input", sourceName ?? seed + ".wav");
        var pcm = new byte[32000]; pcm[0] = seed;
        WavePcm.Write(path, new(16000, 1, 16, pcm));
        var source = SourceSnapshot.CaptureVersion(path, true);
        var recording = new Recording(Guid.NewGuid(), name, source.Sha256, path, "merge-fixture", state,
            DurationMs: 1000) { Capture = capture, CreatedAt = createdAt };
        recording = h.Store.SaveRecording(recording, source);
        if (state == RecordingState.Completed)
        {
            var chunk = new Chunk(Guid.NewGuid(), recording.Id, 0, recording.ConfigVersion, path, 0, 16000, 16000,
                source.Sha256!, ChunkState.Completed);
            h.Store.SaveChunk(chunk);
            h.Store.SaveUtterances([new(Guid.NewGuid(), recording.Id, chunk.Id, 0, name, null, "0", 100, 800, 100, 800)]);
        }
        return recording;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Combining_continuations_reuses_completed_transcripts_and_preserves_clock_offsets(bool bothCompleted)
    {
        await using var h = new Host();
        var folder = Path.GetDirectoryName(h.File)!;
        var firstPath = Path.Combine(folder, "20261117_090000_需求评审第1段.wav");
        var secondPath = Path.Combine(folder, "20261117_090009_需求评审第2段.wav");
        File.Move(h.File, firstPath);
        var pcm = new byte[64000];
        pcm[0] = 1;
        WavePcm.Write(secondPath, new(16000, 1, 16, pcm));
        await h.Engine.InitializeAsync();
        await h.Engine.ScanAsync();
        var suggested = Assert.Single(await h.Engine.GetContinuationSuggestionsAsync());
        Assert.True(suggested.NumberedParts);
        Assert.Equal(8000, suggested.GapMs);
        var ids = new[] { suggested.FirstId, suggested.SecondId };
        await h.Engine.EnqueueAsync(bothCompleted ? ids : [ids[0]]);
        await Until(() => Task.FromResult(h.Store.GetRecording(ids[0]).State == RecordingState.Completed
            && (!bothCompleted || h.Store.GetRecording(ids[1]).State == RecordingState.Completed)));
        var before = h.Asr.Count;
        var original = Assert.Single(h.Store.GetUtterances(ids[0]));
        var person = Guid.NewGuid();
        await h.Engine.AssignPersonAsync([original.Id], person, true);
        var combined = await h.Engine.CombineContinuationAsync(suggested);
        Assert.Equal(2, combined.SegmentCount);
        Assert.Equal(ids, h.Store.GetRecording(combined.Id).SegmentRecordingIds);
        Assert.Equal(combined.Id, (await h.Engine.CombineContinuationAsync(suggested)).Id);
        Assert.Empty(await h.Engine.GetContinuationSuggestionsAsync());
        Assert.Equal(before, h.Asr.Count);
        Assert.Equal(3, (await h.Engine.GetRecordingsAsync()).Count);
        Assert.All(ids, id => Assert.Equal(combined.Id, h.Store.GetRecording(id).CombinedRecordingId));
        Assert.Equal(11_000, combined.DurationMs);
        if (!bothCompleted)
        {
            Assert.Equal(RecordingState.Ready, combined.State);
            await h.Engine.EnqueueAsync([ids[1], combined.Id, ids[0]]);
            await Until(() => Task.FromResult(h.Store.GetRecording(combined.Id).State == RecordingState.Completed));
            Assert.Equal(RecordingState.Ready, h.Store.GetRecording(ids[1]).State);
        }
        Assert.Equal(2, h.Asr.Count);
        var joined = await h.Engine.GetTranscriptAsync(combined.Id);
        Assert.Equal(ids, h.Store.GetChunks(combined.Id).Select(chunk => chunk.SourceRecordingId.GetValueOrDefault()));
        Assert.Equal(new long?[] { 0, 9000 }, joined.Utterances.Select(line => line.StartMs));
        Assert.Equal(person, joined.Utterances[0].ManualPersonId);
        Assert.Equal(original.Id, Assert.Single(h.Store.GetUtterances(ids[0])).Id);
    }

    [Fact]
    public async Task Same_root_capture_continuation_uses_receipt_clock_and_results_directory()
    {
        await using var h = new Host();
        await h.Engine.InitializeAsync();
        var archive = Path.Combine(h.Root, "capture");
        var firstStart = new DateTimeOffset(2026, 11, 17, 23, 59, 58, 300, TimeSpan.FromHours(8));
        var secondStart = firstStart.AddMilliseconds(4_600);
        var first = Seed("需求接口评审第1段", firstStart, 11, interrupted: true);
        var second = Seed("需求接口评审第2段", secondStart, 23, interrupted: false);

        var suggestion = Assert.Single(await h.Engine.GetContinuationSuggestionsAsync());
        Assert.True(suggestion.NumberedParts);
        Assert.Equal(firstStart, suggestion.FirstStartUtc);
        Assert.Equal(secondStart, suggestion.SecondStartUtc);
        Assert.Equal(3_600, suggestion.GapMs);
        var combined = await h.Engine.CombineContinuationAsync(suggestion);

        var recording = h.Store.GetRecording(combined.Id);
        Assert.Equal(new[] { first, second }, recording.SegmentRecordingIds);
        Assert.NotNull(recording.Capture);
        Assert.Equal(firstStart, recording.Capture.StartedAt);
        Assert.Equal(secondStart.AddSeconds(1), recording.Capture.EndedAt);
        Assert.Equal(archive, recording.Capture.ArchiveRoot);
        Assert.True(recording.Capture.Interrupted);
        Assert.Equal(5600, recording.DurationMs);
        Assert.Equal(new long?[] { 100, 4_700 }, (await h.Engine.GetTranscriptAsync(combined.Id)).Utterances.Select(line => line.StartMs));
        Assert.Single(Directory.GetFiles(recording.Capture.ResultsDirectory, "原始转写稿.md", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(h.Settings.OutputDirectory));
        Assert.Equal(0, h.Asr.Count);

        Guid Seed(string title, DateTimeOffset start, byte seed, bool interrupted)
        {
            var id = Guid.NewGuid();
            var name = $"{start:yyyyMMdd_HHmmss}_capture_{id:N}.mp3";
            var path = Path.Combine(archive, "原始录音", start.ToString("yyyy-MM-dd"), Path.ChangeExtension(name, ".wav"));
            var pcm = new byte[32_000];
            pcm[2] = seed;
            WavePcm.Write(path, new(16_000, 1, 16, pcm));
            var source = SourceSnapshot.CaptureVersion(path, true);
            h.Store.SaveRecording(new(id, name, source.Sha256, path, "capture-fixture", RecordingState.Completed, DurationMs: 1000)
            {
                Capture = new(archive, title, start, start.AddSeconds(1), interrupted),
                ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer
            }, source);
            var chunk = new Chunk(Guid.NewGuid(), id, 0, "capture-fixture", path, 0, 16_000, 16_000, source.Sha256!, ChunkState.Completed);
            h.Store.SaveChunk(chunk);
            h.Store.SaveUtterances([new(Guid.NewGuid(), id, chunk.Id, 0, title, null, "0", 100, 900, 100, 900)]);
            return id;
        }
    }

    [Theory]
    [InlineData("手动录音", false)]
    [InlineData("wemeetapp 会议", false)]
    [InlineData("需求接口评审", true)]
    public void Captured_continuation_requires_a_specific_title_and_common_archive(string title, bool differentRoot)
    {
        var start = DateTimeOffset.UnixEpoch.AddHours(8);
        var firstRoot = Path.Combine(Path.GetTempPath(), "capture-a");
        var secondRoot = differentRoot ? Path.Combine(Path.GetTempPath(), "capture-b") : firstRoot;
        var first = Part(firstRoot, start);
        var second = Part(secondRoot, start.AddSeconds(5));

        Assert.Null(RecordingContinuations.CheckGap(first, second, 1000, 1000));

        RecordingContinuations.Part Part(string root, DateTimeOffset time)
        {
            var recording = new Recording(Guid.NewGuid(), "irrelevant-stem.mp3", null, null, "capture-fixture", RecordingState.Ready)
            {
                Capture = new(root, title, time, time.AddSeconds(1), false)
            };
            return RecordingContinuations.Identify(recording, Path.Combine(root, recording.Name), "Asia/Shanghai")!;
        }
    }

    [Fact]
    public async Task Continuation_detection_excludes_conflicting_titles_and_long_gaps()
    {
        await using var h = new Host();
        var folder = Path.GetDirectoryName(h.File)!;
        File.Move(h.File, Path.Combine(folder, "20261117_090000_需求评审.wav"));
        foreach (var (name, seed) in new[] { ("20261117_090003_进度检查.wav", 1), ("20261117_093500_进度检查.wav", 2) })
        {
            var data = new byte[64000];
            data[0] = (byte)seed;
            WavePcm.Write(Path.Combine(folder, name), new(16000, 1, 16, data));
        }
        await h.Engine.InitializeAsync();
        await h.Engine.ScanAsync();
        Assert.Empty(await h.Engine.GetContinuationSuggestionsAsync());
        Assert.Equal(0, h.Asr.Count);
    }

    [Fact]
    public void Restart_hint_requires_close_clock_times_short_first_part_and_much_longer_second_part()
    {
        const string firstName = "20261118_110743_Meeting_飞书会议.mp3";
        const string secondName = "20261118_111235_Meeting_需求评审.mp3";
        var recording = new Recording(Guid.NewGuid(), firstName, "one", null, "fixture", RecordingState.Ready);
        var folder = Path.GetTempPath();
        var first = RecordingContinuations.Identify(recording, Path.Combine(folder, firstName), "Asia/Shanghai")!;
        var second = RecordingContinuations.Identify(recording with { Id = Guid.NewGuid(), Name = secondName }, Path.Combine(folder, secondName), "Asia/Shanghai")!;
        var suggestion = RecordingContinuations.CheckGap(first, second, 212_060, 1_431_760);
        Assert.NotNull(suggestion);
        Assert.True(suggestion.RestartTiming);
        Assert.Equal(79_940, suggestion.GapMs);
        Assert.Null(RecordingContinuations.CheckGap(first, second, 212_060, 212_060));
        Assert.Null(RecordingContinuations.CheckGap(first, second, 100_000, 1_431_760));
    }
    [Fact]
    public async Task Completed_transcript_is_automatically_exported_and_edits_refresh_without_cloud()
    {
        await using var h = new Host();
        await h.Engine.InitializeAsync();
        await h.Engine.ScanAsync();
        var recording = Assert.Single(await h.Engine.GetRecordingsAsync());
        await h.Engine.EnqueueAsync([recording.Id]);

        var output = h.Settings.OutputDirectory;
        await Until(() => Task.FromResult(Directory.Exists(output) &&
            Directory.EnumerateFiles(output, "原始转写稿.md", SearchOption.AllDirectories).Any()));
        var textFile = Assert.Single(Directory.GetFiles(output, "*", SearchOption.AllDirectories));
        Assert.EndsWith("原始转写稿.md", textFile);

        var utterance = Assert.Single((await h.Engine.GetTranscriptAsync(recording.Id)).Utterances);
        await h.Engine.UpdateTextAsync(utterance.Id, "updated locally");
        Assert.Contains("updated locally", File.ReadAllText(textFile));
        foreach (var format in new[] { ExportFormat.Json, ExportFormat.Markdown, ExportFormat.Srt, ExportFormat.Txt })
        {
            var file = Path.Combine(h.Paths.DataRoot, $"edited.{format}");
            await h.Engine.ExportAsync(recording.Id, format, file);
            Assert.Contains("updated locally", File.ReadAllText(file));
        }
        Assert.Equal(1, h.Asr.Count);
    }
    [Fact] public async Task Enabled_auto_processing_only_sends_new_files_after_initial_scan()
    {
        await using var h=new Host();h.Settings.AutoProcessNewRecordings=true;h.Settings.ScanIntervalSeconds=2;await h.Engine.InitializeAsync();await h.Engine.ScanAsync();await Task.Delay(200);Assert.Equal(0,h.Asr.Count);
        var second=Path.Combine(Path.GetDirectoryName(h.File)!,"new.wav");var bytes=new byte[64000];new Random(123).NextBytes(bytes);WavePcm.Write(second,new(16000,1,16,bytes));
        await Until(()=>Task.FromResult(h.Asr.Count==1));await Until(async()=>(await h.Engine.GetRecordingsAsync()).Any(r=>r.Name=="new.wav"&&r.State==RecordingState.Completed));Assert.Equal(1,h.Asr.Count);
    }
    [Fact] public async Task New_recording_waiting_for_stability_retains_auto_eligibility_after_restart()
    {
        await using var h=new Host();h.Settings.AutoProcessNewRecordings=true;await h.Engine.InitializeAsync();await h.Engine.ScanAsync();
        h.Settings.StableSeconds=120;var file=Path.Combine(Path.GetDirectoryName(h.File)!,"after-baseline.wav");var bytes=new byte[64000];new Random(27).NextBytes(bytes);WavePcm.Write(file,new(16000,1,16,bytes));await h.Engine.ScanAsync();
        Assert.Equal(RecordingState.WaitingStable,(await h.Engine.GetRecordingsAsync()).Single(r=>r.Name=="after-baseline.wav").State);await h.Engine.DisposeAsync();
        var clock=new ManualClock();h.Engine=new(h.Paths,h.Settings,h.Store,new AudioService(h.Paths,h.Settings),h.Asr,h.Voice,clock);await h.Engine.InitializeAsync();await h.Engine.ScanAsync();clock.Now+=TimeSpan.FromSeconds(121);await h.Engine.ScanAsync();
        await Until(async()=>(await h.Engine.GetRecordingsAsync()).Any(r=>r.Name=="after-baseline.wav"&&r.State==RecordingState.Completed));Assert.Equal(1,h.Asr.Count);
    }
    [Fact] public async Task Offline_new_recording_is_discovered_after_restart_without_auto_sending_initial_history()
    {
        await using var h=new Host();h.Settings.AutoProcessNewRecordings=true;await h.Engine.InitializeAsync();await h.Engine.ScanAsync();Assert.Equal(0,h.Asr.Count);await h.Engine.DisposeAsync();
        var file=Path.Combine(Path.GetDirectoryName(h.File)!,"offline-new.wav");var bytes=new byte[64000];new Random(73).NextBytes(bytes);WavePcm.Write(file,new(16000,1,16,bytes));h.Engine=new(h.Paths,h.Settings,h.Store,new AudioService(h.Paths,h.Settings),h.Asr,h.Voice);await h.Engine.InitializeAsync();await h.Engine.ScanAsync();
        await Until(async()=>(await h.Engine.GetRecordingsAsync()).Any(r=>r.Name=="offline-new.wav"&&r.State==RecordingState.Completed));Assert.Equal(1,h.Asr.Count);Assert.Equal(RecordingState.Ready,(await h.Engine.GetRecordingsAsync()).Single(r=>r.Name=="fixture.wav").State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Strict_completion_queues_new_recordings_and_keeps_existing_history(bool marker)
    {
        await using var host = new Host();
        host.Settings.CompletionPolicy = CompletionPolicy.Strict;
        host.Settings.AutoProcessNewRecordings = true;
        await host.Engine.InitializeAsync();
        await host.Engine.ScanAsync();
        var history = Assert.Single(await host.Engine.GetRecordingsAsync());
        await host.Engine.ConfirmCompletedAsync(history.Id);
        var fresh = Path.Combine(Path.GetDirectoryName(host.File)!, "new.wav");
        WavePcm.Write(fresh, new(16000, 1, 16, new byte[64000]));
        await host.Engine.ScanAsync();
        var latest = (await host.Engine.GetRecordingsAsync()).Single(recording => recording.Name == "new.wav");
        Assert.Equal(RecordingState.WaitingConfirmation, latest.State);
        Assert.Equal(SourceSnapshot.CaptureVersion(fresh).LastWriteUtc, latest.SourceModifiedUtc);

        if (marker)
        {
            var version = SourceSnapshot.CaptureVersion(fresh, true);
            AtomicFile.WriteAllText(fresh + host.Settings.CompletionMarkerSuffix, System.Text.Json.JsonSerializer.Serialize(version));
            await host.Engine.ScanAsync();
        }
        else await host.Engine.ConfirmCompletedAsync(latest.Id);

        await Until(() => Task.FromResult(host.Store.GetRecording(latest.Id).State == RecordingState.Completed));
        Assert.Equal(RecordingState.Ready, host.Store.GetRecording(history.Id).State);
        Assert.Equal(1, host.Asr.Count);
    }

    [Fact]
    public async Task Turning_on_automation_does_not_send_existing_ready_backlog()
    {
        await using var host = new Host();
        await host.Engine.InitializeAsync();
        await host.Engine.ScanAsync();
        var backlog = Path.Combine(Path.GetDirectoryName(host.File)!, "ready-backlog.wav");
        WavePcm.Write(backlog, new(16000, 1, 16, new byte[64000]));
        await host.Engine.ScanAsync();
        host.Settings.AutoProcessNewRecordings = true;
        await host.Engine.ScanAsync();
        await Task.Delay(250);

        Assert.All(await host.Engine.GetRecordingsAsync(), recording => Assert.Equal(RecordingState.Ready, recording.State));
        Assert.Equal(0, host.Asr.Count);
    }
    [Fact] public async Task Adding_a_different_input_directory_does_not_auto_upload_its_existing_history()
    {
        await using var h=new Host();h.Settings.AutoProcessNewRecordings=true;await h.Engine.InitializeAsync();await h.Engine.ScanAsync();
        var other=Path.Combine(h.Root,"other-input");Directory.CreateDirectory(other);var bytes=new byte[64000];new Random(91).NextBytes(bytes);WavePcm.Write(Path.Combine(other,"other-history.wav"),new(16000,1,16,bytes));h.Settings.InputDirectories.Add(other);await h.Engine.ScanAsync();await Task.Delay(400);
        Assert.Equal(0,h.Asr.Count);Assert.Equal(RecordingState.Ready,(await h.Engine.GetRecordingsAsync()).Single(r=>r.Name=="other-history.wav").State);
    }
    sealed class ManualClock:TimeProvider{public DateTimeOffset Now=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Now;}
    [Fact] public async Task Revised_source_after_prior_send_waits_for_explicit_new_version_confirmation()
    {
        await using var h=new Host();await h.Engine.InitializeAsync();await h.Engine.ScanAsync();var r=Assert.Single(await h.Engine.GetRecordingsAsync());await h.Engine.EnqueueAsync([r.Id]);await Until(async()=>(await h.Engine.GetRecordingsAsync()).Single().State==RecordingState.Completed);
        h.Settings.AutoProcessNewRecordings=true;var bytes=new byte[64000];new Random(99).NextBytes(bytes);WavePcm.Write(h.File,new(16000,1,16,bytes));await h.Engine.ScanAsync();await Task.Delay(500);
        Assert.Equal(1,h.Asr.Count);var current=(await h.Engine.GetRecordingsAsync()).Single(x=>x.Id!=r.Id);Assert.Equal(RecordingState.WaitingConfirmation,current.State);Assert.Single(h.Store.GetAttempts());
        await h.Engine.ConfirmCompletedAsync(current.Id);Assert.Equal(RecordingState.Ready,(await h.Engine.GetRecordingsAsync()).Single(x=>x.Id==current.Id).State);Assert.Equal(1,h.Asr.Count);
    }
    [Fact] public async Task Inflight_without_saved_response_becomes_uncertain_and_needs_explicit_resend()
    {
        await using var h=new Host();h.Store.Initialize();var (r,c)=h.Seed();h.Store.SaveAttempt(new(Guid.NewGuid(),c.Id,1,AttemptState.InFlight,DateTimeOffset.UtcNow));h.Store.SaveChunk(c with{State=ChunkState.Requesting});await h.Engine.InitializeAsync();
        Assert.Equal(ChunkState.Uncertain,Assert.Single(h.Store.GetChunks()).State);await h.Engine.ResolveUncertainAsync(c.Id,false);await Task.Delay(250);Assert.Equal(0,h.Asr.Count);
        await h.Engine.ResolveUncertainAsync(c.Id,true);await Until(()=>Task.FromResult(h.Store.GetChunks()[0].State==ChunkState.Completed));Assert.Equal(1,h.Asr.Count);Assert.Equal(2,h.Store.GetAttempts(c.Id).Count);
    }

    [Fact]
    public async Task Explicit_chunk_resend_survives_restart_without_sending_other_chunks_in_an_uncertain_recording()
    {
        await using var host = new Host();
        host.Settings.InputDirectories.Clear();
        host.Store.Initialize();
        var (recording, first) = host.Seed();
        var other = first with { Id = Guid.NewGuid(), Index = 1, StartSample = 16000 };
        var pending = first with { Id = Guid.NewGuid(), Index = 2, StartSample = 32000 };
        host.Store.SaveChunk(other);
        host.Store.SaveChunk(pending);
        foreach (var chunk in new[] { first, other })
            host.Store.SaveAsrCheckpoint(chunk with { State = ChunkState.Uncertain, Error = "结果不确定" },
                new Attempt(Guid.NewGuid(), chunk.Id, 1, AttemptState.Uncertain, DateTimeOffset.UtcNow));
        host.Engine.Pause();
        await host.Engine.InitializeAsync();
        await host.Engine.ResolveUncertainAsync(other.Id, false);
        await host.Engine.ResolveUncertainAsync(first.Id, true);
        Assert.Equal(RecordingState.Uncertain, host.Store.GetRecording(recording.Id).State);
        Assert.True(host.Store.GetChunk(first.Id).ManualRetryRequested);
        Assert.Equal(0, host.Asr.Count);
        await host.Engine.DisposeAsync();

        var response = new TaskCompletionSource<AsrResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Asr.Respond = (_, ct) => response.Task.WaitAsync(ct);
        host.Engine = new(host.Paths, host.Settings, host.Store, new AudioService(host.Paths, host.Settings), host.Asr, host.Voice);
        await host.Engine.InitializeAsync();
        await Until(() => Task.FromResult(host.Asr.Count == 1));
        var inProgress = Assert.Single(await host.Engine.GetRecordingsAsync());
        Assert.Equal(RecordingState.Uncertain, inProgress.State);
        Assert.NotNull(inProgress.Progress);
        Assert.Equal(ChunkState.Requesting, host.Store.GetChunk(first.Id).State);
        response.SetResult(new AsrResponse(200, Host.Response));

        await Until(() => Task.FromResult(host.Store.GetChunk(first.Id).State == ChunkState.Completed));
        var finished = Assert.Single(await host.Engine.GetRecordingsAsync());
        Assert.Equal(RecordingState.Uncertain, finished.State);
        Assert.Null(finished.Progress);
        Assert.False(host.Store.GetChunk(first.Id).ManualRetryRequested);
        Assert.Equal(ChunkState.Uncertain, host.Store.GetChunk(other.Id).State);
        Assert.Equal(ChunkState.Pending, host.Store.GetChunk(pending.Id).State);
        Assert.Equal(2, host.Store.GetAttempts(first.Id).Count);
        Assert.Single(host.Store.GetAttempts(other.Id));
        Assert.Empty(host.Store.GetAttempts(pending.Id));
        Assert.Equal(1, host.Asr.Count);
    }
    private const string NoWordsResponse = """{"code":"CLIENT_ERROR","message":"ASR_RESPONSE_HAVE_NO_WORDS","request_id":"no-words-request","usage":{"audio_seconds":4.58}}""";

    [Fact]
    public async Task No_words_on_a_final_short_chunk_completes_the_live_recording_without_another_request()
    {
        await using var host = new Host();
        host.Store.Initialize();
        var (recording, first) = host.Seed();
        host.Store.SaveRecording(recording with { RecordingFilterChecked = true });
        var tail = first with { Id = Guid.NewGuid(), Index = 1, StartSample = first.SampleCount, SampleCount = 73_280 };
        host.Store.SaveChunk(tail);
        var finishTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Asr.Respond = async (request, ct) =>
        {
            if (request.Chunk.Id == first.Id) return new AsrResponse(200, Host.Response);
            await finishTail.Task.WaitAsync(ct);
            return new AsrResponse(400, NoWordsResponse);
        };
        await host.Engine.InitializeAsync(startScanner: false);
        await Until(() => Task.FromResult(host.Store.GetChunk(first.Id).State == ChunkState.Completed));
        finishTail.SetResult();
        await Until(() => Task.FromResult(host.Store.GetRecording(recording.Id).State == RecordingState.Completed));
        var doc = await host.Engine.GetTranscriptAsync(recording.Id);
        Assert.Equal(first.Id, Assert.Single(doc.Utterances).ChunkId);
        var attempt = Assert.Single(host.Store.GetAttempts(tail.Id));
        Assert.Equal(2, host.Asr.Count);
        Assert.Equal(AttemptState.Completed, attempt.State);
        Assert.Equal(400, attempt.HttpStatus);
        Assert.Equal(AsrResponseParser.Version, attempt.ParserVersion);
        Assert.Equal("no-words-request", attempt.RequestId);
        Assert.Equal("""{"audio_seconds":4.58}""", attempt.UsageJson);
        Assert.Equal(NoWordsResponse, File.ReadAllText(attempt.RawResponsePath!));
        Assert.True(File.Exists(attempt.RawResponsePath + ".meta.json"));
    }

    [Theory]
    [InlineData(ChunkState.ConfigurationError)]
    [InlineData(ChunkState.Failed)]
    public async Task No_words_on_startup_heals_the_latest_saved_bad_request_without_ASR(ChunkState failure)
    {
        await using var host = new Host();
        host.Store.Initialize();
        var (recording, first) = host.Seed();
        host.Store.SaveRecording(recording with { State = RecordingState.Partial, Error = "HTTP 400" });
        host.Store.SaveChunk(first with { State = ChunkState.Completed });
        var line = new Utterance(Guid.NewGuid(), recording.Id, first.Id, 0, "original", "saved edit", "0", 0, 800, 0, 800);
        host.Store.SaveUtterances([line]);
        var tail = first with { Id = Guid.NewGuid(), Index = 1, StartSample = first.SampleCount, State = failure, Error = "HTTP 400" };
        host.Store.SaveChunk(tail);
        var path = Path.Combine(host.Paths.ResponsesDirectory, "tail.json");
        const string raw = """{"code":"asr_response_have_no_words"}""";
        AtomicFile.WriteAllText(path, raw);
        var original = new Attempt(Guid.NewGuid(), tail.Id, 1, AttemptState.Failed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            400, "saved-request", "{}", path, Error: "HTTP 400");
        host.Store.SaveAttempt(original);

        await host.Engine.InitializeAsync(startScanner: false);
        Assert.Equal(0, host.Asr.Count);
        var saved = Assert.Single(host.Store.GetAttempts(tail.Id));
        Assert.Equal(original with { State = AttemptState.Completed, ParserVersion = AsrResponseParser.Version, Error = null }, saved);
        Assert.Equal(raw, File.ReadAllText(path));
        Assert.Equal(line, Assert.Single(host.Store.GetUtterances(recording.Id)));
        Assert.Equal(RecordingState.Completed, host.Store.GetRecording(recording.Id).State);
        Assert.Equal(RecordingState.Completed, Assert.Single(await host.Engine.GetMeetingSourceSnapshotsAsync()).Recording.Recording.State);
        Assert.Contains(Directory.EnumerateFiles(host.Settings.OutputDirectory, "原始转写稿.md", SearchOption.AllDirectories),
            file => File.ReadAllText(file).Contains("saved edit"));
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("substring")]
    [InlineData("nested")]
    [InlineData("malformed")]
    [InlineData("status")]
    [InlineData("outside")]
    [InlineData("tampered")]
    [InlineData("missing")]
    public async Task No_words_recovery_requires_the_latest_owned_matching_HTTP_400_body(string mismatch)
    {
        await using var host = new Host();
        host.Store.Initialize();
        var (recording, chunk) = host.Seed();
        host.Store.SaveRecording(recording with { State = RecordingState.Failed });
        host.Store.SaveChunk(chunk with { State = ChunkState.ConfigurationError });
        var previousPath = Path.Combine(host.Paths.ResponsesDirectory, "previous.json");
        AtomicFile.WriteAllText(previousPath, NoWordsResponse);
        var previous = new Attempt(Guid.NewGuid(), chunk.Id, 1, AttemptState.Failed, DateTimeOffset.UtcNow,
            HttpStatus: 400, RawResponsePath: previousPath);
        host.Store.SaveAttempt(previous);
        var path = Path.Combine(mismatch == "outside" ? host.Root : host.Paths.ResponsesDirectory, "latest.json");
        var raw = mismatch switch
        {
            "ordinary" => """{"code":"InvalidParameter"}""",
            "substring" => """{"message":"prefix ASR_RESPONSE_HAVE_NO_WORDS"}""",
            "nested" => """{"details":{"code":"ASR_RESPONSE_HAVE_NO_WORDS"}}""",
            "malformed" => """{"message":"ASR_RESPONSE_HAVE_NO_WORDS" """,
            _ => NoWordsResponse
        };
        if (mismatch != "missing") AtomicFile.WriteAllText(path, raw);
        var latest = previous with { Id = Guid.NewGuid(), Number = 2, HttpStatus = mismatch == "status" ? 403 : 400,
            RawResponsePath = path, RawResponseHash = mismatch == "tampered" ? new string('0', 64) : null };
        host.Store.SaveAttempt(latest);
        await host.Engine.InitializeAsync(startScanner: false);
        Assert.Equal(ChunkState.ConfigurationError, host.Store.GetChunk(chunk.Id).State);
        Assert.Equal(new[] { previous, latest }, host.Store.GetAttempts(chunk.Id).OrderBy(attempt => attempt.Number));
        Assert.Equal(0, host.Asr.Count);
    }

    [Theory]
    [InlineData(RecordingState.Partial)]
    [InlineData(RecordingState.Failed)]
    [InlineData(RecordingState.Transcribing)]
    public async Task No_words_recovery_republishes_a_committed_chunk_after_an_interrupted_refresh(RecordingState stale)
    {
        await using var host = new Host();
        host.Store.Initialize();
        var (recording, first) = host.Seed();
        host.Store.SaveRecording(recording with { State = stale });
        host.Store.SaveChunk(first with { State = ChunkState.Completed });
        host.Store.SaveUtterances([new(Guid.NewGuid(), recording.Id, first.Id, 0, "previous speech", null, null, 0, 800, 0, 800)]);
        var tail = first with { Id = Guid.NewGuid(), Index = 1, StartSample = first.SampleCount, State = ChunkState.Completed };
        host.Store.SaveChunk(tail);
        host.Store.SaveAttempt(new(Guid.NewGuid(), tail.Id, 1, AttemptState.Completed, DateTimeOffset.UtcNow, HttpStatus: 400,
            ParserVersion: AsrResponseParser.Version));
        await host.Engine.InitializeAsync(startScanner: false);
        Assert.Equal(RecordingState.Completed, host.Store.GetRecording(recording.Id).State);
        Assert.Contains(Directory.EnumerateFiles(host.Settings.OutputDirectory, "原始转写稿.md", SearchOption.AllDirectories),
            file => File.ReadAllText(file).Contains("previous speech"));
        Assert.Equal(0, host.Asr.Count);
    }

    [Fact] public async Task Saved_response_before_checkpoint_is_parsed_without_new_request()
    {
        await using var h=new Host();h.Store.Initialize();var (r,c)=h.Seed();var attemptId=Guid.NewGuid();var raw=Path.Combine(h.Paths.ResponsesDirectory,attemptId+".json");AtomicFile.WriteAllText(raw,Host.Response);
        AtomicFile.WriteAllText(raw+".meta.json",System.Text.Json.JsonSerializer.Serialize(new AsrResponse(200,Host.Response)));
        h.Store.SaveAttempt(new(attemptId,c.Id,1,AttemptState.InFlight,DateTimeOffset.UtcNow,RawResponsePath:raw));h.Store.SaveChunk(c with{State=ChunkState.Requesting});await h.Engine.InitializeAsync();
        Assert.Equal(ChunkState.Completed,h.Store.GetChunks()[0].State);Assert.Single(h.Store.GetUtterances(r.Id));Assert.Equal(0,h.Asr.Count);
    }
    [Theory]
    [InlineData(401, "InvalidApiKey", 2, 1, ChunkState.ConfigurationError)]
    [InlineData(403, "AccessDenied", 2, 1, ChunkState.ConfigurationError)]
    [InlineData(400, "InvalidParameter", 2, 1, ChunkState.ConfigurationError)]
    [InlineData(429, "Throttling.RateQuota", 2, 3, ChunkState.Failed)]
    [InlineData(429, "BudgetLimitExceeded", 2, 1, ChunkState.Failed)]
    [InlineData(429, "Throttling.AllocationQuota", 2, 1, ChunkState.Failed)]
    [InlineData(503, "ServiceUnavailable", 10, 4, ChunkState.Failed)]
    [InlineData(503, "ModelUnavailable", 2, 3, ChunkState.Failed)]
    [InlineData(503, "ServiceQuotaExhausted", 2, 1, ChunkState.Failed)]
    [InlineData(500, "InternalError", 2, 1, ChunkState.Failed)]
    [InlineData(504, "GatewayTimeout", 2, 1, ChunkState.Uncertain)]
    public async Task Automatic_retries_are_bounded_to_definite_temporary_rejections(int status, string code, int limit, int requests, ChunkState expected)
    {
        await using var host = new Host();
        host.Settings.MaxRateLimitRetries = limit;
        host.Settings.RetryBaseSeconds = 0;
        host.Asr.Response = new(status, $$"""{"code":"{{code}}"}""", RetryAfter: TimeSpan.Zero);
        await host.Engine.InitializeAsync();
        await host.Engine.ScanAsync();
        var recording = Assert.Single(await host.Engine.GetRecordingsAsync());
        await host.Engine.EnqueueAsync([recording.Id]);
        await Until(() => Task.FromResult(host.Store.GetChunks().SingleOrDefault()?.State == expected));
        Assert.Equal(requests, host.Asr.Count);
        Assert.Equal(requests, host.Store.GetAttempts().Count);
        if (status is 401 or 403) Assert.True(host.Engine.IsPaused);
        if (expected == ChunkState.Uncertain) Assert.Equal(AttemptState.Uncertain, Assert.Single(host.Store.GetAttempts()).State);
    }

    [Fact]
    public async Task Completed_chunk_checkpoint_recovers_recording_state_without_resending()
    {
        await using var host = new Host();
        host.Store.Initialize();
        var (recording, chunk) = host.Seed();
        host.Store.SaveAsrCheckpoint(chunk with { State = ChunkState.Completed },
            new Attempt(Guid.NewGuid(), chunk.Id, 1, AttemptState.Completed, DateTimeOffset.UtcNow, HttpStatus: 200));
        Assert.Equal(RecordingState.Transcribing, host.Store.GetRecording(recording.Id).State);

        await host.Engine.InitializeAsync();
        Assert.Equal(RecordingState.Completed, host.Store.GetRecording(recording.Id).State);
        Assert.Equal(0, host.Asr.Count);
    }

    [Fact]
    public async Task Throttled_chunk_releases_the_worker_and_preserves_delayed_retry_across_restart()
    {
        await using var host = new Host();
        host.Settings.AsrInFlightLimit = 1;
        host.Settings.InputDirectories.Clear();
        host.Store.Initialize();
        var (recording, first) = host.Seed();
        var second = first with { Id = Guid.NewGuid(), Index = 1, StartSample = 16000 };
        host.Store.SaveChunk(second);

        host.Asr.Respond = (request, _) => Task.FromResult(request.Chunk.Id == first.Id
            ? new AsrResponse(429, """{"code":"Throttling.RateQuota"}""", RetryAfter: TimeSpan.FromSeconds(30))
            : new AsrResponse(200, Host.Response));
        await host.Engine.InitializeAsync();
        await Until(() => Task.FromResult(host.Store.GetChunk(second.Id).State == ChunkState.Completed
            && host.Store.GetChunk(first.Id).NextAttemptAtUtc.HasValue));

        var waiting = host.Store.GetChunk(first.Id);
        Assert.Equal(ChunkState.Pending, waiting.State);
        Assert.Equal(1, waiting.AutomaticRetryCount);
        var rejected = Assert.Single(host.Store.GetAttempts(first.Id));
        Assert.True(waiting.NextAttemptAtUtc >= rejected.EndedAt + TimeSpan.FromSeconds(30));
        await host.Engine.DisposeAsync();

        host.Asr.Respond = (_, _) => Task.FromResult(new AsrResponse(200, Host.Response));
        host.Engine = new(host.Paths, host.Settings, host.Store, new AudioService(host.Paths, host.Settings), host.Asr, host.Voice);
        await host.Engine.InitializeAsync();
        await Task.Delay(300);
        Assert.Equal(2, host.Asr.Count);
        Assert.Equal(waiting.NextAttemptAtUtc, host.Store.GetChunk(first.Id).NextAttemptAtUtc);
        host.Store.SaveChunk(waiting with { NextAttemptAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1) });
        await Until(() => Task.FromResult(host.Store.GetRecording(recording.Id).State == RecordingState.Completed));
        Assert.Equal(3, host.Asr.Count);
        Assert.Single(host.Store.GetAttempts(second.Id));
    }

    [Fact]
    public async Task Emits_stable_partial_transcript_while_other_requests_for_same_recording_are_in_flight()
    {
        await using var host = new Host();
        host.Settings.InputDirectories.Clear();
        host.Store.Initialize();
        var (recording, first) = host.Seed();
        host.Store.SaveChunk(first with { Id = Guid.NewGuid(), Index = 1, StartSample = 16000 });
        host.Store.SaveChunk(first with { Id = Guid.NewGuid(), Index = 2, StartSample = 32000 });
        var responses = Enumerable.Range(0, 3).Select(_ => new TaskCompletionSource<AsrResponse>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        host.Asr.Respond = (request, ct) => responses[request.Chunk.Index].Task.WaitAsync(ct);
        using var changed = new SemaphoreSlim(0);
        host.Engine.StateChanged += (_, args) => { if (args.RecordingId == recording.Id) changed.Release(); };
        await host.Engine.InitializeAsync();
        await Until(() => Task.FromResult(host.Asr.Count == 3));
        while (changed.Wait(0)) { }
        responses[1].SetResult(new AsrResponse(200, Host.Response));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        RecordingTranscriptSnapshot snapshot;
        do
        {
            await changed.WaitAsync(deadline.Token);
            snapshot = Assert.Single(host.Store.GetRecordingTranscriptSnapshots());
        } while (snapshot.Chunks.All(chunk => chunk.State != ChunkState.Completed));
        Assert.Equal(RecordingState.Transcribing, snapshot.Recording.State);
        Assert.Equal(1, Assert.Single(snapshot.Chunks, chunk => chunk.State == ChunkState.Completed).Index);
        Assert.Equal(1000, Assert.Single(snapshot.Utterances).StartMs);

        responses[0].SetResult(new AsrResponse(200, Host.Response));
        responses[2].SetResult(new AsrResponse(200, Host.Response));
        await Until(() => Task.FromResult(host.Store.GetRecording(recording.Id).State == RecordingState.Completed));
        Assert.Equal(3, host.Store.GetAttempts().Count);
    }
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Connection_failure_returns_to_pending_and_recovers_without_manual_retry(int failures)
    {
        await using var h = new Host();
        h.Settings.RetryBaseSeconds = 1;
        h.Asr.Error = new HttpRequestException(HttpRequestError.ConnectionError, "offline",
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));
        await h.Engine.InitializeAsync(); await h.Engine.ScanAsync();
        await h.Engine.EnqueueAsync([Assert.Single(await h.Engine.GetRecordingsAsync()).Id]);
        await Until(() => Task.FromResult(h.Asr.Count >= failures && h.Store.GetChunks().Any(c => c.State == ChunkState.Pending && c.NextAttemptAtUtc.HasValue)));
        Assert.All(h.Store.GetAttempts(), a => Assert.Equal(AttemptState.Failed, a.State));
        h.Asr.Error = null;
        await Until(() => Task.FromResult(h.Store.GetChunks().All(c => c.State == ChunkState.Completed)));
        Assert.Equal(failures + 1, h.Asr.Count);
    }
    [Theory]
    [InlineData(AttemptState.InFlight)]
    [InlineData(AttemptState.Uncertain)]
    public async Task Complete_response_on_disk_recovers_without_response_checkpoint(AttemptState state)
    {
        await using var h = new Host(); h.Store.Initialize(); var (_, chunk) = h.Seed();
        var path = Path.Combine(h.Paths.ResponsesDirectory, "complete.json");
        var response = new AsrResponse(200, Host.Response);
        File.WriteAllText(path + ".meta.json", System.Text.Json.JsonSerializer.Serialize(response));
        File.WriteAllText(path, response.RawJson);
        h.Store.SaveAsrCheckpoint(chunk with { State = ChunkState.Uncertain },
            new Attempt(Guid.NewGuid(), chunk.Id, 1, state, DateTimeOffset.UtcNow, RawResponsePath: path));
        await h.Engine.InitializeAsync();
        Assert.Equal(ChunkState.Completed, h.Store.GetChunk(chunk.Id).State);
        Assert.Equal(0, h.Asr.Count);
    }
    [Fact] public void Connection_reset_after_send_is_not_safe_to_retry()
    {
        Assert.False(AgentEngine.IsConnectionFailure(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset)));
        Assert.False(AgentEngine.IsConnectionFailure(new TaskCanceledException()));
    }
    [Fact] public async Task Timeout_is_uncertain_and_source_changes_stop_send()
    {
        await using var h=new Host();h.Asr.Error=new TaskCanceledException("fixture timeout");await h.Engine.InitializeAsync();await h.Engine.ScanAsync();var r=Assert.Single(await h.Engine.GetRecordingsAsync());await h.Engine.EnqueueAsync([r.Id]);await Until(()=>Task.FromResult(h.Store.GetChunks().Count>0&&h.Store.GetChunks()[0].State==ChunkState.Uncertain));Assert.Equal(1,h.Asr.Count);
        File.AppendAllText(h.File,"changed");await h.Engine.ResolveUncertainAsync(h.Store.GetChunks()[0].Id,true);await Until(()=>Task.FromResult(h.Store.GetChunks()[0].State==ChunkState.SourceChanged));Assert.Equal(1,h.Asr.Count);
    }
    [Fact] public async Task Dispose_cancels_inflight_sends_and_persists_uncertainty()
    {
        await using var h=new Host();h.Asr.WaitUntilCancelled=true;await h.Engine.InitializeAsync();await h.Engine.ScanAsync();var r=Assert.Single(await h.Engine.GetRecordingsAsync());await h.Engine.EnqueueAsync([r.Id]);await Until(()=>Task.FromResult(h.Asr.Count==1));
        await h.Engine.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));Assert.Equal(ChunkState.Uncertain,Assert.Single(h.Store.GetChunks()).State);Assert.Equal(AttemptState.Uncertain,Assert.Single(h.Store.GetAttempts()).State);
    }
    [Fact] public async Task Response_disk_failure_keeps_send_uncertain_and_disallows_normal_retry()
    {
        await using var h=new Host();h.Asr.BeforeReturn=()=>{Directory.Delete(h.Paths.ResponsesDirectory,true);File.WriteAllText(h.Paths.ResponsesDirectory,"block directory");};
        await h.Engine.InitializeAsync();await h.Engine.ScanAsync();var r=Assert.Single(await h.Engine.GetRecordingsAsync());await h.Engine.EnqueueAsync([r.Id]);await Until(()=>Task.FromResult(h.Store.GetChunks().Count>0&&h.Store.GetChunks()[0].State is ChunkState.Uncertain or ChunkState.Failed));
        Assert.Equal(ChunkState.Uncertain,h.Store.GetChunks()[0].State);Assert.Equal(AttemptState.Uncertain,Assert.Single(h.Store.GetAttempts()).State);await Assert.ThrowsAsync<InvalidOperationException>(()=>h.Engine.RetryChunkAsync(h.Store.GetChunks()[0].Id));Assert.Equal(1,h.Asr.Count);
    }
    [Fact] public async Task Known_speaker_ranges_are_aggregated_once_unknown_words_are_not_blindly_matched()
    {
        await using var h=new Host();h.Asr.Response=new(200,"""{"output":{"sentences":[{"text":"a","speaker_id":0,"begin_time":0,"end_time":200},{"text":"b","speaker_id":0,"begin_time":300,"end_time":500},{"text":"unknown one","begin_time":600,"end_time":700},{"text":"unknown two","begin_time":800,"end_time":900}]}}""");
        await h.Engine.InitializeAsync();await h.Engine.ScanAsync();var r=Assert.Single(await h.Engine.GetRecordingsAsync());await h.Engine.EnqueueAsync([r.Id]);await Until(async()=>(await h.Engine.GetRecordingsAsync()).Single().State==RecordingState.Completed);
        var match=Assert.Single(h.Voice.Matches);Assert.Equal(2,match.Ranges.Count);Assert.Equal(4,(await h.Engine.GetTranscriptAsync(r.Id)).Utterances.Count);
    }
    [Fact] public async Task Person_merge_and_delete_update_locked_main_database_references_without_asr()
    {
        await using var h=new Host();await h.Engine.InitializeAsync();await h.Engine.ScanAsync();var r=Assert.Single(await h.Engine.GetRecordingsAsync());await h.Engine.EnqueueAsync([r.Id]);await Until(async()=>(await h.Engine.GetRecordingsAsync()).Single().State==RecordingState.Completed);
        var u=Assert.Single((await h.Engine.GetTranscriptAsync(r.Id)).Utterances);var first=Guid.NewGuid();var target=Guid.NewGuid();await h.Engine.AssignPersonAsync([u.Id],first,true);await h.Engine.MergePersonsAsync(first,target);u=Assert.Single(h.Store.GetUtterances(r.Id));Assert.Equal(target,u.ManualPersonId);Assert.True(u.IsLocked);
        await h.Engine.DeletePersonAsync(target);u=Assert.Single(h.Store.GetUtterances(r.Id));Assert.Null(u.PersonId);Assert.Equal(IdentitySource.Unknown,u.IdentitySource);Assert.Equal(1,h.Asr.Count);
    }
    [Fact]
    public async Task Import_persists_audio_duration_before_sending_any_request()
    {
        await using var host = new Host();
        await host.Engine.InitializeAsync();
        await host.Engine.ScanImportedDirectoryAsync(Path.GetDirectoryName(host.File)!);

        var recording = Assert.Single(await host.Engine.GetRecordingsAsync());
        Assert.Equal(RecordingState.Ready, recording.State);
        Assert.Equal(1000, recording.DurationMs);
        Assert.Equal(recording.DurationMs, host.Store.GetRecording(recording.Id).DurationMs);
        Assert.Empty(host.Store.GetAttempts());
        Assert.Equal(0, host.Asr.Count);
    }

    [Fact]
    public async Task Scan_refreshes_audio_duration_if_a_waiting_files_version_changes()
    {
        await using var host = new Host();
        host.Settings.CompletionPolicy = CompletionPolicy.Strict;
        host.Store.Initialize();
        await host.Engine.ScanImportedDirectoryAsync(Path.GetDirectoryName(host.File)!);
        var original = Assert.Single(await host.Engine.GetRecordingsAsync());
        Assert.Equal(RecordingState.WaitingConfirmation, original.State);
        Assert.Equal(1000, original.DurationMs);

        WavePcm.Write(host.File, new(16000, 1, 16, new byte[64000]));
        await host.Engine.ScanAsync();

        var updated = Assert.Single(await host.Engine.GetRecordingsAsync());
        Assert.Equal(original.Id, updated.Id);
        Assert.Equal(RecordingState.WaitingConfirmation, updated.State);
        Assert.Equal(2000, updated.DurationMs);
        Assert.Equal(0, host.Asr.Count);
    }

    [Fact]
    public async Task Retry_failed_recordings_sends_only_failed_chunks_and_keeps_the_completed_transcript()
    {
        await using var host = new Host();
        host.Engine.Pause();
        await host.Engine.InitializeAsync(startScanner: false);
        var (recording, completed) = host.Seed();
        completed = completed with { State = ChunkState.Completed };
        host.Store.SaveChunk(completed);
        var line = new Utterance(Guid.NewGuid(), recording.Id, completed.Id, 0,
            "saved", "manual edit", "0", 0, 800, 0, 800);
        host.Store.SaveUtterances([line]);
        var completedAttempt = new Attempt(Guid.NewGuid(), completed.Id, 1, AttemptState.Completed, DateTimeOffset.UtcNow);
        host.Store.SaveAttempt(completedAttempt);
        var failed = completed with { Id = Guid.NewGuid(), Index = 1, StartSample = 16000, State = ChunkState.Failed };
        var configurationError = failed with { Id = Guid.NewGuid(), Index = 2, StartSample = 32000, State = ChunkState.ConfigurationError };
        host.Store.SaveChunk(failed);
        host.Store.SaveChunk(configurationError);
        host.Store.RefreshRecordingState(recording.Id);
        Assert.True(Assert.Single(await host.Engine.GetRecordingsAsync()).CanRetryFailed);

        Assert.Equal(1, await host.Engine.RetryFailedChunksAsync([recording.Id, recording.Id, Guid.NewGuid()]));
        Assert.Equal(0, await host.Engine.RetryFailedChunksAsync([recording.Id]));
        Assert.Equal(completed, host.Store.GetChunk(completed.Id));
        foreach (var id in new[] { failed.Id, configurationError.Id })
        {
            var queued = host.Store.GetChunk(id);
            Assert.Equal(ChunkState.Pending, queued.State);
            Assert.True(queued.ManualRetryRequested);
        }

        var submitted = new System.Collections.Concurrent.ConcurrentBag<Guid>();
        host.Asr.Respond = (request, _) => { submitted.Add(request.Chunk.Id); return Task.FromResult(host.Asr.Response); };
        host.Engine.Resume();
        await Until(() => Task.FromResult(host.Store.GetRecording(recording.Id).State == RecordingState.Completed));
        Assert.Equal(new[] { failed.Id, configurationError.Id }.Order(), submitted.Order());
        Assert.Equal(completedAttempt, Assert.Single(host.Store.GetAttempts(completed.Id)));
        Assert.Equal(line, host.Store.GetUtterances(recording.Id).Single(item => item.Id == line.Id));
    }

    [Fact]
    public async Task A_failed_preparation_without_chunks_can_be_requeued()
    {
        await using var host = new Host();
        host.Engine.Pause();
        await host.Engine.InitializeAsync(startScanner: false);
        var source = SourceSnapshot.CaptureVersion(host.File, true);
        var recording = host.Store.SaveRecording(new Recording(Guid.NewGuid(), "fixture", source.Sha256,
            host.File, "cfg", RecordingState.Failed, "preparation failed"), source);

        Assert.Equal(1, await host.Engine.RetryFailedChunksAsync([recording.Id]));
        Assert.Equal(RecordingState.Queued, host.Store.GetRecording(recording.Id).State);
        Assert.Empty(host.Store.GetChunks(recording.Id));
        Assert.Equal(0, host.Asr.Count);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("snapshot")]
    [InlineData("corrupt cache")]
    public async Task Retranscription_requeues_verified_audio_from_source_or_snapshot(string available)
    {
        await using var host = new Host();
        host.Engine.Pause();
        await host.Engine.InitializeAsync(startScanner: false);
        var (recording, chunk) = host.Seed();
        var source = Assert.Single(host.Store.GetSources(recording.Id));
        var snapshot = available != "source"
            ? SourceSnapshot.Create(source, Path.Combine(host.Paths.CacheDirectory, "snapshots")).SnapshotPath
            : null;
        if (available == "snapshot") File.Delete(host.File);
        if (available == "corrupt cache") File.WriteAllText(snapshot!, "damaged snapshot");
        host.Settings.Model = "qwen3-asr-flash";
        var oldConfiguration = new ProcessingConfig("https://old-asr.invalid", "old workspace", "old model", "saved preprocessing");
        host.Store.SaveRecording(recording with { State = RecordingState.Completed, SnapshotPath = snapshot,
            ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer, MicrophoneSelfOnlyRequested = true,
            RetranscribeWithSeparateChannels = false, ProcessingConfigJson = System.Text.Json.JsonSerializer.Serialize(oldConfiguration) });
        host.Store.SaveChunk(chunk with { State = ChunkState.Completed });
        host.Store.SaveUtterances([new(Guid.NewGuid(), recording.Id, chunk.Id, 0, "old", "manual edit", "0", 0, 800, 0, 800)]);

        await host.Engine.RetranscribeRecordingAsync(recording.Id);

        var queued = host.Store.GetRecording(recording.Id);
        Assert.Equal(RecordingState.Queued, queued.State);
        Assert.True(File.Exists(queued.SnapshotPath));
        if (available == "corrupt cache")
        {
            Assert.NotEqual(snapshot, queued.SnapshotPath);
            Assert.Equal("damaged snapshot", File.ReadAllText(snapshot!));
        }
        Assert.Equal(CaptureChannelLayout.LeftMicrophoneRightComputer, queued.ChannelLayout);
        Assert.True(queued.MicrophoneSelfOnlyRequested);
        Assert.False(queued.RetranscribeWithSeparateChannels);
        Assert.Empty(host.Store.GetChunks(recording.Id));
        Assert.Empty(host.Store.GetUtterances(recording.Id));
        Assert.Equal(0, host.Asr.Count);

        ProcessingConfig? submitted = null;
        host.Asr.Respond = (request, _) =>
        {
            submitted = request.Configuration;
            return Task.FromResult(host.Asr.Response);
        };
        host.Engine.Resume();
        await Until(() => Task.FromResult(host.Store.GetRecording(recording.Id).State == RecordingState.Completed));
        Assert.Equal(1, host.Asr.Count);
        Assert.NotNull(submitted);
        Assert.Equal(host.Settings.ApiBaseUrl, submitted.ApiBaseUrl);
        Assert.Equal(host.Settings.Model, submitted.Model);
        Assert.Equal(host.Settings.Workspace, submitted.Workspace);
        Assert.Equal(oldConfiguration.PreprocessingVersion, submitted.PreprocessingVersion);
        Assert.Equal("fixture speech", Assert.Single(host.Store.GetUtterances(recording.Id)).OriginalText);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("retired")]
    [InlineData("corrupt")]
    public async Task Retranscription_refuses_unavailable_audio_and_keeps_existing_edits(string condition)
    {
        await using var host = new Host();
        host.Engine.Pause();
        await host.Engine.InitializeAsync(startScanner: false);
        var (recording, chunk) = host.Seed();
        if (condition == "missing") File.Delete(host.File);
        if (condition == "corrupt") File.WriteAllText(host.File, "changed audio");
        host.Store.SaveRecording(recording with { State = RecordingState.Completed,
            AudioRetiredAtUtc = condition == "retired" ? DateTimeOffset.UtcNow : null });
        host.Store.SaveChunk(chunk with { State = ChunkState.Completed });
        var line = new Utterance(Guid.NewGuid(), recording.Id, chunk.Id, 0, "old", "manual edit", "0", 0, 800, 0, 800);
        host.Store.SaveUtterances([line]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Engine.RetranscribeRecordingAsync(recording.Id));
        Assert.Equal(RecordingState.Completed, host.Store.GetRecording(recording.Id).State);
        Assert.Equal(ChunkState.Completed, host.Store.GetChunk(chunk.Id).State);
        Assert.Equal(line, Assert.Single(host.Store.GetUtterances(recording.Id)));
        Assert.Equal(0, host.Asr.Count);
    }

    static async Task Until(Func<Task<bool>> condition){var until=DateTime.UtcNow+TimeSpan.FromSeconds(15);while(DateTime.UtcNow<until){if(await condition())return;await Task.Delay(50);}Assert.Fail("Agent did not reach expected state within 15 seconds");}
    sealed class Host:IAsyncDisposable
    {
        public const string Response="{\"output\":{\"sentences\":[{\"text\":\"fixture speech\",\"speaker_id\":0,\"begin_time\":0,\"end_time\":800}]}}";
        public readonly string Root=Path.Combine(Path.GetTempPath(),"engine-test-"+Guid.NewGuid());public string File=>Path.Combine(Root,"input","fixture.wav");public AppPaths Paths;public AppSettings Settings;public SqliteRepository Store;public AgentEngine Engine;public FakeAsr Asr=new();public NoVoice Voice=new();
        public Host(){Directory.CreateDirectory(Path.GetDirectoryName(File)!);WavePcm.Write(File,new(16000,1,16,new byte[32000]));Paths=AppPaths.CreateDefault(Path.Combine(Root,"data"));Settings=new(){InputDirectories=[Path.Combine(Root,"input")],OutputDirectory=Path.Combine(Root,"output"),StableSeconds=0,ApiBaseUrl="https://asr.invalid",ScanIntervalSeconds=3600,RecordingMinimumSeconds=0,RecordingSpeechMinimumSeconds=0};Store=new(Paths);Engine=new(Paths,Settings,Store,new AudioService(Paths,Settings),Asr,Voice);}
        public (Recording,Chunk) Seed(){var source=MeetingAudioAgent.Core.Intake.SourceSnapshot.CaptureVersion(File,true);var r=new Recording(Guid.NewGuid(),"fixture",source.Sha256,File,"cfg",RecordingState.Transcribing);Store.SaveRecording(r,source);var c=new Chunk(Guid.NewGuid(),r.Id,0,"cfg",File,0,16000,16000,source.Sha256!);Store.SaveChunk(c);return(r,c);}
        public async ValueTask DisposeAsync(){await Engine.DisposeAsync();Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();if(Directory.Exists(Root))Directory.Delete(Root,true);}
    }
    sealed class FakeAsr:IAsrClient
    {
        public int Count;
        public AsrResponse Response = new(200, Host.Response);
        public Exception? Error;
        public bool WaitUntilCancelled;
        public Action? BeforeReturn;
        public Func<AsrRequest, CancellationToken, Task<AsrResponse>>? Respond;
        public async Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Count);
            if (Respond is { } respond) return await respond(request, ct);
            if (WaitUntilCancelled) await Task.Delay(Timeout.Infinite, ct);
            if (Error is { } error) throw error;
            BeforeReturn?.Invoke();
            return Response;
        }
    }
    sealed class NoVoice:IVoiceService
    {
        public List<VoiceMatchRequest> Matches=[];public Task<VoiceStatus> GetStatusAsync(CancellationToken ct=default)=>Task.FromResult(new VoiceStatus(false,"未安装",null));public Task<VoiceMatchResult> MatchAsync(VoiceMatchRequest r,CancellationToken ct=default){Matches.Add(r);return Task.FromResult(new VoiceMatchResult(null,null,null,"未安装"));}
        public Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct=default)=>Task.FromResult<IReadOnlyList<PersonProfile>>([]);public Task<PersonProfile>CreatePersonAsync(string n,CancellationToken ct=default)=>throw new NotSupportedException();public Task RenamePersonAsync(Guid p,string n,CancellationToken ct=default)=>Task.CompletedTask;public Task<IReadOnlyList<VoiceSampleInfo>>GetSamplesAsync(Guid p,CancellationToken ct=default)=>Task.FromResult<IReadOnlyList<VoiceSampleInfo>>([]);public Task<VoiceSampleInfo>RegisterSampleAsync(VoiceEnrollmentRequest r,CancellationToken ct=default)=>throw new NotSupportedException();public Task RemoveSampleAsync(Guid p,CancellationToken ct=default)=>Task.CompletedTask;public Task MergePersonsAsync(Guid a,Guid b,CancellationToken ct=default)=>Task.CompletedTask;public Task DeletePersonAsync(Guid p,CancellationToken ct=default)=>Task.CompletedTask;public Task BackupAsync(string p,CancellationToken ct=default)=>Task.CompletedTask;
    }
}
