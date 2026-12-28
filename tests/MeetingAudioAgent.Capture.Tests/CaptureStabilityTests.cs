using MeetingAudioAgent.App;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.Core.Settings;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class CaptureStabilityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "MeetingAudioAgent.Capture.Tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Speaker_switches_apply_before_the_recorder_or_meeting_import_starts(bool enabled)
    {
        var paths = new AppPaths(Path.Combine(_root, "data"));
        var settings = new AppSettings { OutputDirectory = Path.Combine(_root, "archive") };
        var preferences = new CapturePreferences(paths, settings);
        preferences.Save(new RecordingCaptureOptions
        {
            ArchiveRoot = settings.OutputDirectory,
            AutoRecordMeetings = false, MeetingPageSpeakerLabelsEnabled = enabled
        });
        await using var app = new AppServices(paths, settings, enableCapture: true, calendarOffline: true);
        Assert.False(app.Capture!.Current.IsInitialized);
        Assert.Equal(enabled, app.Engine.DingTalkSpeakerLabelsEnabled);
        Assert.Equal(enabled, app.Engine.MeetingPageSpeakerLabelsEnabled);
    }

    [Fact]
    public void NewProfileEnablesMeetingAutomationAndHonorsSavedOptOuts()
    {
        var paths = new AppPaths(_root);
        var service = new SettingsService(paths);
        var settings = service.Load();
        var capture = new CapturePreferences(paths, settings);
        var options = capture.Load();
        Assert.True(options.AutoRecordMeetings);
        Assert.True(settings.ArchiveImportedAudio);
        settings.OutputDirectory = Path.Combine(_root, "..", "new-archive");
        Assert.Equal(settings.OutputDirectory, capture.Load().ArchiveRoot);
        Assert.True(settings.AutoProcessNewRecordings);
        Assert.True(settings.AutoGenerateMinutes);
        Assert.False(options.MeetingPageSpeakerLabelsEnabled);
        Assert.False(options.LearnVoiceFromMeetingPage);
        Assert.False(options.WriteMeetingPageVoices);

        settings.AutoProcessNewRecordings = false;
        settings.AutoGenerateMinutes = false;
        service.Save(settings);
        capture.Save(options with { AutoRecordMeetings = false });
        Assert.False(capture.Load().AutoRecordMeetings);
        Assert.Equal(settings.OutputDirectory, capture.Load().ArchiveRoot);
        Assert.False(service.Load().AutoProcessNewRecordings);
        Assert.False(service.Load().AutoGenerateMinutes);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void LegacySpeakerSwitchesMergeAndCanBeTurnedOff(bool dingTalk, bool otherPlatforms, bool expected)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "capture-settings.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new
        {
            DingTalkSpeakerLabelsEnabled = dingTalk,
            MeetingPageSpeakerLabelsEnabled = otherPlatforms,
            LearnVoiceFromMeetingPage = true
        }));
        var preferences = new CapturePreferences(new AppPaths(_root), new AppSettings());
        var options = preferences.Load();
        Assert.Equal(expected, options.MeetingPageSpeakerLabelsEnabled);
        Assert.True(options.LearnVoiceFromMeetingPage);
        Assert.False(options.WriteMeetingPageVoices);
        preferences.Save(options with { MeetingPageSpeakerLabelsEnabled = false });
        Assert.False(preferences.Load().MeetingPageSpeakerLabelsEnabled);
        Assert.DoesNotContain("DingTalkSpeakerLabelsEnabled", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("app")]
    [InlineData("app.20261010-032122-176Z")]
    [InlineData("app.20261126-023316-435Z")]
    public void TrustsRegularFeishuExecutablesAcrossVersions(string version)
    {
        var executable = CreateExecutable(version);
        Assert.True(WindowsMeetingMute.IsTrustedFeishuExecutable(executable, _root));
    }

    [Fact]
    public void RejectsFeishuPathSpoofsAndTraversal()
    {
        const string version = "app.20261126-023316-435Z";
        CreateExecutable(version);
        CreateExecutable("app");
        foreach (var spoof in new[]
        {
            Path.Combine(_root, "Feishu", "app", "nested", "Feishu.exe"),
            Path.Combine(_root, "Feishu", "app", "Other.exe"),
            Path.Combine(_root, "Feishu", "app ", "Feishu.exe"),
            Path.Combine(_root, "Feishu", "application", "Feishu.exe"),
            Path.Combine("Feishu", version, "Feishu.exe"),
            Path.Combine(_root, "Feishu-copy", version, "Feishu.exe"),
            Path.Combine(_root, "other", "..", "Feishu", version, "Feishu.exe"),
            Path.Combine(_root, "Feishu", version, ".", "Feishu.exe"),
            Path.Combine(_root, "Feishu", version, "nested", "Feishu.exe"),
            Path.Combine(_root, "Feishu", "not-a-version", "Feishu.exe"),
            Path.Combine(_root, "Feishu", "app.", "Feishu.exe"),
            Path.Combine(_root, "Feishu", version, "Feishu.exe:stream"),
            Path.Combine(_root, "Feishu", version, "Other.exe")
        })
        {
            Assert.False(WindowsMeetingMute.IsTrustedFeishuExecutable(spoof, _root));
        }
    }

    [Theory]
    [InlineData("app", 0)]
    [InlineData("app", 1)]
    [InlineData("app", 2)]
    [InlineData("app.20261126-023316-435Z", 0)]
    [InlineData("app.20261126-023316-435Z", 1)]
    [InlineData("app.20261126-023316-435Z", 2)]
    public void RejectsReparsePointsAtEveryFeishuPathLevel(string version, int level)
    {
        var executable = CreateExecutable(version);
        var segments = new[] { Path.Combine(_root, "Feishu"), Path.Combine(_root, "Feishu", version), executable };
        Assert.False(WindowsMeetingMute.IsTrustedFeishuExecutable(executable, _root, path =>
            File.GetAttributes(path) | (path == segments[level] ? FileAttributes.ReparsePoint : 0)));
    }

    [Fact]
    public void MutedObservationExpiresImmediatelyAfterMaximumAge()
    {
        var clock = new ControlledClock();
        var confirmed = new MeetingMuteObservation(MeetingMuteState.Muted, clock.GetTimestamp(), "已确认会议客户端静音");

        clock.Advance(MeetingMuteObservation.MaximumAge);
        Assert.Equal(MeetingMuteState.Muted, confirmed.Fresh(clock).State);
        clock.Advance(TimeSpan.FromTicks(1));
        var expired = confirmed.Fresh(clock);
        Assert.Equal(MeetingMuteState.Unknown, expired.State);
        Assert.Contains("已过期", expired.Message);
        Assert.Contains("录音优先", expired.Message);
        Assert.Contains("可手动关闭麦克风录音", expired.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownOrUnverifiedProbeImmediatelyReplacesPreviousMute(bool unverified)
    {
        var clock = new ControlledClock();
        var meeting = new AudioMeeting(23, "Feishu", "模拟会议", "out");
        var scan = new AudioSessionScan([meeting], true);
        var recording = Guid.NewGuid();
        var state = (int)MeetingMuteState.Muted;
        var monitor = new MeetingMuteMonitor(clock, _ => (MeetingMuteState)Volatile.Read(ref state));
        MeetingMuteObservation Poll() => monitor.Poll(recording, meeting, scan, enabled: true);

        await WaitForObservationAsync(Poll, MeetingMuteState.Muted);
        clock.Advance(TimeSpan.FromSeconds(1));
        var degradedState = unverified ? MeetingMuteState.UnverifiedInstallation : MeetingMuteState.Unknown;
        Volatile.Write(ref state, (int)degradedState);
        var degraded = await WaitForObservationAsync(Poll, degradedState);
        Assert.Equal(degradedState, degraded.Fresh(clock).State);
        if (unverified) Assert.Contains("安装路径未通过验证", degraded.Message);
        Assert.Contains("可手动关闭麦克风录音", degraded.Message);
    }

    [Fact]
    public async Task TimedOutProbeLeavesMicrophoneOpenAndSurfacesPersistentFailure()
    {
        var clock = new ControlledClock();
        var meeting = new AudioMeeting(23, "Feishu", "模拟会议", "out");
        var scan = new AudioSessionScan([meeting], true);
        var recording = Guid.NewGuid();
        var finishProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var monitor = new MeetingMuteMonitor(clock, _ =>
        {
            if (Interlocked.Increment(ref calls) == 1) return MeetingMuteState.Muted;
            startedProbe.TrySetResult();
            finishProbe.Task.Wait(TimeSpan.FromSeconds(12));
            return MeetingMuteState.Unknown;
        });
        MeetingMuteObservation Poll() => monitor.Poll(recording, meeting, scan, enabled: true);
        try
        {
            await WaitForObservationAsync(Poll, MeetingMuteState.Muted);
            clock.Advance(TimeSpan.FromSeconds(1));
            Poll();
            await startedProbe.Task.WaitAsync(TimeSpan.FromSeconds(5));

            clock.Advance(TimeSpan.FromSeconds(3));
            var timeout = Poll();
            Assert.Equal(MeetingMuteState.Unknown, timeout.State);
            Assert.Contains("超时", timeout.Message);
            Assert.Contains("可手动关闭麦克风录音", timeout.Message);

            clock.Advance(TimeSpan.FromSeconds(7));
            var persistentFailure = Poll();
            Assert.Equal(MeetingMuteState.Unknown, persistentFailure.State);
            Assert.Contains("超时", persistentFailure.Message);
            Assert.Contains("录音优先", persistentFailure.Message);
            Assert.Contains("可手动关闭麦克风录音", persistentFailure.Message);
            Assert.Equal(2, Volatile.Read(ref calls));
        }
        finally { finishProbe.TrySetResult(); }
    }

    [Theory]
    [InlineData("no-session")]
    [InlineData("multiple-sessions")]
    [InlineData("disabled")]
    public async Task UnavailableAmbiguousOrDisabledContextClearsConfirmedMute(string context)
    {
        var clock = new ControlledClock();
        var meeting = new AudioMeeting(23, "Feishu", "模拟会议", "out");
        var scan = new AudioSessionScan([meeting], true);
        var recording = Guid.NewGuid();
        var monitor = new MeetingMuteMonitor(clock, _ => MeetingMuteState.Muted);

        await WaitForObservationAsync(() => monitor.Poll(recording, meeting, scan, enabled: true), MeetingMuteState.Muted);
        var updatedScan = context switch
        {
            "no-session" => AudioSessionScan.Unavailable,
            "multiple-sessions" => new AudioSessionScan([meeting, new(24, "Feishu", "另一场会议", "out")], true),
            _ => scan
        };
        var enabled = context != "disabled";
        var changed = monitor.Poll(recording, meeting, updatedScan, enabled);
        Assert.Equal(enabled ? MeetingMuteState.Unknown : MeetingMuteState.Disabled, changed.State);
        if (enabled) Assert.Contains("可手动关闭麦克风录音", changed.Message);
    }

    [Theory]
    [InlineData("toggle-follow")]
    [InlineData("switch-recording")]
    [InlineData("ambiguous-session")]
    [InlineData("unavailable-session")]
    public async Task LateProbeCannotRestoreMuteAfterItsContextChanges(string change)
    {
        var clock = new ControlledClock();
        var meeting = new AudioMeeting(23, "Feishu", "模拟会议", "out");
        var scan = new AudioSessionScan([meeting], true);
        var recording = Guid.NewGuid();
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOldProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var monitor = new MeetingMuteMonitor(clock, _ =>
        {
            if (Interlocked.Increment(ref calls) != 1) return MeetingMuteState.Unmuted;
            probeStarted.TrySetResult();
            releaseOldProbe.Task.Wait(TimeSpan.FromSeconds(12));
            return MeetingMuteState.Muted;
        });
        MeetingMuteObservation Poll() => monitor.Poll(recording, meeting, scan, enabled: true);

        try
        {
            Poll();
            await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (change == "switch-recording") recording = Guid.NewGuid();
            else if (change == "toggle-follow")
                Assert.Equal(MeetingMuteState.Disabled, monitor.Poll(recording, meeting, scan, enabled: false).State);
            else
            {
                var interrupted = change == "ambiguous-session"
                    ? new AudioSessionScan([meeting, new(24, "Feishu", "另一场会议", "out")], true) : AudioSessionScan.Unavailable;
                Assert.Equal(MeetingMuteState.Unknown, monitor.Poll(recording, meeting, interrupted, enabled: true).State);
            }
            Assert.Equal(MeetingMuteState.Unknown, Poll().State);
            releaseOldProbe.TrySetResult();
            await EventuallyAsync(() =>
            {
                var state = Poll().State;
                Assert.NotEqual(MeetingMuteState.Muted, state);
                return state == MeetingMuteState.Unmuted;
            });
        }
        finally { releaseOldProbe.TrySetResult(); }
    }

    [Theory]
    [InlineData("null", typeof(InvalidDataException))]
    [InlineData("{ malformed", typeof(System.Text.Json.JsonException))]
    public void InvalidCaptureConfigurationIsHandledLocally(string contents, Type errorType)
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "capture-settings.json"), contents);
        var preferences = new CapturePreferences(new AppPaths(_root), new AppSettings());
        var error = Record.Exception(() => preferences.Load());
        Assert.NotNull(error);
        Assert.True(errorType.IsInstanceOfType(error));
        Assert.True(MainWindow.IsCaptureInitializationError(error));
    }

    [Fact]
    public async Task IdleMonitorThrottlesEnumerationAndRestoresFastPollingForAutoRecording()
    {
        var clock = new ControlledClock();
        var endpoints = new CountingEndpoints();
        var legacyChecks = 0;
        var scans = 0;
        var platform = new CapturePlatform(clock, endpoints,
            _ => { Interlocked.Increment(ref scans); return new([], true); }, _ => MeetingMuteState.Unknown,
            () => null, () => { Interlocked.Increment(ref legacyChecks); return false; }, () => false, "");
        var options = new RecordingCaptureOptions { ArchiveRoot = Path.Combine(_root, "audio") };
        await using var controller = new RecordingCaptureController(() => options, _ => { }, (_, _) => Task.CompletedTask,
            Path.Combine(_root, "state"), false, platform);
        await controller.InitializeAsync();

        Assert.Equal(TimeSpan.FromSeconds(2.5), clock.Timer.Period);
        Assert.Equal(1, endpoints.Enumerations);
        Assert.Equal(1, Volatile.Read(ref legacyChecks));
        clock.Advance(TimeSpan.FromSeconds(2.5));
        clock.Timer.Fire();
        await EventuallyAsync(() => Volatile.Read(ref legacyChecks) == 2);
        Assert.Equal(1, endpoints.Enumerations);
        Assert.Equal(0, Volatile.Read(ref scans));

        clock.Advance(TimeSpan.FromSeconds(17.5));
        clock.Timer.Fire();
        await EventuallyAsync(() => endpoints.Enumerations == 2);

        await controller.UpdateOptionsAsync(current => current with { AutoRecordMeetings = true });
        Assert.Equal(TimeSpan.FromMilliseconds(250), clock.Timer.Period);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        clock.Timer.Fire();
        await EventuallyAsync(() => Volatile.Read(ref scans) == 1);
    }

    [Fact]
    public async Task AutoMonitorCoalescesDeviceChangesAndBacksOffUnneededIdlePolls()
    {
        var clock = new ControlledClock();
        var endpoints = new CountingEndpoints();
        var legacy = 0;
        var scans = 0;
        Action? changed = null;
        var lease = new WatchLease();
        var platform = new CapturePlatform(clock, endpoints,
            _ => { Interlocked.Increment(ref scans); return new([], true); }, _ => MeetingMuteState.Unknown,
            () => null, () => { Interlocked.Increment(ref legacy); return false; }, () => false, "")
        { WatchDevices = signal => { changed = signal; return lease; } };
        var options = new RecordingCaptureOptions { AutoRecordMeetings = true, ArchiveRoot = Path.Combine(_root, "audio") };
        await using (var controller = new RecordingCaptureController(() => options, _ => { }, (_, _) => Task.CompletedTask,
            Path.Combine(_root, "state"), false, platform))
        {
            await controller.InitializeAsync();
            Assert.NotNull(changed);
            clock.Advance(TimeSpan.FromMilliseconds(250));
            clock.Timer.Fire();
            await EventuallyAsync(() => clock.Timer.Period == TimeSpan.FromSeconds(1));
            Assert.Equal(1, Volatile.Read(ref scans));
            for (var n = 1; n <= 4; n++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                clock.Timer.Fire();
                await EventuallyAsync(() => Volatile.Read(ref scans) == n + 1);
            }
            // Initialization and one initial monitor check. A recording start would
            // still acquire the legacy reservation directly before opening devices.
            Assert.Equal(2, Volatile.Read(ref legacy));
            Assert.Equal(1, endpoints.Enumerations);
            for (var n = 0; n < 8; n++) changed();
            clock.Advance(TimeSpan.FromMilliseconds(250));
            clock.Timer.Fire();
            await EventuallyAsync(() => endpoints.Enumerations == 2);
            Assert.Equal(6, Volatile.Read(ref scans));
        }
        Assert.True(lease.Disposed);
    }

    private sealed class WatchLease : IDisposable
    {
        internal bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private string CreateExecutable(string version)
    {
        var directory = Path.Combine(_root, "Feishu", version);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "Feishu.exe");
        File.WriteAllBytes(path, [0]);
        return path;
    }

    private static async Task<MeetingMuteObservation> WaitForObservationAsync(Func<MeetingMuteObservation> poll, MeetingMuteState state)
    {
        var observation = poll();
        await EventuallyAsync(() => (observation = poll()).State == state);
        return observation;
    }

    private static async Task EventuallyAsync(Func<bool> match)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!match()) await Task.Delay(10, timeout.Token);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class CountingEndpoints : ICaptureEndpoints
    {
        private int _enumerations;
        internal int Enumerations => Volatile.Read(ref _enumerations);
        public IReadOnlyList<CaptureMicrophone> Microphones() { Interlocked.Increment(ref _enumerations); return []; }
        public string? DefaultId(CaptureChannel channel) => null;
        public ICaptureEndpoint Start(CaptureChannel channel, string? id) => throw new NotSupportedException();
    }

    private sealed class ControlledClock : TimeProvider
    {
        private long _elapsed;
        internal ManualTimer Timer { get; private set; } = null!;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _elapsed);
        internal void Advance(TimeSpan elapsed) => Interlocked.Add(ref _elapsed, elapsed.Ticks);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            Timer = new(callback, state, period);
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan period) : ITimer
    {
        internal TimeSpan Period { get; private set; } = period;
        public bool Change(TimeSpan dueTime, TimeSpan period) { Period = period; return true; }
        internal void Fire() => callback(state);
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
