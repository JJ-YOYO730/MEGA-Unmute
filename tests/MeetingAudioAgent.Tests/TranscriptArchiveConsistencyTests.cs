using System.Text.Json;
using System.Text.Json.Nodes;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Export;
using MeetingAudioAgent.Core.Intake;
using System.Security.Cryptography;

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
        var bucket = Path.Combine(h.Settings.OutputDirectory, "2026-11-23至2026-11-29");
        var collision = Path.Combine(bucket, "2026-11-25 星期三", "10-45 发布评审");
        Directory.CreateDirectory(collision);
        var note = Path.Combine(collision, "转写稿.txt");
        File.WriteAllText(note, "手工文件");

        await h.Minutes.SetMeetingMetadataAsync(id, "发布评审", start, null);
        await Until(() => Task.FromResult(File.Exists(Path.Combine(collision + "-02", "原始转写稿.md"))
            && !Directory.Exists(Path.GetDirectoryName(original))));
        Assert.Equal("手工文件", File.ReadAllText(note));
        using var index = new FileStream(Path.Combine(h.Paths.DataRoot, "transcript-export-index.json"), FileMode.Open,
            FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var reservation = Assert.Single(JsonSerializer.Deserialize<LegacyTranscriptLocation[]>(index)!);
        Assert.Equal(id, reservation.RecordingId);
        Assert.Equal(collision + "-02", Path.Combine(reservation.Root, reservation.Week, reservation.Stem));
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
        var obstruction = Path.Combine(h.Settings.OutputDirectory, "2026-11-23至2026-11-29");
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
        using (File.Open(original, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await h.Minutes.SetMeetingMetadataAsync(id, "解除占用后重命名", start, null);
            await h.Engine.RefreshExportsAsync(id);
            Assert.True(File.Exists(original));
            var index = File.ReadAllText(Path.Combine(h.Paths.DataRoot, "transcript-export-index.json"));
            Assert.Contains("Retired", index);
            Assert.Contains("PendingWrites", index);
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
        var published = TranscriptFile(h);
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(published)!, "原始响应")));
        var folder = await CreateLegacyTranscript(h, id, withDigests: true, append: true);
        var raw = Path.Combine(folder, "原始响应", "chunk-00000-attempt-001.json");
        Directory.CreateDirectory(Path.GetDirectoryName(raw)!);
        File.Copy(source, raw);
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
        Assert.DoesNotContain("RawResponsePath", File.ReadAllText(published));
        Assert.DoesNotContain("changed", File.ReadAllText(published));
        Assert.False(File.Exists(Path.ChangeExtension(published, ".json")));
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
        var published = TranscriptFile(h);
        var dir = Path.GetDirectoryName(published)!;
        var line = h.Store.GetUtterances(id).Single();
        var index = Path.Combine(h.Paths.DataRoot, "transcript-export-index.json");
        using (File.Open(published, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await h.Engine.UpdateTextAsync(line.Id, "interrupted-edit");
            Assert.Equal("interrupted-edit", h.Store.GetUtterances(id).Single().DisplayText);
            Assert.DoesNotContain("interrupted-edit", File.ReadAllText(published));
            Assert.Contains("PendingWrites", File.ReadAllText(index));
        }
        var userFile = Path.Combine(dir, "notes.txt");
        File.WriteAllText(userFile, "personal");
        await h.Engine.UpdateTextAsync(line.Id, revert ? null : "final-edit");
        var content = File.ReadAllText(TranscriptFile(h));
        Assert.DoesNotContain("interrupted-edit", content);
        Assert.Contains(revert ? line.OriginalText : "final-edit", content);
        Assert.DoesNotContain("PendingWrites", File.ReadAllText(index));
        Assert.False(File.Exists(Path.ChangeExtension(published, ".json")));
        Assert.False(File.Exists(Path.ChangeExtension(published, ".srt")));
        Assert.Equal("personal", File.ReadAllText(userFile));
    }

    [Fact]
    public async Task First_edit_of_a_legacy_export_publishes_a_complete_current_set_and_preserves_unverified_bytes()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start(backfillTitles: false);
        var legacy = await CreateLegacyTranscript(h, id, withDigests: false);
        var oldJson = Path.Combine(legacy, "转写稿.json");
        var indexPath = Path.Combine(h.Paths.DataRoot, "transcript-export-index.json");

        await h.Engine.UpdateTextAsync(h.Store.GetUtterances(id).Single().Id, "first edit after upgrade");

        var entries = JsonNode.Parse(File.ReadAllText(indexPath))!.AsArray();
        var entry = Assert.Single(entries, node => node?["FileName"] is not null)!;
        var folder = Path.Combine(h.Settings.OutputDirectory, entry["Week"]!.ToString(), entry["Stem"]!.ToString());
        Assert.NotEqual(Path.GetDirectoryName(oldJson), folder);
        var current = Assert.Single(Directory.GetFiles(folder));
        Assert.EndsWith("原始转写稿.md", current);
        Assert.Contains("first edit after upgrade", File.ReadAllText(current));
        Assert.Equal(4, Directory.GetFiles(legacy).Length);
        Assert.DoesNotContain("first edit after upgrade", File.ReadAllText(oldJson));
    }

    [Fact]
    public async Task The_first_refresh_of_a_legacy_folder_preserves_user_text_through_permanent_deletion()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start(backfillTitles: false);
        var legacy = await CreateLegacyTranscript(h, id, withDigests: false);
        var text = Path.Combine(legacy, "转写稿.txt");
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
        var archiveRoot = h.Settings.OutputDirectory;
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
        var folder = await CreateLegacyTranscript(h, id, withDigests: !oldIndex);
        var index = Path.Combine(h.Paths.DataRoot, "transcript-export-index.json");
        await h.Engine.RefreshExportsAsync(id);
        var current = TranscriptFile(h);
        Assert.NotEqual(folder, Path.GetDirectoryName(current));
        if (editedFile is not null) File.AppendAllText(Path.Combine(folder, editedFile), "  ");

        await h.Engine.DeleteRecordingsAsync([id], recycleImportedAudio: false);
        await h.Engine.PermanentlyDeleteRecordingAsync(id);

        Assert.Empty(JsonNode.Parse(File.ReadAllText(index))!.AsArray());
        Assert.False(File.Exists(current));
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Imported_audio_is_copied_only_when_selected_and_tracks_renames_without_moving_the_source(bool enabled)
    {
        await using var h = new Host();
        h.Settings.ArchiveImportedAudio = enabled;
        var id = h.Seed(RecordingState.Completed, name: "20261210_103000_例会.wav");
        var external = Path.Combine(h.Paths.DataRoot, "source.wav");
        File.WriteAllText(external, "unmodified audio");
        var source = SourceSnapshot.CaptureVersion(external, true);
        h.Store.SaveRecording(h.Store.GetRecording(id) with { ContentHash = source.Sha256 }, source);
        await h.Start(archiveMinutes: true, backfillTitles: false);
        var start = new DateTimeOffset(2026, 12, 10, 10, 30, 0, TimeSpan.FromHours(8));
        await h.Minutes.SetMeetingMetadataAsync(id, "项目例会", start, null);
        await h.Engine.RefreshExportsAsync(id);
        var folder = Path.Combine(h.Settings.OutputDirectory, "2026-12-07至2026-12-13", "2026-12-10 星期四", "10-30 项目例会");
        Assert.Equal(Path.Combine(folder, "原始转写稿.md"), TranscriptFile(h));
        var copy = Path.Combine(folder, "原始录音.wav");
        Assert.Equal(enabled, File.Exists(copy));
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => (await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveTargetPath is not null);
        await h.Minutes.SetMeetingMetadataAsync(id, "复盘", start.AddDays(5), null);
        await h.Engine.RefreshExportsAsync(id);
        var files = await h.Minutes.RefreshArchiveFilesAsync(id);
        Assert.Null(files.Warning);
        Assert.Equal(Path.Combine(h.Settings.OutputDirectory, "2026-12-14至2026-12-20", "2026-12-15 星期二", "10-30 复盘"), files.Folder);
        Assert.Equal(files.Folder, Path.GetDirectoryName(files.TranscriptFile));
        Assert.Equal(files.Folder, Path.GetDirectoryName(files.MinutesFile));
        Assert.False(Directory.Exists(Path.Combine(h.Settings.OutputDirectory, "2026-12-07至2026-12-13")));
        Assert.Equal(enabled ? 3 : 2, Directory.GetFiles(files.Folder!).Length);
        Assert.True(SourceSnapshot.Verify(source));
        Assert.Equal(enabled ? 2 : 1, h.Store.GetSources(id).Count);
        if (enabled)
        {
            var registered = Assert.Single(h.Store.GetSources(id), s => s.ArchivedCopy);
            Assert.Equal(Path.Combine(files.Folder!, "原始录音.wav"), registered.Path);
            Assert.True(SourceSnapshot.Verify(registered));
            Assert.Equal(source.Sha256, registered.Sha256);
        }
    }

    [Fact]
    public async Task Changed_external_audio_cannot_silently_replace_the_original_or_become_a_managed_file()
    {
        await using var h = new Host();
        h.Settings.ArchiveImportedAudio = true;
        var id = h.Seed(RecordingState.Completed);
        var path = Path.Combine(h.Paths.DataRoot, "external.mp3");
        File.WriteAllText(path, "original");
        var source = SourceSnapshot.CaptureVersion(path, true);
        h.Store.SaveRecording(h.Store.GetRecording(id) with { ContentHash = source.Sha256 }, source);
        File.WriteAllText(path, "changed outside the app");
        await h.Start(backfillTitles: false);
        Assert.Contains("原音有变动", await h.Engine.RefreshTranscriptArchiveAsync(id, default));
        Assert.True(File.Exists(TranscriptFile(h)));
        Assert.Empty(Directory.EnumerateFiles(h.Settings.OutputDirectory, "*.mp3", SearchOption.AllDirectories));
        Assert.Equal(source, Assert.Single(h.Store.GetSources(id)));
        Assert.Equal("changed outside the app", File.ReadAllText(path));
    }

    private static string TranscriptFile(Host h) =>
        Assert.Single(Directory.GetFiles(h.Settings.OutputDirectory, "原始转写稿.md", SearchOption.AllDirectories));

    private static async Task<string> CreateLegacyTranscript(Host h, Guid id, bool withDigests, bool append = false)
    {
        var root = h.Settings.OutputDirectory;
        const string week = "日期未知", stem = "历史录音";
        var directory = Directory.CreateDirectory(Path.Combine(root, "原始转写", week, stem)).FullName;
        var transcript = await h.Engine.GetTranscriptAsync(id);
        var hashes = new Dictionary<string, string>();
        foreach (var (extension, format) in new[] { ("json", ExportFormat.Json), ("txt", ExportFormat.Txt),
                     ("md", ExportFormat.Markdown), ("srt", ExportFormat.Srt) })
        {
            var name = $"转写稿.{extension}";
            var path = Path.Combine(directory, name);
            ExportService.Export(transcript, format, path);
            hashes[name] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        }
        var index = Path.Combine(h.Paths.DataRoot, "transcript-export-index.json");
        var entries = append ? JsonNode.Parse(File.ReadAllText(index))!.AsArray() : new JsonArray();
        entries.Add(JsonSerializer.SerializeToNode(new { Root = root, RecordingId = id, Week = week, Stem = stem,
            Digests = withDigests ? hashes : null }));
        File.WriteAllText(index, entries.ToJsonString());
        return directory;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Current_markdown_requires_verified_bytes_even_with_a_missing_digest(bool edit, bool missingDigest)
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start(backfillTitles: false);
        await h.Engine.RefreshExportsAsync(id);
        var file = TranscriptFile(h);
        var index = Path.Combine(h.Paths.DataRoot, "transcript-export-index.json");
        if (missingDigest)
        {
            var data = JsonNode.Parse(File.ReadAllText(index))!.AsArray();
            data.Single()!.AsObject().Remove("Digests");
            File.WriteAllText(index, data.ToJsonString());
        }
        if (edit) File.AppendAllText(file, "manual");
        await h.Engine.DeleteRecordingsAsync([id], false);
        await h.Engine.PermanentlyDeleteRecordingAsync(id);
        Assert.Equal(edit, File.Exists(file));
        if (edit) Assert.EndsWith("manual", File.ReadAllText(file));
        Assert.Empty(JsonNode.Parse(File.ReadAllText(index))!.AsArray());
    }

    private sealed record LegacyTranscriptLocation(string Root, Guid RecordingId, string Week, string Stem);

    [Fact]
    public async Task File_locator_reports_missing_html_without_losing_the_valid_transcript_or_rewriting_a_user_move()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start(archiveMinutes: true, backfillTitles: false);
        await h.Minutes.SetMeetingMetadataAsync(id, "文档核对", DateTimeOffset.UtcNow.AddMinutes(-1), null);
        await h.Engine.RefreshExportsAsync(id);
        await h.Minutes.QueueMeetingAsync(id);
        await Until(async () => File.Exists((await h.Minutes.GetMeetingAsync(id)).Meeting.ArchiveTargetPath));
        var row = (await h.Minutes.GetMeetingAsync(id)).Meeting;
        var files = h.Minutes.InspectArchiveFiles(row);
        Assert.True(File.Exists(files.MinutesFile));
        Assert.True(File.Exists(files.TranscriptFile));
        Assert.Equal(Path.GetDirectoryName(files.MinutesFile), files.Folder);
        File.Move(files.MinutesFile!, files.MinutesFile + ".outside");
        var missing = h.Minutes.InspectArchiveFiles(row);
        Assert.Equal(files.Folder, missing.Folder);
        Assert.Equal(files.TranscriptFile, missing.TranscriptFile);
        Assert.Null(missing.MinutesFile);
        Assert.Contains("纪要文件缺失", missing.Warning);
        Assert.False(File.Exists(files.MinutesFile));
        var requests = h.Generator.MeetingRequests;
        var refreshed = await h.Minutes.RefreshArchiveFilesAsync(id);
        Assert.Null(refreshed.Warning);
        Assert.True(File.Exists(refreshed.MinutesFile));
        Assert.True(File.Exists(files.MinutesFile + ".outside"));
        Assert.Equal(requests, h.Generator.MeetingRequests);
        Assert.Equal(0, h.Asr.Requests);
    }

    [Theory]
    [InlineData("owned")]
    [InlineData("busy")]
    [InlineData("edited")]
    public async Task Sole_speaker_exclusion_does_not_leak_through_a_previous_output_root(string mode)
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start(archiveMinutes: true, backfillTitles: false);
        await h.Engine.RefreshExportsAsync(id);
        var old = TranscriptFile(h);
        if (mode == "edited") File.AppendAllText(old, "人工批注");
        h.Settings.OutputDirectory = Path.Combine(h.Paths.DataRoot, "new-output");
        await h.Engine.RefreshExportsAsync(id);
        Assert.True(File.Exists(old));
        var speaker = Assert.Single((await h.Engine.GetTranscriptAsync(id)).Speakers);
        using (var hold = mode == "busy" ? File.Open(old, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
        {
            await h.Engine.SetSpeakerExclusionAsync(id, speaker.Key, true);
            var detail = await h.Minutes.GetMeetingAsync(id);
            Assert.Empty(detail.Source.Lines);
            Assert.True(detail.Source.CanRefreshArchive);
            var files = h.Minutes.InspectArchiveFiles(detail.Meeting);
            Assert.DoesNotContain("首段", File.ReadAllText(files.TranscriptFile!));
            Assert.Equal(mode != "owned", File.Exists(old));
            if (mode != "owned") Assert.Contains(old, files.Warning);
        }
        var refreshed = await h.Minutes.RefreshArchiveFilesAsync(id);
        Assert.Equal(mode == "edited", File.Exists(old));
        if (mode == "edited")
        {
            Assert.Contains(old, refreshed.Warning);
            Assert.EndsWith("人工批注", File.ReadAllText(old));
        }
        else Assert.Null(refreshed.Warning);
        Assert.Equal(0, h.Generator.MeetingRequests);
        Assert.Equal(0, h.Asr.Requests);
    }

    [Fact]
    public async Task Offline_output_directory_keeps_its_checkpoint_until_the_redaction_can_be_verified()
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        await h.Start(archiveMinutes: true, backfillTitles: false);
        await h.Engine.RefreshExportsAsync(id);
        var original = h.Settings.OutputDirectory;
        var old = TranscriptFile(h);
        h.Settings.OutputDirectory = Path.Combine(h.Paths.DataRoot, "current");
        Directory.Move(original, original + "-offline");
        var speaker = Assert.Single((await h.Engine.GetTranscriptAsync(id)).Speakers);
        await h.Engine.SetSpeakerExclusionAsync(id, speaker.Key, true);
        var offline = await h.Minutes.RefreshArchiveFilesAsync(id);
        Assert.Contains("恢复连接", offline.Warning);
        Assert.False(Directory.Exists(original));
        Directory.Move(original + "-offline", original);
        Assert.True(File.Exists(old));
        var online = await h.Minutes.RefreshArchiveFilesAsync(id);
        Assert.Null(online.Warning);
        Assert.False(File.Exists(old));
        Assert.DoesNotContain("首段", File.ReadAllText(online.TranscriptFile!));
        Assert.Equal(0, h.Generator.MeetingRequests);
    }
}
