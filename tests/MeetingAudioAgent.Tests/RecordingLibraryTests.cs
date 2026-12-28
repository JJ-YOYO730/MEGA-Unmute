using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using Xunit;

namespace MeetingAudioAgent.Tests;

public sealed class RecordingLibraryTests
{
    [Fact]
    public async Task New_profile_queues_only_captures_made_after_speech_configuration()
    {
        await using var fixture = new Fixture();
        var paths = new AppPaths(fixture.DataRoot);
        var credentials = new SettingsService(paths);
        var settings = credentials.Load();
        using var client = new DashScopeClient(settings, credentials);
        await using var engine = new AgentEngine(paths, settings, fixture.Store,
            new AudioService(paths, settings), client, new FixtureVoice(), recordingSpeechDetector: fixture.Speech);

        var beforeSetup = await engine.RegisterCapturedRecordingAsync(fixture.NewCapture(70));
        Assert.Equal(RecordingState.Ready, fixture.Store.GetRecording(beforeSetup).State);
        settings.ApiBaseUrl = "https://speech.invalid";
        credentials.SaveApiKey("fixture-key");
        var afterSetup = await engine.RegisterCapturedRecordingAsync(fixture.NewCapture(70));
        Assert.Equal(RecordingState.Queued, fixture.Store.GetRecording(afterSetup).State);
        Assert.Equal(RecordingState.Ready, fixture.Store.GetRecording(beforeSetup).State);
    }

    [Fact]
    public async Task Import_and_capture_keep_the_original_library_creation_time()
    {
        await using var fixture = new Fixture();
        var importedAt = fixture.Clock.Now;
        var (importedId, _) = await fixture.ImportAsync(61);
        Assert.Equal(importedAt, fixture.Store.GetRecording(importedId).CreatedAt);

        fixture.Clock.Now += TimeSpan.FromHours(1);
        var capturedAt = fixture.Clock.Now;
        var capture = fixture.NewCapture(61);
        await fixture.Engine.RegisterCapturedRecordingAsync(capture);
        fixture.Clock.Now += TimeSpan.FromHours(1);
        await fixture.Engine.ScanImportedDirectoryAsync(fixture.Settings.InputDirectories[0]);
        await fixture.Engine.RegisterCapturedRecordingAsync(capture);
        Assert.Equal(importedAt, fixture.Store.GetRecording(importedId).CreatedAt);
        Assert.Equal(capturedAt, fixture.Store.GetRecording(capture.Id).CreatedAt);
    }

    [Fact]
    public async Task Scan_failure_is_logged_and_published()
    {
        await using var fixture = new Fixture();
        string? message = null;
        fixture.Engine.StateChanged += (_, args) => message = args.Message;
        fixture.Engine.ReportScanFailure(new IOException("synthetic scan failure"));
        Assert.Contains("synthetic scan failure", message);
        Assert.Contains("synthetic scan failure", File.ReadAllText(Path.Combine(fixture.DataRoot, "scan-errors.log")));
    }

    [Fact]
    public async Task ShortCaptureIsFilteredOnceBeforeQueueAndCanBeRestored()
    {
        await using var fixture = new Fixture();
        fixture.Settings.AutoProcessNewRecordings = true;
        var capture = fixture.NewCapture(59.99);
        var notices = new List<string>();
        fixture.Engine.StateChanged += (_, args) => { if (args.Message is { } notice) notices.Add(notice); };

        await fixture.Engine.RegisterCapturedRecordingAsync(capture);
        await fixture.Engine.RegisterCapturedRecordingAsync(capture);

        var filtered = Assert.Single(await fixture.Engine.GetExcludedRecordingsAsync(RecordingVisibility.Filtered));
        Assert.Equal(capture.Id, filtered.Id);
        Assert.Contains("60 秒", filtered.FilterReason);
        Assert.Empty(await fixture.Engine.GetRecordingsAsync());
        Assert.Empty(fixture.Store.GetRecordingTranscriptSnapshots());
        Assert.Empty(fixture.Store.GetChunks());
        Assert.Empty(fixture.Store.GetAttempts());
        Assert.Equal(0, fixture.Speech.Calls);
        Assert.Equal("刚才的录音太短，已放到已过滤", Assert.Single(notices));
        Assert.True(File.Exists(capture.FilePath));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => fixture.Engine.EnqueueAsync([capture.Id]));

