using System.Text.Json;
using System.Text.Json.Nodes;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Tests;

public sealed partial class MeetingMinutesCoordinatorTests
{
    [Fact]
    public async Task A_metadata_save_moves_the_unnamed_transcript_to_the_new_week_without_an_explicit_refresh()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "20261117_103400_Meeting.wav");
        await h.Start(backfillTitles: false);
        await h.Engine.RefreshExportsAsync(id);
        var original = Path.GetDirectoryName(TranscriptFile(h))!;
        Assert.EndsWith("未命名会议", original);
        var start = new DateTimeOffset(2026, 11, 25, 10, 45, 0, TimeSpan.FromHours(8));
        var bucket = Path.Combine(h.Settings.OutputDirectory, "原始转写", "2026-11-23至2026-11-29");
        var collision = Path.Combine(bucket, "2026-11-25 10-45 发布评审");
        Directory.CreateDirectory(collision);
        var note = Path.Combine(collision, "转写稿.txt");
        File.WriteAllText(note, "手工文件");

        await h.Minutes.SetMeetingMetadataAsync(id, "发布评审", start, null);
        await Until(() => Task.FromResult(File.Exists(Path.Combine(collision + "-02", "转写稿.json"))
            && !Directory.Exists(Path.GetDirectoryName(original))));
        Assert.Equal("手工文件", File.ReadAllText(note));
        using var index = new FileStream(Path.Combine(h.Paths.DataRoot, "transcript-export-index.json"), FileMode.Open,
            FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var reservation = Assert.Single(JsonSerializer.Deserialize<LegacyTranscriptLocation[]>(index)!);
        Assert.Equal(id, reservation.RecordingId);
        Assert.Equal(collision + "-02", Path.Combine(reservation.Root, "原始转写", reservation.Week, reservation.Stem));
    }

    [Fact]
    public async Task Blocked_destination_week_keeps_exporting_edits_in_the_existing_owned_folder()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "20261117_103400_Meeting.wav");
        await h.Start(backfillTitles: false);
        await h.Engine.RefreshExportsAsync(id);
        var original = TranscriptFile(h);
        var start = new DateTimeOffset(2026, 11, 25, 10, 45, 0, TimeSpan.FromHours(8));
        var obstruction = Path.Combine(h.Settings.OutputDirectory, "原始转写", "2026-11-23至2026-11-29");
        File.WriteAllText(obstruction, "occupied");
        await h.Minutes.SetMeetingMetadataAsync(id, "发布评审", start, null);
        await h.Engine.UpdateTextAsync(h.Store.GetUtterances(id).Single().Id, "saved while blocked");

        Assert.Equal(original, TranscriptFile(h));
        Assert.Contains("saved while blocked", File.ReadAllText(original));
        Assert.Equal("occupied", File.ReadAllText(obstruction));
        File.Delete(obstruction);
        await h.Engine.RefreshExportsAsync(id);
        Assert.False(File.Exists(original));
        Assert.Contains("发布评审", TranscriptFile(h));
    }

    [Fact]
    public async Task A_locked_export_folder_keeps_its_reservation_until_the_rename_can_retry()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "20261117_103400_Meeting.wav");
        await h.Start(backfillTitles: false);
        await h.Engine.RefreshExportsAsync(id);
        var original = TranscriptFile(h);
        var start = new DateTimeOffset(2026, 11, 17, 10, 34, 0, TimeSpan.FromHours(8));
        using (File.Open(Path.ChangeExtension(original, ".srt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await h.Minutes.SetMeetingMetadataAsync(id, "解除占用后重命名", start, null);
            await h.Engine.RefreshExportsAsync(id);
            Assert.Equal(original, TranscriptFile(h));
        }
        await h.Engine.RefreshExportsAsync(id);
        Assert.False(File.Exists(original));
        Assert.Contains("解除占用后重命名", TranscriptFile(h));
    }

    [Fact]
    public async Task Batch_save_rolls_back_missing_ids_then_writes_all_edits_and_history_once()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, threeChunks: true);
        await h.Start(backfillTitles: false);
        var lines = h.Store.GetUtterances(id).ToArray();
        var missing = Guid.NewGuid();
        var failure = await Assert.ThrowsAsync<MeetingAudioAgent.Core.Storage.MissingTranscriptLinesException>(
            () => h.Engine.UpdateTextsAsync([(lines[0].Id, "partial"), (missing, "missing")]));
        Assert.Equal(missing, Assert.Single(failure.MissingIds));
        Assert.All(h.Store.GetUtterances(id), line => Assert.Null(line.EditedText));
        Assert.Empty(h.Store.GetTextChanges(lines[0].Id));
        var notifications = 0;
        h.Engine.StateChanged += (_, args) => { if (args.RecordingId == id) notifications++; };

        await h.Engine.UpdateTextsAsync(lines.Select((line, i) => (line.Id, (string?)$"corrected-{i}")).ToArray());
        Assert.Equal(1, notifications);
        var exported = File.ReadAllText(TranscriptFile(h));
        foreach (var line in h.Store.GetUtterances(id))
        {
            Assert.Single(h.Store.GetTextChanges(line.Id));
            Assert.Contains(line.EditedText!, exported);
        }
    }

    [Fact]
    public async Task Unchanged_provider_copies_survive_a_locked_refresh_then_exclusion_retires_only_owned_files()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start(backfillTitles: false);
        var chunk = h.Store.GetChunks(id).Single();
        Directory.CreateDirectory(h.Paths.ResponsesDirectory);
        var source = Path.Combine(h.Paths.ResponsesDirectory, "result.json");
        File.WriteAllText(source, "provider response fixture");
        h.Store.SaveAttempt(new(Guid.NewGuid(), chunk.Id, 1, AttemptState.Completed, DateTimeOffset.UtcNow, RawResponsePath: source));
        await h.Engine.RefreshExportsAsync(id);
        var folder = Path.GetDirectoryName(TranscriptFile(h))!;
        var raw = Path.Combine(folder, "原始响应", "chunk-00000-attempt-001.json");
        var timestamp = File.GetLastWriteTimeUtc(raw);
        var notices = new List<string>();
        h.Engine.StateChanged += (_, args) => { if (args.Message is not null) notices.Add(args.Message); };
        using (File.Open(raw, FileMode.Open, FileAccess.Read, FileShare.Read))
            await h.Engine.UpdateTextAsync(h.Store.GetUtterances(id).Single().Id, "changed");
        Assert.Empty(notices);
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(raw));
        var userFile = Path.Combine(Path.GetDirectoryName(raw)!, "notes.txt");
        File.WriteAllText(userFile, "user notes");

        var speaker = Assert.Single((await h.Engine.GetTranscriptAsync(id)).Speakers);
        await h.Engine.SetSpeakerExclusionAsync(id, speaker.Key, true);
        Assert.False(File.Exists(raw));
        Assert.Equal("user notes", File.ReadAllText(userFile));
        Assert.Equal("provider response fixture", File.ReadAllText(source));
        Assert.DoesNotContain("RawResponsePath", File.ReadAllText(Path.Combine(folder, "转写稿.json")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_partial_transcript_write_recovers_after_another_edit_or_revert(bool revert)
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start(backfillTitles: false);
        await h.Engine.RefreshExportsAsync(id);
        var json = TranscriptFile(h);
        var dir = Path.GetDirectoryName(json)!;
        var line = h.Store.GetUtterances(id).Single();
        using (File.Open(Path.ChangeExtension(json, ".txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await h.Engine.UpdateTextAsync(line.Id, "interrupted-edit");
            Assert.Contains("interrupted-edit", File.ReadAllText(json));
            Assert.DoesNotContain("interrupted-edit", File.ReadAllText(Path.ChangeExtension(json, ".txt")));
        }
        var userFile = Path.Combine(dir, "notes.txt");
        File.WriteAllText(userFile, "personal");
        await h.Engine.UpdateTextAsync(line.Id, revert ? null : "final-edit");
        foreach (var extension in new[] { ".json", ".md", ".txt", ".srt" })
        {
            var content = File.ReadAllText(Path.ChangeExtension(json, extension));
            Assert.DoesNotContain("interrupted-edit", content);
            if (!revert) Assert.Contains("final-edit", content);
        }
        Assert.Equal("personal", File.ReadAllText(userFile));
    }

    [Fact]
    public async Task First_edit_of_a_legacy_export_publishes_a_complete_current_set_and_preserves_unverified_bytes()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start(backfillTitles: false);
        await h.Engine.RefreshExportsAsync(id);
        var oldJson = TranscriptFile(h);
        var indexPath = Path.Combine(h.Paths.DataRoot, "transcript-export-index.json");
        var index = JsonNode.Parse(File.ReadAllText(indexPath))!.AsArray();
        index.Single()!.AsObject().Remove("Digests");
        File.WriteAllText(indexPath, index.ToJsonString());

        await h.Engine.UpdateTextAsync(h.Store.GetUtterances(id).Single().Id, "first edit after upgrade");

        var entry = JsonNode.Parse(File.ReadAllText(indexPath))!.AsArray().Single()!;
        var folder = Path.Combine(h.Settings.OutputDirectory, "原始转写", entry["Week"]!.ToString(), entry["Stem"]!.ToString());
        Assert.NotEqual(Path.GetDirectoryName(oldJson), folder);
        foreach (var extension in new[] { "json", "md", "txt", "srt" })
            Assert.Contains("first edit after upgrade", File.ReadAllText(Path.Combine(folder, "转写稿." + extension)));
        Assert.DoesNotContain("first edit after upgrade", File.ReadAllText(oldJson));
    }

    [Fact]
    public async Task The_first_refresh_of_a_legacy_folder_preserves_user_text_through_permanent_deletion()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start(backfillTitles: false);
        await h.Engine.RefreshExportsAsync(id);
        var json = TranscriptFile(h);
        var text = Path.ChangeExtension(json, ".txt");
        var indexPath = Path.Combine(h.Paths.DataRoot, "transcript-export-index.json");
        var index = JsonNode.Parse(File.ReadAllText(indexPath))!.AsArray();
        index.Single()!.AsObject().Remove("Digests");
        File.WriteAllText(indexPath, index.ToJsonString());
        File.WriteAllText(text, "externally edited transcript");
        await h.Engine.RefreshExportsAsync(id);
        Assert.Equal("externally edited transcript", File.ReadAllText(text));
        await h.Engine.DeleteRecordingsAsync([id], recycleImportedAudio: false);
        await h.Engine.PermanentlyDeleteRecordingAsync(id);
        Assert.Equal("externally edited transcript", File.ReadAllText(text));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Excluding_a_speaker_retires_only_verified_legacy_custom_capture_responses(bool matchingOwner, bool preview)
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "custom.wav");
        var recording = h.Store.GetRecording(id);
        var root = Path.Combine(h.Paths.DataRoot, "custom-results");
        var start = DateTimeOffset.UtcNow;
        h.Store.SaveRecording(recording with { Capture = new(root, "Capture", start, start.AddMinutes(1), false) });
        if (preview)
        {
            await h.Engine.DisposeAsync();
            h.Engine = new(h.Paths, h.Settings, h.Store, h.Audio, h.Asr, h.Voice, useCaptureExportRoot: false);
        }
        await h.Start(backfillTitles: false);
        var folder = Path.Combine(h.Store.GetRecording(id).Capture!.ResultsDirectory, $"custom-{recording.ContentHash![..8]}-{id.ToString("N")[..8]}");
        var raw = Path.Combine(folder, "原始响应");
        Directory.CreateDirectory(raw);
        File.WriteAllText(Path.Combine(folder, "转写稿.json"), System.Text.Json.JsonSerializer.Serialize(
            new { Recording = new { Id = matchingOwner ? id : Guid.NewGuid() } }));
        Directory.CreateDirectory(h.Paths.ResponsesDirectory);
        var chunk = h.Store.GetChunks(id).Single();
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var source = Path.Combine(attempt == 3 ? h.Paths.DataRoot : h.Paths.ResponsesDirectory, $"result-{attempt}.json");
            File.WriteAllText(source, "provider");
            File.WriteAllText(Path.Combine(raw, $"chunk-00000-attempt-{attempt:D3}.json"), attempt == 2 ? "user edit" : "provider");
            h.Store.SaveAttempt(new(Guid.NewGuid(), chunk.Id, attempt, AttemptState.Completed, start, RawResponsePath: source));
        }
        File.WriteAllText(Path.Combine(raw, "notes.txt"), "personal");

        var speaker = Assert.Single((await h.Engine.GetTranscriptAsync(id)).Speakers);
        await h.Engine.SetSpeakerExclusionAsync(id, speaker.Key, true);

        Assert.Equal(!matchingOwner || preview, File.Exists(Path.Combine(raw, "chunk-00000-attempt-001.json")));
        Assert.Equal("user edit", File.ReadAllText(Path.Combine(raw, "chunk-00000-attempt-002.json")));
        Assert.True(File.Exists(Path.Combine(raw, "chunk-00000-attempt-003.json")));
        Assert.Equal("personal", File.ReadAllText(Path.Combine(raw, "notes.txt")));
        Assert.Equal("provider", File.ReadAllText(Path.Combine(h.Paths.ResponsesDirectory, "result-1.json")));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task An_interrupted_transcript_move_is_recovered_before_another_rename_or_purge(bool moved, bool purge)
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed, name: "20261117_103400_Meeting.wav");
        await h.Start(backfillTitles: false);
        await h.Engine.RefreshExportsAsync(id);
        var old = Path.GetDirectoryName(TranscriptFile(h))!;
        var archiveRoot = Path.Combine(h.Settings.OutputDirectory, "原始转写");
        const string week = "2026-11-23至2026-11-29", stem = "2026-11-25 10-34 First change";
        var movedFolder = Path.Combine(archiveRoot, week, stem);
        Directory.CreateDirectory(Path.GetDirectoryName(movedFolder)!);
        var indexPath = Path.Combine(h.Paths.DataRoot, "transcript-export-index.json");
        var index = JsonNode.Parse(File.ReadAllText(indexPath))!.AsArray();
        index.Single()!["PendingMove"] = new JsonObject { ["Week"] = week, ["Stem"] = stem, ["SuggestedStem"] = stem };
        File.WriteAllText(indexPath, index.ToJsonString());
        if (moved) Directory.Move(old, movedFolder);

        if (purge)
        {
            await h.Engine.DeleteRecordingsAsync([id], recycleImportedAudio: false);
            await h.Engine.PermanentlyDeleteRecordingAsync(id);
            Assert.Empty(JsonNode.Parse(File.ReadAllText(indexPath))!.AsArray());
        }
        else
        {
            var start = new DateTimeOffset(2026, 11, 25, 10, 34, 0, TimeSpan.FromHours(8));
            await h.Minutes.SetMeetingMetadataAsync(id, "Next change", start, null);
            await h.Engine.RefreshExportsAsync(id);
            Assert.Contains("Next change", TranscriptFile(h));
        }
        Assert.False(Directory.Exists(old));
        Assert.False(Directory.Exists(movedFolder));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("转写稿.txt", false)]
    [InlineData("转写稿.json", false)]
    [InlineData("转写稿.json", true)]
    [InlineData("手工.txt", false)]
    public async Task Permanent_deletion_removes_only_independently_verified_transcripts(string? editedFile, bool oldIndex)
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start(backfillTitles: false);
        await h.Engine.RefreshExportsAsync(id);
        var folder = Path.GetDirectoryName(TranscriptFile(h))!;
        var index = Path.Combine(h.Paths.DataRoot, "transcript-export-index.json");
        if (oldIndex)
        {
            var original = JsonNode.Parse(File.ReadAllText(index))!.AsArray();
            original.Single()!.AsObject().Remove("Digests");
            original.Single()!.AsObject().Remove("SuggestedStem");
            File.WriteAllText(index, original.ToJsonString());
        }
        if (editedFile is not null) File.AppendAllText(Path.Combine(folder, editedFile), "  ");

        await h.Engine.DeleteRecordingsAsync([id], recycleImportedAudio: false);
        await h.Engine.PermanentlyDeleteRecordingAsync(id);

        Assert.Empty(JsonNode.Parse(File.ReadAllText(index))!.AsArray());
        Assert.Equal(editedFile is not null, Directory.Exists(folder));
        if (editedFile is not null) Assert.EndsWith("  ", File.ReadAllText(Path.Combine(folder, editedFile)));
    }

    [Fact]
    public async Task Isolated_preview_exports_only_to_the_preview_root()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        var external = Path.Combine(h.Paths.DataRoot, "original-capture-root");
        var start = DateTimeOffset.UtcNow;
        h.Store.SaveRecording(h.Store.GetRecording(id) with { Capture = new(external, "会议", start, start.AddMinutes(1), false) });
        await h.Engine.DisposeAsync();
        h.Engine = new(h.Paths, h.Settings, h.Store, h.Audio, h.Asr, h.Voice, useCaptureExportRoot: false);
        await h.Start(backfillTitles: false);
        await h.Engine.RefreshExportsAsync(id);

        Assert.True(File.Exists(TranscriptFile(h)));
        Assert.False(Directory.Exists(external));
    }

    private static string TranscriptFile(Host h) =>
        Assert.Single(Directory.GetFiles(h.Settings.OutputDirectory, "转写稿.json", SearchOption.AllDirectories));

    private sealed record LegacyTranscriptLocation(string Root, Guid RecordingId, string Week, string Stem);
}
