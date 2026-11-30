using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using Xunit;

namespace MeetingAudioAgent.Tests;

public sealed class RecordingLibraryTests
{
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
}