        await fixture.Engine.RestoreRecordingAsync(capture.Id);
        Assert.Empty(await fixture.Engine.GetExcludedRecordingsAsync(RecordingVisibility.Filtered));
        Assert.Equal(RecordingState.Ready, Assert.Single(await fixture.Engine.GetRecordingsAsync()).State);
        Assert.False(fixture.Store.HasAsrAttempts(capture.Id));
        await fixture.Engine.EnqueueAsync([capture.Id]);
        Assert.Equal(RecordingState.Queued, Assert.Single(await fixture.Engine.GetRecordingsAsync()).State);
        Assert.True(fixture.Store.GetRecording(capture.Id).RecordingFilterChecked);
        Assert.Equal(0, fixture.Asr.Calls);
    }

    [Theory]
    [InlineData(9999, true)]
    [InlineData(10000, false)]
    public async Task SpeechThresholdIsStrictAndPrecedesAnyAsrRequest(int speechMilliseconds, bool isFiltered)
    {
        await using var fixture = new Fixture();
        fixture.Speech.SpeechMilliseconds = speechMilliseconds;
        var capture = fixture.NewCapture(60);
        await fixture.Engine.RegisterCapturedRecordingAsync(capture);
        Assert.Equal(1, fixture.Speech.Calls);
        Assert.Equal(10_000L, fixture.Speech.Threshold);
        Assert.Equal(isFiltered ? RecordingVisibility.Filtered : RecordingVisibility.Library,
            fixture.Engine.GetRecordingVisibility(capture.Id));
        Assert.Equal(0, fixture.Asr.Calls);
    }

    [Fact]
    public async Task FailedLocalCheckLeavesCaptureAvailableForRetryAndSendsNothing()
    {
        await using var fixture = new Fixture();
        fixture.Speech.Unavailable = true;
        fixture.Settings.AutoProcessNewRecordings = true;
        var capture = fixture.NewCapture(70);
        await fixture.Engine.RegisterCapturedRecordingAsync(capture);
        await fixture.Engine.EnqueueAsync([capture.Id]);
        var row = Assert.Single(await fixture.Engine.GetRecordingsAsync());
        Assert.Equal(RecordingState.Ready, row.State);
        Assert.Contains("转写尚未提交", row.Error);
        Assert.Equal(0, fixture.Asr.Calls);
    }

    [Fact]
    public async Task FilterRetentionRecyclesOwnAudioAndRestoresItWithoutMovingImportedFiles()
    {
        await using var fixture = new Fixture();
        var capture = fixture.NewCapture(1);
        await fixture.Engine.RegisterCapturedRecordingAsync(capture);
        var imported = await fixture.ImportAsync(2, RecordingVisibility.Filtered);

        fixture.Clock.Now += TimeSpan.FromDays(7) + TimeSpan.FromHours(1);
        await fixture.Engine.MaintainRecordingRetentionAsync();

        Assert.False(File.Exists(capture.FilePath));
        Assert.True(File.Exists(imported.Path));
        var recycled = Assert.Single(await fixture.Engine.GetExcludedRecordingsAsync(RecordingVisibility.Filtered), item => item.AudioWasRecycled);
        Assert.Equal(capture.Id, recycled.Id);
        await fixture.Engine.RestoreRecordingAsync(capture.Id);
        Assert.True(File.Exists(capture.FilePath));
        Assert.Equal(RecordingVisibility.Library, fixture.Engine.GetRecordingVisibility(capture.Id));
        Assert.True(MeetingAudioAgent.Core.Intake.SourceSnapshot.Verify(Assert.Single(fixture.Store.GetSources(capture.Id))));
    }

    [Fact]
    public async Task BatchDeleteBlocksProcessingBeforeChangingAnyRecords()
    {
        await using var fixture = new Fixture();
        fixture.Settings.RecordingMinimumSeconds = fixture.Settings.RecordingSpeechMinimumSeconds = 0;
        var first = await fixture.ImportAsync(2);
        var busy = await fixture.ImportAsync(3);
        await fixture.Engine.EnqueueAsync([busy.Id]);

        Assert.Contains("转写", fixture.Engine.GetRecordingDeletionBlockReason(busy.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Engine.DeleteRecordingsAsync([first.Id, busy.Id], false));
        Assert.Equal(2, (await fixture.Engine.GetRecordingsAsync()).Count);
        Assert.Empty(await fixture.Engine.GetExcludedRecordingsAsync(RecordingVisibility.RecentlyDeleted));
        Assert.True(File.Exists(first.Path));
    }

    [Fact]
    public async Task DeleteUndoAndExpiryMaintainImportChoicesAndSuppressAutomaticReappearance()
    {
        await using var fixture = new Fixture();
        fixture.Settings.RecordingMinimumSeconds = fixture.Settings.RecordingSpeechMinimumSeconds = 0;
        var first = await fixture.ImportAsync(2);
        var second = await fixture.ImportAsync(3);
        await fixture.Engine.DeleteRecordingsAsync([first.Id], false);
        await fixture.Engine.DeleteRecordingsAsync([second.Id], true);
        Assert.True(File.Exists(first.Path));
        Assert.False(File.Exists(second.Path));
        Assert.Equal(2, (await fixture.Engine.GetExcludedRecordingsAsync(RecordingVisibility.RecentlyDeleted)).Count);
        await fixture.Engine.RestoreRecordingsAsync([first.Id, second.Id]);
        Assert.True(File.Exists(second.Path));
        Assert.Empty(await fixture.Engine.GetExcludedRecordingsAsync(RecordingVisibility.RecentlyDeleted));

        await fixture.Engine.DeleteRecordingsAsync([first.Id], false);
        fixture.Clock.Now += TimeSpan.FromDays(30);
        await fixture.Engine.MaintainRecordingRetentionAsync();
        Assert.Null(fixture.Store.FindRecording(first.Id));
        Assert.True(File.Exists(first.Path));
        await fixture.Engine.ScanAsync();
        Assert.Equal(second.Id, Assert.Single(await fixture.Engine.GetRecordingsAsync()).Id);
        Assert.Empty(await fixture.Engine.GetExcludedRecordingsAsync(RecordingVisibility.RecentlyDeleted));
    }

    [Fact]
    public async Task BatchRestoreChecksEveryDestinationBeforeRestoringAnyAudio()
    {
        await using var fixture = new Fixture();
        fixture.Settings.RecordingMinimumSeconds = fixture.Settings.RecordingSpeechMinimumSeconds = 0;
        var first = await fixture.ImportAsync(2);
        var second = await fixture.ImportAsync(3);
        await fixture.Engine.DeleteRecordingsAsync([first.Id, second.Id], true);
        Directory.CreateDirectory(second.Path);

        await Assert.ThrowsAsync<IOException>(() => fixture.Engine.RestoreRecordingsAsync([first.Id, second.Id]));
        Assert.False(File.Exists(first.Path));
        Assert.True(Directory.Exists(second.Path));
        Assert.Equal(2, (await fixture.Engine.GetExcludedRecordingsAsync(RecordingVisibility.RecentlyDeleted)).Count);

        Directory.Delete(second.Path);
        await fixture.Engine.RestoreRecordingsAsync([first.Id, second.Id]);
        Assert.True(File.Exists(first.Path));
        Assert.True(File.Exists(second.Path));
        Assert.Empty(await fixture.Engine.GetExcludedRecordingsAsync(RecordingVisibility.RecentlyDeleted));
    }

    [Fact]
    public async Task RecycleConsentCannotTransferToAReplacementAtTheSamePath()
    {
        await using var fixture = new Fixture();
        fixture.Settings.CompletionPolicy = CompletionPolicy.Strict;
        fixture.FailRecycle = true;
        var file = Path.Combine(fixture.Settings.InputDirectories[0], "replacement.wav");
        WavePcm.Write(file, new(16_000, 1, 16, new byte[32_000]));
        await fixture.Engine.ScanAsync();
        var first = Assert.Single(await fixture.Engine.GetRecordingsAsync());
        Assert.Equal(RecordingState.WaitingConfirmation, first.State);
        await fixture.Engine.DeleteRecordingsAsync([first.Id], true);

        WavePcm.Write(file, new(16_000, 1, 16, new byte[64_000]));
        await fixture.Engine.ScanAsync();
        var replacement = Assert.Single(await fixture.Engine.GetRecordingsAsync());
        Assert.NotEqual(first.Id, replacement.Id);
        Assert.Equal(32_044, Assert.Single(fixture.Store.GetSources(first.Id)).Length);
        fixture.FailRecycle = false;
        await fixture.Engine.MaintainRecordingRetentionAsync();
        Assert.Equal(64_044, new FileInfo(file).Length);
        Assert.False(Assert.Single(await fixture.Engine.GetExcludedRecordingsAsync(RecordingVisibility.RecentlyDeleted)).AudioWasRecycled);
    }

    [Fact]
    public async Task Capture_reaches_queue_while_import_speech_detection_waits()
    {
        await using var fixture = new Fixture();
        fixture.Settings.AutoProcessNewRecordings = true;
        var folder = fixture.Settings.InputDirectories[0];
        var audio = Path.Combine(folder, "archive.wav");
        WavePcm.Write(audio, new(16_000, 1, 16, new byte[32_000 * 70]));
        var speechStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSpeech = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Speech.Delay = async (path, ct) =>
        {
            if (!path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) return;
            speechStarted.TrySetResult();
            await releaseSpeech.Task.WaitAsync(ct);
        };

        var import = fixture.Engine.ScanImportedDirectoryAsync(folder);
        try
        {
            await speechStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var capture = fixture.NewCapture(80);
            var registered = await fixture.Engine.RegisterCapturedRecordingAsync(capture).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(capture.Id, registered);
            Assert.Equal(RecordingState.Queued, fixture.Store.GetRecording(registered).State);
            Assert.False(import.IsCompleted);
        }
        finally { releaseSpeech.TrySetResult(); }

        await import;
        Assert.Equal(RecordingState.Ready,
            Assert.Single(await fixture.Engine.GetRecordingsAsync(), row => row.SourcePath == audio).State);
        Assert.Equal(0, fixture.Asr.Calls);
    }

    [Fact]
    public async Task Import_only_visits_selected_directory_and_can_limit_it_to_one_level()
    {
        await using var fixture = new Fixture();
        fixture.Settings.AutoProcessNewRecordings = true;
        var other = Path.Combine(fixture.Settings.InputDirectories[0], "unrelated.wav");
        var selected = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(fixture.DataRoot)!, "selected")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(selected, "nested")).FullName;
        var audio = Path.Combine(selected, "selected.wav");
        WavePcm.Write(other, new(16_000, 1, 16, new byte[32_000 * 61]));
        WavePcm.Write(Path.Combine(child, "nested.wav"), new(16_000, 1, 16, new byte[32_000 * 62]));
        WavePcm.Write(audio, new(16_000, 1, 16, new byte[32_000 * 63]));
        var progress = new List<ScanProgress>();

        var result = await fixture.Engine.ScanImportedDirectoryAsync(selected, recursive: false, new ScanProgressRecorder(progress));

        Assert.Equal(audio, Assert.Single(result.Files));
        Assert.Empty(result.Errors);
        Assert.Equal(new ScanProgress(ScanPhase.Discovering, 0, 0), progress[0]);
        Assert.Equal(new ScanProgress(ScanPhase.Processing, 1, 1), progress[^1]);
        var recording = Assert.Single(await fixture.Engine.GetRecordingsAsync());
        Assert.Equal(audio, recording.SourcePath);
        Assert.Equal(RecordingState.Ready, recording.State);
        Assert.Equal(0, fixture.Asr.Calls);
    }

    [Fact]
    public async Task Stopping_scans_cancels_local_preparation_and_leaves_capture_registration_available()
    {
        await using var fixture = new Fixture();
        var selected = fixture.Settings.InputDirectories[0];
        WavePcm.Write(Path.Combine(selected, "pending.wav"), new(16_000, 1, 16, new byte[32_000 * 70]));
        var speechStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Speech.Delay = async (path, ct) =>
        {
            if (!path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) return;
            speechStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };

        var scan = fixture.Engine.ScanImportedDirectoryAsync(selected);
        await speechStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Engine.StopScansAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        Assert.Empty(await fixture.Engine.GetRecordingsAsync());

        var capture = fixture.NewCapture(80);
        Assert.Equal(capture.Id, await fixture.Engine.RegisterCapturedRecordingAsync(capture));
        Assert.Equal(capture.Id, Assert.Single(await fixture.Engine.GetRecordingsAsync()).Id);
    }

    [Fact]
    public async Task A_watcher_event_during_selected_import_schedules_a_follow_up_for_other_scope()
    {
        await using var fixture = new Fixture();
        var monitored = fixture.Settings.InputDirectories[0];
        await fixture.Engine.ScanAsync();
        var selected = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(fixture.DataRoot)!, "selected")).FullName;
        WavePcm.Write(Path.Combine(selected, "long-import.wav"), new(16_000, 1, 16, new byte[32_000 * 70]));
        var speechStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSpeech = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var screened = 0;
        fixture.Speech.Delay = async (_, ct) =>
        {
            if (Interlocked.Increment(ref screened) != 1) return;
            speechStarted.TrySetResult();
            await releaseSpeech.Task.WaitAsync(ct);
        };

        var unrelated = Path.Combine(monitored, "watched.wav");
        var imported = fixture.Engine.ScanImportedDirectoryAsync(selected);
        try
        {
            await speechStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            WavePcm.Write(unrelated, new(16_000, 1, 16, new byte[32_000 * 71]));
            // Keep the import blocked across the watcher's debounce interval.
            await Task.Delay(700);
            Assert.False(imported.IsCompleted);
        }
        finally { releaseSpeech.TrySetResult(); }
        Assert.Equal(1, (await imported).Found);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!(await fixture.Engine.GetRecordingsAsync()).Any(row => row.SourcePath == unrelated))
            await Task.Delay(50, timeout.Token);
    }

    [Fact]
    public async Task Scan_index_omits_page_samples_but_resave_and_imported_duplicates_keep_the_complete_capture()
    {
        await using var fixture = new Fixture();
        var (id, path) = await fixture.ImportAsync(61);
        var original = WithPageHistory(fixture, id);
        var index = fixture.Store.ReadIntakeIndex();
        Assert.Null(index.Recordings[id].Capture!.DingTalkSpeakerSamples);
        Assert.True(index.ProjectedRevisions.ContainsKey(id));
        Assert.Equal(original.Capture! with { DingTalkSpeakerSamples = null }, index.Recordings[id].Capture);

        var result = await fixture.Engine.ScanImportedDirectoryAsync(fixture.Settings.InputDirectories[0]);
        Assert.Empty(result.Errors);
        Assert.Equal(1, result.Ready);
        var saved = fixture.Store.GetRecording(id);
        Assert.True(saved.RecordingFilterChecked);
        Assert.False(saved.AutoEligible);
        Assert.Equal(original.Name, saved.Name);
        Assert.Equal(original.Capture.DingTalkSpeakerSamples, saved.Capture!.DingTalkSpeakerSamples);
        Assert.True(saved.Capture.MeetingPageSpeakerLabelsRevoked);

        var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(fixture.DataRoot)!, "copies")).FullName;
        File.Copy(path, Path.Combine(folder, "copy.wav"));
        var duplicates = await fixture.Engine.ScanImportedDirectoryAsync(folder);
        Assert.Equal(1, duplicates.Duplicates);
        Assert.Equal(id, Assert.Single(duplicates.ImportMatches).ExistingRecordingId);
        Assert.Equal(2, fixture.Store.GetSources(id).Count);
        Assert.Equal(original.Capture.DingTalkSpeakerSamples, Assert.Single(fixture.Store.GetRecordings()).Capture!.DingTalkSpeakerSamples);
        Assert.Equal(0, fixture.Asr.Calls);
    }

    [Theory]
    [InlineData("page")]
    [InlineData("confirmation")]
    [InlineData("exclude")]
    public async Task Scan_rejects_concurrent_page_only_edits_confirmation_and_exclusion(string edit)
    {
        await using var fixture = new Fixture();
        var (id, _) = await fixture.ImportAsync(61);
        var original = WithPageHistory(fixture, id);
        var source = Assert.Single(fixture.Store.GetSources(id));
        var other = new SqliteRepository(fixture.Store.Paths);
        var updatedPage = new DingTalkSpeakerSample(700, false, null) { WrongOutputUntilMs = 1700 };
        var changed = false;
        fixture.Speech.Delay = (_, _) =>
        {
            if (edit == "page")
                other.SaveRecording(original with { Capture = original.Capture! with { DingTalkSpeakerSamples = [updatedPage] } });
            else if (edit == "confirmation")
                other.SaveConfirmation(source);
            else
                other.SaveRecordingExclusions([RecordingExclusion.Filtered(id, fixture.Clock.Now, "excluded elsewhere")]);
            changed = true;
            return Task.CompletedTask;
        };

        var result = await fixture.Engine.ScanImportedDirectoryAsync(fixture.Settings.InputDirectories[0]);
        Assert.True(changed);
        Assert.Contains(result.Errors, error => error.Contains("再次扫描"));
        var saved = fixture.Store.GetRecording(id);
        Assert.False(saved.RecordingFilterChecked);
        Assert.True(saved.AutoEligible);
        if (edit == "page") Assert.Equal(updatedPage, Assert.Single(saved.Capture!.DingTalkSpeakerSamples!));
        else Assert.Equal(original.Capture!.DingTalkSpeakerSamples, saved.Capture!.DingTalkSpeakerSamples);
        Assert.Equal(edit == "exclude", fixture.Store.GetRecordingExclusion(id) is not null);
        Assert.Equal(edit == "confirmation", fixture.Store.IsConfirmed(source));
        Assert.Equal(0, fixture.Asr.Calls);
    }

    [Fact]
    public async Task Empty_scopes_still_probe_legacy_snapshots_and_reconnecting_reloads_sources_without_a_database_write()
    {
        await using var fixture = new Fixture();
        var (id, path) = await fixture.ImportAsync(61);
        var original = WithPageHistory(fixture, id);
        fixture.Store.SaveRecording(original with { DurationMs = null });
        fixture.Settings.InputDirectories.Clear();
        var legacy = fixture.Store.ReadIntakeIndex(includeSources: false);
        Assert.Empty(legacy.SourcesByPath);
        Assert.Null(legacy.Recordings[id].Capture!.DingTalkSpeakerSamples);
        Assert.Empty((await fixture.Engine.ScanAsync()).Files);
        var measured = fixture.Store.GetRecording(id);
        Assert.Equal(61_000, measured.DurationMs);
        Assert.Equal(original.Capture!.DingTalkSpeakerSamples, measured.Capture!.DingTalkSpeakerSamples);
        Assert.Empty(fixture.Store.ReadIntakeIndex(includeSources: false).Recordings);
        Assert.Empty((await fixture.Engine.ScanAsync()).Files);
        fixture.Settings.InputDirectories.Add(Path.GetDirectoryName(path)!);
        var rediscovered = await fixture.Engine.ScanAsync();
        Assert.Equal(1, rediscovered.Ready);
        Assert.Equal(id, Assert.Single(fixture.Store.GetRecordings()).Id);
        Assert.Single(fixture.Store.GetSources(id));
        Assert.Equal(0, fixture.Asr.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scan_keeps_excluded_sources_and_insertion_order_and_falls_back_to_full_unversioned_capture(bool missing)
    {
        await using var fixture = new Fixture();
        var first = new Recording(Guid.Parse("ffffffff-0000-0000-0000-000000000000"), "first", null, null, "one", RecordingState.Ready);
        var second = first with { Id = Guid.Parse("11111111-0000-0000-0000-000000000000"), Name = "second" };
        fixture.Store.SaveRecording(first);
        var original = WithPageHistory(fixture, first.Id);
        var path = Path.Combine(fixture.Settings.InputDirectories[0], "first.wav");
        var source = new SourceVersion(Guid.NewGuid(), path, 1000, fixture.Clock.Now, "fixture");
        // Store sources in reverse order: matching has always preferred the earliest recording.
        fixture.Store.SaveRecording(second, source);
        fixture.Store.SaveRecording(original, source with { Id = Guid.NewGuid() });
        fixture.Store.SaveRecordingExclusions([RecordingExclusion.Filtered(second.Id, fixture.Clock.Now, "filtered")]);
        using (var connection = SqliteDatabase.Open(fixture.Store.Paths.DatabasePath))
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = missing ? "DELETE FROM recording_source_revisions WHERE recording_id=$id"
                : "UPDATE recording_source_revisions SET revision='' WHERE recording_id=$id";
            cmd.Parameters.AddWithValue("$id", first.Id.ToString());
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }

        var index = fixture.Store.ReadIntakeIndex();
        Assert.Equal(new[] { first.Id, second.Id }, index.SourcesByPath[path.ToUpperInvariant()].Select(item => item.RecordingId));
        Assert.False(index.ProjectedRevisions.ContainsKey(first.Id));
        Assert.Equal(original.Capture!.DingTalkSpeakerSamples, index.Recordings[first.Id].Capture!.DingTalkSpeakerSamples);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scanned_saves_observe_a_second_connection_edit_committed_while_waiting_for_the_write_lock(bool durationOnly)
    {
        await using var fixture = new Fixture();
        var (id, _) = await fixture.ImportAsync(61);
        var original = WithPageHistory(fixture, id);
        fixture.Store.SaveRecording(original with { DurationMs = null });
        var index = fixture.Store.ReadIntakeIndex();
        var projected = index.Recordings[id];
        var source = Assert.Single(fixture.Store.GetSources(id));
        var excluded = fixture.Store.GetRecordingExclusions();

        // A WAL reader can see the old row while the editor holds the write lock. The scanner
        // must acquire its write transaction before checking the row it is about to persist.
        using var editor = SqliteDatabase.Open(fixture.Store.Paths.DatabasePath);
        using var edit = editor.BeginTransaction(deferred: false);
        using var change = editor.CreateCommand();
        change.Transaction = edit;
        change.CommandText = "UPDATE recordings SET payload=json_set(payload,'$.Capture.Title','标题已修订') WHERE id=$id";
        change.Parameters.AddWithValue("$id", id.ToString());
        Assert.Equal(1, change.ExecuteNonQuery());

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scan = Task.Run(() =>
        {
            entered.SetResult();
            return durationOnly
                ? fixture.Store.TrySaveScannedDuration(projected, 61_000)
                : fixture.Store.TrySaveScannedRecording(projected with { AutoEligible = false }, source,
                    [(projected, source)], index.ProjectedRevisions, excluded, null, false, true, null, null, null, out _);
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(300);
        edit.Commit();

        // A duration-only update can merge into the newly read capture. A projected scan
        // based on the prior revision must defer to the next pass.
        var committed = await scan.WaitAsync(TimeSpan.FromSeconds(10));
        var final = fixture.Store.GetRecording(id);
        Assert.Equal("标题已修订", final.Capture!.Title);
        Assert.Equal(original.Capture!.DingTalkSpeakerSamples, final.Capture.DingTalkSpeakerSamples);
        Assert.True(final.AutoEligible);
        Assert.Equal(durationOnly, committed);
        Assert.Equal(durationOnly ? 61_000L : (long?)null, final.DurationMs);
    }

    private static Recording WithPageHistory(Fixture fixture, Guid id)
    {
        var row = fixture.Store.GetRecording(id);
        return fixture.Store.SaveRecording(row with
        {
            AutoEligible = true, RecordingFilterChecked = false,
            Capture = new CaptureMetadata(fixture.Settings.OutputDirectory, "保留自定义标题", fixture.Clock.Now,
                fixture.Clock.Now.AddMinutes(1), false)
            {
                MeetingPageSpeakerLabelsRevoked = true,
                DingTalkSpeakerSamples =
                [
                    new(100, true, "本地姓名") { Provider = MeetingPageProvider.Feishu, ReliableName = true },
                    new(300, false, null) { Provider = MeetingPageProvider.WeCom, WrongOutputUntilMs = 1500 }
                ]
            }
        });
    }

    private sealed class ScanProgressRecorder(List<ScanProgress> progress) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => progress.Add(value);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "Unmute-Library-" + Guid.NewGuid().ToString("N"));
        internal readonly FakeClock Clock = new();
        internal readonly FakeSpeech Speech = new();
        internal readonly FakeAsr Asr = new();
        internal bool FailRecycle;
        internal string DataRoot => Path.Combine(root, "data");
        internal AppSettings Settings { get; }
        internal AgentEngine Engine { get; }
        internal SqliteRepository Store { get; }

        internal Fixture()
        {
            var paths = new AppPaths(Path.Combine(root, "data"));
            var inbox = Directory.CreateDirectory(Path.Combine(root, "inbox")).FullName;
            var bin = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
            Settings = new() { InputDirectories = [inbox], OutputDirectory = Path.Combine(root, "output"), StableSeconds = 0 };
            Store = new(paths);
            Store.Initialize();
            Engine = new(paths, Settings, Store, new AudioService(paths, Settings), Asr, new FixtureVoice(),
                timeProvider: Clock, recordingSpeechDetector: Speech,
                recycleAudio: path =>
                {
                    if (FailRecycle) throw new IOException("合成回收站暂不可用");
                    File.Move(path, Path.Combine(bin, Guid.NewGuid().ToString("N")));
                });
        }

        internal CapturedAudio NewCapture(double seconds)
        {
            var id = Guid.NewGuid();
            var archive = Directory.CreateDirectory(Path.Combine(root, "archive", "原始录音")).Parent!.FullName;
            var file = Path.Combine(archive, "原始录音", id.ToString("N") + ".mp3");
            File.WriteAllBytes(file, id.ToByteArray());
            var duration = TimeSpan.FromSeconds(seconds);
            return new(id, file, archive, "合成录音", Clock.Now, Clock.Now + duration, duration);
        }

        internal async Task<(Guid Id, string Path)> ImportAsync(int seconds, RecordingVisibility visibility = RecordingVisibility.Library)
        {
            var folder = Settings.InputDirectories[0];
            var path = Path.Combine(folder, "synthetic-" + seconds + ".wav");
            WavePcm.Write(path, new(16_000, 1, 16, new byte[32_000 * seconds]));
            await Engine.ScanImportedDirectoryAsync(folder);
            var row = Assert.Single(await Engine.GetExcludedRecordingsAsync(visibility), item => item.SourcePath == path);
            Assert.True(row.IsImported);
            return (row.Id, path);
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FakeClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeSpeech : IRecordingSpeechDetector
    {
        internal int Calls;
        internal long Threshold;
        internal long SpeechMilliseconds = 20_000;
        internal bool Unavailable;
        internal Func<string, CancellationToken, Task>? Delay;

        public async Task<long> CountSpeechAsync(string audioPath, long minimumMilliseconds, CancellationToken ct)
        {
            Calls++;
            Threshold = minimumMilliseconds;
            if (Unavailable) throw new FileNotFoundException("测试组件不可用");
            if (Delay is not null) await Delay(audioPath, ct);
            return SpeechMilliseconds;
        }
    }

    private sealed class FakeAsr : IAsrClient
    {
        internal int Calls;
        public Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default)
        {
            Calls++;
            throw new InvalidOperationException("未配置外部请求");
        }
    }

    private sealed class FixtureVoice : IVoiceService
    {
        public Task<VoiceStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(new VoiceStatus(false, "", null));
        public Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PersonProfile>>([]);
        public Task<VoiceMatchResult> MatchAsync(VoiceMatchRequest request, CancellationToken ct = default) =>
            throw new InvalidOperationException();
        public Task<PersonProfile> CreatePersonAsync(string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenamePersonAsync(Guid personId, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<VoiceSampleInfo>> GetSamplesAsync(Guid personId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<VoiceSampleInfo> RegisterSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveSampleAsync(Guid sampleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task MergePersonsAsync(Guid sourcePersonId, Guid targetPersonId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeletePersonAsync(Guid personId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task BackupAsync(string destinationPath, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Queue_projection_obeys_library_visibility_order_and_keeps_observations_out_of_summaries()
    {
        await using var fixture = new Fixture();
        var time = DateTimeOffset.UtcNow;
        var capture = new CaptureMetadata(fixture.DataRoot, "meeting", time, time.AddMinutes(1), false)
            { DingTalkSpeakerSamples = [new(400, true, "test")] };
        Guid Add(RecordingState state, Guid? parent = null)
        {
            var id = Guid.NewGuid();
            fixture.Store.SaveRecording(new(id, "item", null, null, "cfg", state) { Capture = capture, CombinedRecordingId = parent });
            return id;
        }
        var complete = Add(RecordingState.Completed);
        var manual = Add(RecordingState.Uncertain);
        var next = Add(RecordingState.Queued);
        var hidden = Add(RecordingState.Queued);
        var eligible = Add(RecordingState.Matching);
        Add(RecordingState.Queued, complete);
        var active = Add(RecordingState.Transcribing);
        fixture.Store.SaveRecordingExclusions([RecordingExclusion.Filtered(hidden, time, "short")]);
        Assert.Equal(new[] { manual, next, eligible, active }, fixture.Store.GetAsrWorkRecordings().Select(r => r.Id));
        var summaries = fixture.Store.GetLibrarySummaries((r, _, _) =>
        {
            Assert.Null(r.Capture!.DingTalkSpeakerSamples);
            return new RecordingSummary(r.Id, r.Name, r.State, null, null, null, 0, 0, null);
        });
        Assert.Equal(6, summaries.Count);
        Assert.DoesNotContain(summaries, r => r.Id == hidden);
        Assert.Single(fixture.Store.GetRecording(complete).Capture!.DingTalkSpeakerSamples!);
    }

    [Fact]
    public async Task Portable_layout_survives_a_rename_but_neither_changed_metadata_nor_changed_audio_is_accepted()
    {
        await using var fixture = new Fixture();
        var id = Guid.NewGuid();
        var audio = Path.Combine(fixture.DataRoot, "renamed.mp3");
        await using (var file = File.Create(audio))
        {
            PortableCaptureTag.WritePlaceholder(file);
            file.Write(new byte[130000]);
        }
        var reader = new CaptureArchiveReceipt(fixture.DataRoot, fixture.Settings.OutputDirectory);
        ImportedCapture? Inspect()
        {
            var bytes = File.ReadAllBytes(audio);
            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            return reader.Read(new(new(Guid.NewGuid(), audio, bytes.Length, DateTimeOffset.UtcNow, "test", sha), audio, sha), default);
        }
        Assert.Null(Inspect());
        var time = DateTimeOffset.UtcNow;
        await PortableCaptureTag.SealAsync(audio, id, time, time.AddMinutes(1), TimeSpan.FromMinutes(1), true, default);
        var restored = Assert.IsType<ImportedCapture>(Inspect());
        Assert.Equal(id, restored.Id);
        Assert.Equal(time, restored.Metadata.StartedAt);
        Assert.Equal(60000, restored.DurationMs);
        Assert.True(restored.Metadata.Interrupted);
        var original = File.ReadAllBytes(audio);
        foreach (var offset in new[] { 32, 48, 73, 102, 129, original.Length - 1 })
        {
            var damaged = original.ToArray();
            damaged[offset] ^= 1;
            File.WriteAllBytes(audio, damaged);
            Assert.Null(Inspect());
        }
    }

    [Theory]
    [InlineData("moved")]
    [InlineData("not-moved")]
    [InlineData("replaced")]
    public async Task Interrupted_archive_moves_recover_only_a_verified_database_path(string state)
    {
        await using var fixture = new Fixture();
        fixture.Settings.AutoProcessNewRecordings = false;
        var clip = fixture.NewCapture(70);
        var id = await fixture.Engine.RegisterCapturedRecordingAsync(clip);
        var source = Assert.Single(fixture.Store.GetSources(id));
        var destination = Path.Combine(clip.ArchiveRoot, "recovered.mp3");
        var folder = Directory.CreateDirectory(Path.Combine(fixture.DataRoot, "pending-audio-moves"));
        var path = Path.Combine(folder.FullName, source.Id.ToString("N") + ".json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new AgentEngine.PendingAudioMove(id, source, clip.ArchiveRoot, destination)));
        if (state != "not-moved") File.Move(source.Path, destination);
        if (state == "replaced") File.WriteAllText(destination, "external");
        await fixture.Engine.InitializeAsync(startScanner: false);
        Assert.Equal(state == "moved" ? destination : source.Path, Assert.Single(fixture.Store.GetSources(id)).Path);
        Assert.Equal(state == "replaced", File.Exists(path));
        Assert.Equal(state == "not-moved", File.Exists(source.Path));
        if (state == "replaced") Assert.Equal("external", File.ReadAllText(destination));
    }

    [Fact]
    public async Task Rebuilding_the_list_index_preserves_capture_samples_sources_and_continuation_order()
    {
        await using var fixture = new Fixture();
        var time = fixture.Clock.Now;
        Guid Seed(int offset)
        {
            var id = Guid.NewGuid();
            var name = $"archive-{offset}.mp3";
            var when = time.AddSeconds(offset);
            var capture = new CaptureMetadata(fixture.DataRoot, "例会需求评审", when, when.AddMinutes(1), false)
            {
                DingTalkSpeakerSamples = Enumerable.Range(0, 80).Select(i => new DingTalkSpeakerSample(i * 400, true, "样例")).ToArray()
            };
            fixture.Store.SaveRecording(new(id, name, id.ToString("N"), null, "cfg", RecordingState.Completed, DurationMs: 60_000)
                { Capture = capture }, new SourceVersion(id, Path.Combine(fixture.DataRoot, name), 100, when, "original"));
            return id;
        }
        var first = Seed(0);
        var second = Seed(61);
        var third = Seed(122);
        fixture.Store.SaveRecordingExclusions([RecordingExclusion.Filtered(third, time, "短会议")]);
        // A previous client can still write a complete JSON payload. A freshly added
        // projection must not require a new capture or persist its stripped metadata.
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = fixture.Store.Paths.DatabasePath, Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DROP INDEX recordings_list_brief; DROP INDEX sources_by_recording;";
            cmd.ExecuteNonQuery();
        }
        fixture.Store.Initialize();
        Assert.Equal(new[] { first, second }, fixture.Store.GetLibraryListing(default).Select(r => r.Metadata.Id));
        var continuation = Assert.Single(await fixture.Engine.GetContinuationSuggestionsAsync());
        Assert.Equal(first, continuation.FirstId);
        Assert.Equal(second, continuation.SecondId);
        Assert.Equal(1000L, continuation.GapMs);
        var rows = await fixture.Engine.GetRecordingsAsync();
        Assert.Equal(new[] { first, second }, rows.Select(r => r.Id));
        Assert.All(rows, row => Assert.False(row.IsImported));
        Assert.Equal(fixture.Store.GetSources(first).Single().Path, rows[0].SourcePath);
        var original = fixture.Store.GetRecording(first);
        fixture.Store.SaveRecording(original with { Name = "已更名", State = RecordingState.Failed, Error = "临时故障" });
        Assert.Empty(await fixture.Engine.GetContinuationSuggestionsAsync());
        var changed = (await fixture.Engine.GetRecordingsAsync()).First();
        Assert.Equal("已更名", changed.Name);
        Assert.Equal(RecordingState.Failed, changed.State);
        Assert.All(fixture.Store.GetLibraryListing(default), row => Assert.Null(row.Metadata.Capture!.DingTalkSpeakerSamples));
        Assert.All(new[] { first, second, third }, id => Assert.Equal(80, fixture.Store.GetRecording(id).Capture!.DingTalkSpeakerSamples!.Count));
    }
}
