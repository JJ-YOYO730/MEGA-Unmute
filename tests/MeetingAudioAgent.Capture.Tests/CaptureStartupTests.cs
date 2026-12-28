using MeetingAudioAgent.App;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.Core.Settings;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class CaptureStartupTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("normal", true)]
    [InlineData("automatic-off", true)]
    [InlineData("disabled", false)]
    [InlineData("review", false)]
    [InlineData("diagnostics", false)]
    [InlineData("unconfigured", false)]
    [InlineData("corrupt", false)]
    [InlineData("migration", false)]
    public async Task Warmup_eligibility_does_not_start_the_controller_or_write_settings(string mode, bool expected)
    {
        var folder = Directory.CreateTempSubdirectory("capture-policy-");
        try
        {
            var paths = new AppPaths(Path.Combine(folder.FullName, "data"));
            var settings = new AppSettings { OutputDirectory = Path.Combine(folder.FullName, "archive") };
            var config = Path.Combine(paths.DataRoot, "capture-settings.json");
            if (mode != "unconfigured")
            {
                new CapturePreferences(paths, settings).Save(new()
                {
                    ArchiveRoot = settings.OutputDirectory, MicrophoneDeviceId = "selected",
                    AutoRecordMeetings = mode != "automatic-off", LegacySettingsMigrated = mode != "migration"
                });
                if (mode == "corrupt") File.WriteAllText(config, "{");
            }
            var original = File.Exists(config) ? File.ReadAllText(config) : null;
            await using var services = new AppServices(paths, settings, enableCapture: mode != "disabled",
                reviewOnly: mode == "review", calendarOffline: true, allowLegacyCaptureMigration: true);
            Assert.Equal(expected, services.CanWarmUpCapture(diagnostics: mode == "diagnostics"));
            Assert.True(services.CaptureRegistrationReady.IsCompletedSuccessfully);
            Assert.True(await services.CaptureRegistrationReady);
            Assert.False(services.Capture?.Current.IsInitialized ?? false);
            Assert.Equal(original, File.Exists(config) ? File.ReadAllText(config) : null);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task A_legacy_recorder_does_not_emit_a_false_ready_mark()
    {
        await using var app = new Fixture(automatic: true, legacyRunning: true);
        app.Startup.WarmUp();
        await app.Startup.ActivateAsync().WaitAsync(Timeout);
        Assert.True(app.Recorder.Current.BlockedByLegacyRecorder);
        Assert.False(app.Recorder.Current.CanStart);
        Assert.False(app.Recorder.Current.IsMonitoring);
        Assert.Equal(0, app.Marks);
        Assert.Equal(0, app.Opens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Warmup_can_finish_before_window_without_monitoring_or_changing_preferences(bool automatic)
    {
        await using var app = new Fixture(automatic);
        Assert.True(await app.Recorder.RegistrationReady);
        app.Startup.WarmUp();
        app.Startup.WarmUp();
        await app.Ready.Task.WaitAsync(Timeout);

        Assert.True(app.Recorder.Current.CanStart);
        Assert.True(app.Recorder.Current.IsInitialized);
        Assert.False(app.Recorder.Current.IsMonitoring);
        Assert.False(app.Recorder.Current.IsRecording);
        Assert.Equal(0, app.Scans);
        Assert.Equal(1, app.Discoveries);
        Assert.Equal(automatic, app.Recorder.Options.AutoRecordMeetings);
        Assert.Equal("chosen", app.Recorder.Options.MicrophoneDeviceId);
        Assert.True(app.Recorder.Options.FollowMeetingMicrophoneMute);
        Assert.False(app.Recorder.RegistrationReady.IsCompleted);

        await app.Startup.ActivateAsync();
        await app.Startup.ActivateAsync();
        Assert.Equal(automatic, app.Recorder.Current.IsMonitoring);
        if (automatic) await app.Scanned.Task.WaitAsync(Timeout);
        Assert.True(await app.Startup.BindLibraryAsync(Task.FromResult(true)));
        Assert.True(await app.Recorder.RegistrationReady);
        Assert.Equal(1, app.Marks);
        Assert.Equal(1, app.Loads);
        Assert.Equal(0, app.Saves);
        Assert.Equal(0, app.Opens);
        Assert.False(app.Recorder.Current.IsRecording);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Library_gate_precedes_screening_file_publication_and_registration(bool warm)
    {
        await using var app = new Fixture();
        var entry = app.SeedJournal();
        if (warm)
        {
            app.Startup.WarmUp();
            await app.Ready.Task.WaitAsync(Timeout);
            Assert.True(app.Recorder.Current.IsRegistering);
            Assert.False(app.Recorder.RegistrationReady.IsCompleted);
        }
        var library = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bound = app.Startup.BindLibraryAsync(library.Task);
        await app.Startup.ActivateAsync().WaitAsync(Timeout);
        Assert.True(app.Recorder.Current.CanStart);
        Assert.False(app.Recorder.RegistrationReady.IsCompleted);
        Assert.True(File.Exists(entry.PartialPath));
        Assert.False(File.Exists(entry.FinalPath));
        Assert.Equal(0, app.Screenings);
        Assert.Equal(0, app.Registrations);

        library.SetResult(true);
        Assert.True(await bound.WaitAsync(Timeout));
        await app.Processed.Task.WaitAsync(Timeout);
        Assert.Equal(1, app.Screenings);
        Assert.Equal(1, app.Registrations);
        Assert.Empty(app.Recorder.Current.Pending);
        Assert.Equal("fixture", File.ReadAllText(entry.FinalPath));
        Assert.False(File.Exists(entry.PartialPath));
        Assert.Equal(1, app.Marks);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("canceled")]
    [InlineData("exiting")]
    [InlineData("window-failed")]
    [InlineData("exit-during-load")]
    public async Task Failed_startup_unblocks_pending_worker_without_touching_the_staged_file(string cause)
    {
        await using var app = new Fixture();
        var entry = app.SeedJournal();
        app.Startup.WarmUp();
        await app.Ready.Task.WaitAsync(Timeout);
        var ready = app.Recorder.RegistrationReady;
        switch (cause)
        {
            case "error":
                await Assert.ThrowsAsync<IOException>(() => app.Startup.BindLibraryAsync(Task.FromException<bool>(new IOException())));
                break;
            case "canceled":
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    app.Startup.BindLibraryAsync(Task.FromCanceled<bool>(new CancellationToken(true))));
                break;
            case "exiting":
                Assert.False(await app.Startup.BindLibraryAsync(Task.FromResult(false)));
                break;
            case "window-failed":
                await app.Startup.DrainAsync().WaitAsync(Timeout);
                break;
            case "exit-during-load":
                var late = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var pending = app.Startup.BindLibraryAsync(late.Task);
                await app.Startup.Abort().WaitAsync(Timeout);
                Assert.False(await ready.WaitAsync(Timeout));
                late.SetResult(true);
                await pending;
                break;
        }

        Assert.False(await ready.WaitAsync(Timeout));
        if (cause is "window-failed" or "exit-during-load")
        {
            // Confirmed exit cancels the worker. Leave the existing journal untouched.
            Assert.False(app.Recorder.Current.IsRegistering);
            Assert.False(app.Recorder.Current.CanStart);
        }
        else
        {
            await app.Processed.Task.WaitAsync(Timeout);
            Assert.Contains("资料库尚未就绪", app.Recorder.Current.Issue);
        }
        Assert.Equal(0, app.Screenings);
        Assert.Equal(0, app.Registrations);
        Assert.Equal("fixture", File.ReadAllText(entry.PartialPath));
        Assert.False(File.Exists(entry.FinalPath));
        Assert.True(Assert.Single(app.Recorder.Current.Pending).CanRecover);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exit_during_device_preparation_never_activates_a_late_monitor_or_reports_ready(bool warm)
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = new Fixture(automatic: true, loading: () =>
        {
            entered.TrySetResult();
            if (!release.Wait(Timeout)) throw new TimeoutException();
        });
        if (warm) app.Startup.WarmUp();
        var library = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var binding = app.Startup.BindLibraryAsync(library.Task);
        var activation = app.Startup.ActivateAsync();
        await entered.Task.WaitAsync(Timeout);
        Task closing;
        try
        {
            Assert.False(activation.IsCompleted);
            closing = app.Startup.Abort();
            Assert.Same(closing, app.Startup.Abort());
            Assert.False(closing.IsCompleted);
            Assert.False(await app.Recorder.RegistrationReady.WaitAsync(Timeout));
        }
        finally { release.Set(); }
        await activation.WaitAsync(Timeout);
        await closing.WaitAsync(Timeout);
        library.SetResult(true);
        await binding;
        await app.Startup.DrainAsync().WaitAsync(Timeout);
        Assert.Equal(0, app.Marks);
        Assert.False(app.Recorder.Current.IsMonitoring);
        Assert.False(app.Recorder.Current.CanStart);
        Assert.Equal(0, app.Discoveries);
        Assert.Equal(0, app.Scans);
        Assert.Equal(0, app.Opens);
    }

    [Fact]
    public async Task Warmup_failure_reaches_the_existing_window_error_path_only_once()
    {
        await using var app = new Fixture(loading: () => throw new InvalidDataException("corrupt fixture"));
        app.Startup.WarmUp();
        var failure = await Assert.ThrowsAsync<InvalidDataException>(app.Startup.ActivateAsync);
        Assert.True(MainWindow.IsCaptureInitializationError(failure));
        await app.Startup.DrainAsync().WaitAsync(Timeout);
        Assert.False(await app.Recorder.RegistrationReady);
        Assert.Equal(1, app.Loads);
        Assert.Equal(0, app.Discoveries);
        Assert.Equal(0, app.Marks);
    }

    private sealed class Fixture : ICaptureEndpoints, IAsyncDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("capture-startup-");
        private string State => Path.Combine(_root.FullName, "data", "capture");
        private string Archive => Path.Combine(_root.FullName, "archive");
        internal readonly RecordingCaptureController Recorder;
        internal readonly CaptureStartup Startup;
        internal int Opens, Loads, Saves, Scans, Discoveries, Screenings, Registrations, Marks;
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Processed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Scanned = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Fixture(bool automatic = false, Action? loading = null, bool legacyRunning = false)
        {
            var platform = new CapturePlatform(TimeProvider.System, this, _ =>
            {
                Interlocked.Increment(ref Scans);
                Scanned.TrySetResult();
                return new([], true);
            }, _ => MeetingMuteState.Unknown, () => null, () => legacyRunning, () => false, "");
            Recorder = new RecordingCaptureController(() =>
            {
                Interlocked.Increment(ref Loads);
                loading?.Invoke();
                return new() { ArchiveRoot = Archive, AutoRecordMeetings = automatic, MicrophoneDeviceId = "chosen" };
            }, _ => Interlocked.Increment(ref Saves), (_, _) =>
            {
                Interlocked.Increment(ref Registrations);
                return Task.CompletedTask;
            }, State, false, platform)
            {
                ScreenCapture = (_, _, _) =>
                {
                    Interlocked.Increment(ref Screenings);
                    return Task.FromResult<(string?, string?)>((null, null));
                }
            };
            Recorder.Changed += (_, _) =>
            {
                if (!Recorder.Current.IsRegistering && Recorder.Current is { LastSavedPath: not null } or { IsRecoveryIssue: true })
                    Processed.TrySetResult();
            };
            Startup = new(Recorder, name =>
            {
                Assert.Equal("recorder-ready", name);
                Interlocked.Increment(ref Marks);
                Ready.TrySetResult();
            });
        }

        internal CaptureJournalEntry SeedJournal()
        {
            // A plain-text sentinel exercises journal recovery. No audio or encoder is used.
            var id = Guid.NewGuid();
            var start = DateTimeOffset.UnixEpoch;
            var entry = new CaptureJournalEntry(id, Archive, "fixture", null, start, false,
                TargetPath: CaptureJournalEntry.StagingPath(Archive, id)) { DestinationPath = Path.Combine(Archive, "fixture.txt") };
            Directory.CreateDirectory(Archive);
            File.WriteAllText(entry.PartialPath, "fixture");
            var report = new CaptureReport(id, entry.Title, start, start.AddSeconds(10), TimeSpan.FromSeconds(10),
                false, null, null, null, "", 0, 0, 0, 0, 0, []);
            return new CaptureArchive(State).Seal(entry, report, interrupted: false);
        }

        public IReadOnlyList<CaptureMicrophone> Microphones()
        {
            Interlocked.Increment(ref Discoveries);
            return [new("chosen", "fixture")];
        }

        public string? DefaultId(CaptureChannel channel) => null;

        public ICaptureEndpoint Start(CaptureChannel channel, string? id)
        {
            Interlocked.Increment(ref Opens);
            throw new InvalidOperationException("No audio devices in this fixture.");
        }

        public async ValueTask DisposeAsync()
        {
            await Startup.DrainAsync();
            await Recorder.DisposeAsync();
            _root.Delete(recursive: true);
        }
    }
}
