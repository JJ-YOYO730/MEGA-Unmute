using System.Threading.Channels;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Capture;

internal sealed record CapturePlatform(TimeProvider Clock, ICaptureEndpoints Endpoints,
    Func<IReadOnlyList<string>, AudioSessionScan> Scan, Func<AudioMeeting, MeetingMuteState> ReadMute,
    Func<IDisposable?> TryReserve, Func<bool> IsLegacyRunning, Func<bool> IsLegacyProcessRunning,
    string LegacySettingsPath)
{
    internal Func<Func<int, CancellationToken, Task<DingTalkWindowReading>>>? CreateDingTalkSpeakerReader { get; init; }
    internal Func<MeetingPageProvider, Func<int, CancellationToken, Task<DingTalkWindowReading>>>?
        CreateMeetingPageSpeakerReader { get; init; }
    internal Func<Action, IDisposable>? WatchDevices { get; init; }

    internal static CapturePlatform Windows { get; } = new(TimeProvider.System, new WindowsWasapiEndpoints(),
        WindowsMeetingAudio.Scan, WindowsMeetingMute.Read, LegacyMeetingRecorder.TryReserve,
        LegacyMeetingRecorder.IsRunning, LegacyMeetingRecorder.CompetingRecorderProcessExists, LegacyMeetingRecorder.SettingsPath)
    {
        CreateDingTalkSpeakerReader = static () => new DingTalkSpeakerObserver().ReadAsync,
        CreateMeetingPageSpeakerReader = static provider => new MeetingPageSpeakerObserver(provider).ReadAsync,
        WatchDevices = static changed => new WindowsDeviceChanges(changed)
    };
}

public sealed class RecordingCaptureController : IAsyncDisposable
{
    internal const string AutoRecordPausedMessage = "自动录音已暂停";
    private const string LegacyMessage = "MeetingRecorder 正在运行。请从旧程序托盘退出后开始录音。";
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ActivePollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan ActiveDeviceListInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan IdleDeviceListInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan IdleLegacyInterval = TimeSpan.FromSeconds(5);
    private readonly Func<RecordingCaptureOptions> _loadOptions;
    private readonly Action<RecordingCaptureOptions> _saveOptions;
    private readonly Func<CapturedRecording, CancellationToken, Task<bool>> _registerAsync;
    private readonly CaptureArchive _archive;
    private readonly CapturePlatform _platform;
    private readonly bool _allowLegacyMigration;
    private readonly MeetingAudioDetection _detection;
    private readonly MeetingMuteMonitor _mute;
    private readonly SemaphoreSlim _operations = new(1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Channel<CaptureJournalEntry> _registrations = Channel.CreateUnbounded<CaptureJournalEntry>(new() { SingleReader = true });
    private readonly HashSet<Guid> _queuedRegistrationIds = [];
    private readonly object _disposeLock = new();
    private CaptureStatus _status = new();
    private RecordingCaptureOptions _options = new();
    private IReadOnlyList<CaptureMicrophone> _microphones = [new("", "系统默认麦克风")];
    private AudioSessionScan _lastScan = AudioSessionScan.Unavailable;
    private ActiveRecording? _active;
    private AudioMeeting? _manuallyStoppedMeeting;
    private long? _suppressedSinceAbsent;
    private AudioMeeting? _attemptedMeeting;
    private static readonly int[] StartupRetrySeconds = [3, 10, 30, 60];
    private long? _startFailedAt;
    private int _startFailures;
    private long? _lastScanAt;
    private long? _lastDeviceListAt;
    private long? _lastLegacyCheck;
    private IDisposable? _deviceChanges;
    private int _devicesChanged;
    private PeriodicTimer? _monitorTimer;
    private Task? _monitor;
    private Task? _registrationWorker;
    private Task? _disposeTask;
    private bool _initialized;
    private volatile bool _closing;
    private bool _legacyBlocked;

    internal int TakeWavePeak() => Current.IsRecording ? Volatile.Read(ref _active)?.Worker.TakeWavePeak() ?? 0 : 0;

    public RecordingCaptureController(Func<RecordingCaptureOptions> loadOptions, Action<RecordingCaptureOptions> saveOptions,
        Func<CapturedRecording, CancellationToken, Task> registerAsync, string stateDirectory, bool allowLegacyMigration = true)
        : this(loadOptions, saveOptions, registerAsync, stateDirectory, allowLegacyMigration, CapturePlatform.Windows) { }

    internal RecordingCaptureController(Func<RecordingCaptureOptions> loadOptions, Action<RecordingCaptureOptions> saveOptions,
        Func<CapturedRecording, CancellationToken, Task<bool>> registerAsync, string stateDirectory, bool allowLegacyMigration)
        : this(loadOptions, saveOptions, registerAsync, stateDirectory, allowLegacyMigration, CapturePlatform.Windows) { }

    internal RecordingCaptureController(Func<RecordingCaptureOptions> loadOptions, Action<RecordingCaptureOptions> saveOptions,
        Func<CapturedRecording, CancellationToken, Task> registerAsync, string stateDirectory, bool allowLegacyMigration, CapturePlatform platform)
        : this(loadOptions, saveOptions, async (recording, ct) =>
        {
            await registerAsync(recording, ct).ConfigureAwait(false);
            return true;
        }, stateDirectory, allowLegacyMigration, platform) { }

    private RecordingCaptureController(Func<RecordingCaptureOptions> loadOptions, Action<RecordingCaptureOptions> saveOptions,
        Func<CapturedRecording, CancellationToken, Task<bool>> registerAsync, string stateDirectory, bool allowLegacyMigration, CapturePlatform platform)
    {
        _loadOptions = loadOptions;
        _saveOptions = saveOptions;
        _registerAsync = registerAsync;
        _archive = new(stateDirectory);
        _allowLegacyMigration = allowLegacyMigration;
        _platform = platform;
        _detection = new(platform.Clock);
        _mute = new(platform.Clock, platform.ReadMute);
    }

    public CaptureStatus Current => Volatile.Read(ref _status);
    // Consult the saved settings when starting a new session. A recording in progress
    // keeps its journal path even if the user changes the archive location.
    internal Func<string>? ArchiveLocation { get; init; }
    internal Func<string, TimeSpan, CancellationToken, Task<(string? Reason, string? Error)>>? ScreenCapture { get; init; }
    public RecordingCaptureOptions Options
    {
        get
        {
            var options = Volatile.Read(ref _options);
            return ArchiveLocation?.Invoke() is { Length: > 0 } root && root != options.ArchiveRoot
                ? options with { ArchiveRoot = root } : options;
        }
    }
    public IReadOnlyList<CaptureMicrophone> Microphones => Volatile.Read(ref _microphones);
    public event EventHandler? Changed;

    // Called only when a card needs to be shown and automatic recording is off.
    // This read leaves the recorder's session tracking and audio devices untouched.
    internal bool DetectMeetingAudioForCompanion()
    {
        if (Current.HasMeetingAudio || Current.IsRecording || Current.IsStarting) return true;
        if (Current.IsMonitoring) return false;
        try { return _platform.Scan(Options.AllowedProcesses).Meetings.Count > 0; }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException
            or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine("会议音频检测暂不可用：" + error.Message);
            return false;
        }
    }

    // Standalone controllers have no library to wait for. App startup sets the gate
    // before dispatching any device or journal work.
    internal Task<bool> RegistrationReady { get; set; } = Task.FromResult(true);

    public Task InitializeAsync() => InitializeAsync(startMonitoring: true);

    internal async Task InitializeAsync(bool startMonitoring)
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_closing) return;
            if (_initialized)
            {
                // A warm recorder already loaded the user's options and devices. Only
                // the original window activation path may enable automatic detection.
                if (startMonitoring && _registrationWorker is not null && _monitor is null)
                {
                    StartMonitorLocked();
                    Publish(Current);
                }
                return;
            }
            _options = (_loadOptions() ?? new()).Normalize();
            if (_closing) return;
            var migrationMessage = MigratePreferences();
            if (!_options.RememberMicrophoneDevice) _options = _options with { MicrophoneDeviceId = "" };
            _legacyBlocked = ReadLegacyState(duringCapture: false);
            if (_closing) return;
            RefreshMicrophones();
            if (_closing) return;
            _initialized = true;
            Publish(Current with { CanStart = false, Message = _legacyBlocked ? LegacyMessage : migrationMessage ?? IdleMessage(), Issue = migrationMessage });
            foreach (var entry in _archive.Load().Where(entry => entry.State == CaptureFileState.ReadyToRegister).Reverse())
                QueueRegistrationLocked(entry);
            RefreshPending();
            if (!_closing)
            {
                var token = _lifetime.Token;
                try { _deviceChanges = _platform.WatchDevices?.Invoke(() => Interlocked.Exchange(ref _devicesChanged, 1)); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("音频设备更改通知不可用，保留轮询。" + ex.Message); }
                _registrationWorker = Task.Run(() => ProcessRegistrationsAsync(token));
                if (startMonitoring) StartMonitorLocked();
                Publish(Current with { CanStart = !_legacyBlocked });
            }
        }
        finally { _operations.Release(); }
    }

    private void StartMonitorLocked()
    {
        if (_closing) return;
        var token = _lifetime.Token;
        var timer = _monitorTimer = new(MonitorPeriod(Current), _platform.Clock);
        _monitor = Task.Run(() => MonitorAsync(timer, token));
    }

    public async Task StartManualAsync()
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_initialized || _closing || _active is not null) return;
            ObserveSessions();
            await StartLockedAsync(automatic: false, _detection.Active ?? _lastScan.Meetings.FirstOrDefault()).ConfigureAwait(false);
        }
        finally { _operations.Release(); }
    }

    public async Task StopAsync()
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_active is null) return;
            SuppressCurrentMeeting();
            await FinishLockedAsync().ConfigureAwait(false);
        }
        finally { _operations.Release(); }
    }

    public async Task SetManualMicrophoneMutedAsync(bool muted)
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_active is null || _closing) return;
            _active.Worker.SetManualMute(muted);
            Publish(Current with { ManualMicrophoneMute = muted });
        }
        finally { _operations.Release(); }
    }

    public async Task RefreshOptionsAsync()
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_initialized || _closing) return;
            var loaded = _loadOptions().Normalize();
            if (!loaded.RememberMicrophoneDevice) loaded = loaded with { MicrophoneDeviceId = _options.MicrophoneDeviceId };
            await ApplyOptionsLockedAsync(loaded, persist: false).ConfigureAwait(false);
            RefreshPending();
        }
        finally { _operations.Release(); }
    }

    public async Task UpdateOptionsAsync(Func<RecordingCaptureOptions, RecordingCaptureOptions> change)
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_initialized || _closing) return;
            await ApplyOptionsLockedAsync(change(Options).Normalize(), persist: true).ConfigureAwait(false);
        }
        finally { _operations.Release(); }
    }

    public async Task RecoverAsync(Guid id)
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_initialized || _closing || _active is not null || _queuedRegistrationIds.Contains(id)) return;
            var entry = _archive.Load().FirstOrDefault(item => item.Id == id);
            if (entry is null) return;
            Publish(Current with { IsSaving = true, Message = "正在恢复本地录音。", CanStart = false });
            try
            {
                entry = await Task.Run(() => _archive.Recover(entry)).ConfigureAwait(false);
                QueueRegistrationLocked(entry);
                Publish(Current with { Report = entry.Report, Message = "录音已保存在本地，等待入库。", Issue = null, IsRecoveryIssue = false });
            }
            catch (Exception ex)
            {
                PublishIssue("无法恢复本地录音：" + ex.Message, isRecoveryIssue: true);
            }
            finally
            {
                Publish(Current with { IsSaving = false, CanStart = _active is null && !_legacyBlocked && !_closing });
                RefreshPending();
            }
        }
        finally { _operations.Release(); }
    }

    private async Task ApplyOptionsLockedAsync(RecordingCaptureOptions options, bool persist)
    {
        var switched = false;
        try
        {
            if (!Path.IsPathFullyQualified(options.ArchiveRoot)) throw new IOException("请选择一个有效的录音归档文件夹。");
            if (_active is { } active && options.MicrophoneDeviceId != _options.MicrophoneDeviceId)
            {
                switched = await active.Worker.SwitchMicrophoneAsync(options.MicrophoneDeviceId).ConfigureAwait(false);
                if (!switched)
                {
                    Publish(Current with { Message = "无法切换到指定麦克风，保留当前输入。" }, force: true);
                    return;
                }
            }
            if (persist) _saveOptions(options.RememberMicrophoneDevice ? options : options with { MicrophoneDeviceId = "" });
            if (options.AutoRecordMeetings != _options.AutoRecordMeetings || !options.AllowedProcesses.SequenceEqual(_options.AllowedProcesses))
            {
                _lastScanAt = null;
                if (_active is null)
                {
                    // Require a new continuous observation after changing monitoring or the
                    // allowlist. Keep manual-stop suppression until absence is confirmed.
                    _detection.Reset();
                    ResetStartupAttempts();
                    _lastScan = AudioSessionScan.Unavailable;
                }
            }
            Volatile.Write(ref _options, options);
            if (_active is { } recording) UpdateMeetingPageSpeakerSampling(recording);
            Publish(Current with { Message = _active is not null ? RecordingMessage(_active) : _legacyBlocked ? LegacyMessage : IdleMessage() }, force: true);
        }
        catch (Exception ex)
        {
            if (switched) Volatile.Write(ref _options, _options with { MicrophoneDeviceId = options.MicrophoneDeviceId });
            Publish(Current with { Message = "录音设置未保存：" + ex.Message }, force: true);
        }
    }

    private string? MigratePreferences()
    {
        if (!_allowLegacyMigration || _options.LegacySettingsMigrated) return null;
        try
        {
            var migrated = LegacyMeetingRecorder.ReadPreferences(_options, _platform.LegacySettingsPath);
            _saveOptions(migrated);
            _options = migrated;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return "未能读取旧版录音设置：" + ex.Message;
        }
        return null;
    }

    private async Task MonitorAsync(PeriodicTimer timer, CancellationToken token)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                await _operations.WaitAsync(token).ConfigureAwait(false);
                try { if (!_closing) await TickLockedAsync().ConfigureAwait(false); }
                catch (Exception ex) { PublishIssue("录音状态更新失败：" + ex.Message); }
                finally { _operations.Release(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task TickLockedAsync()
    {
        var now = _platform.Clock.GetTimestamp();
        var devicesChanged = Interlocked.Exchange(ref _devicesChanged, 0) != 0;
        // Avoid skipping every other idle poll when the timer fires just ahead of one second.
        var rescan = devicesChanged || _monitorTimer?.Period == ScanInterval || _lastScanAt is null ||
            _platform.Clock.GetElapsedTime(_lastScanAt.Value, now) >= ScanInterval;
        if (rescan)
        {
            if (_options.AutoRecordMeetings || _active is not null || _manuallyStoppedMeeting is not null)
                ObserveSessions();
            else
                _lastScanAt = now;

            // TryReserve still performs the full legacy-recorder check at every start.
            if (_active is not null || _legacyBlocked ||
                _lastLegacyCheck is null || _platform.Clock.GetElapsedTime(_lastLegacyCheck.Value, now) >= IdleLegacyInterval)
            {
                _lastLegacyCheck = now;
                var legacyNow = ReadLegacyState(duringCapture: _active is not null);
                if (legacyNow != _legacyBlocked)
                {
                    _legacyBlocked = legacyNow;
                    if (_active is null)
                        Publish(Current with { CanStart = !_legacyBlocked, Message = _legacyBlocked ? LegacyMessage : IdleMessage() });
                }
            }
        }

        if (_active is { } active)
        {
            if (_legacyBlocked)
            {
                SuppressCurrentMeeting();
                await FinishLockedAsync("检测到其他 MeetingRecorder 实例，当前录音已停止并暂存。").ConfigureAwait(false);
            }
            else if (active.Worker.Completion.IsCompleted || active.Entry.Automatic && !(active.Meeting?.InSameSession(_detection.Active) == true))
            {
                var trackLost = active.Entry.Automatic && _detection.LostTracking?.InSameSession(active.Meeting) == true;
                await FinishLockedAsync(trackLost ? "持续无法确认会议音频活动，当前录音已停止并暂存。" : null).ConfigureAwait(false);
            }
            else
            {
                if (devicesChanged) active.Worker.RefreshEndpoints();
                RefreshActiveState(active);
            }
        }

        if (_options.AutoRecordMeetings && _active is null && !_legacyBlocked && _detection.Active is { } meeting &&
            _lastScan.Match(meeting) is not null &&
            !meeting.InSameSession(_manuallyStoppedMeeting) &&
            (!meeting.InSameSession(_attemptedMeeting) || rescan && CanRetryStart(now)))
        {
            if (!meeting.InSameSession(_attemptedMeeting)) ResetStartupAttempts();
            _attemptedMeeting = meeting;
            _startFailedAt = null;
            await StartLockedAsync(automatic: true, meeting).ConfigureAwait(false);
        }

        var deviceListInterval = _active is null ? IdleDeviceListInterval : ActiveDeviceListInterval;
        if (devicesChanged || _lastDeviceListAt is null || _platform.Clock.GetElapsedTime(_lastDeviceListAt.Value, now) >= deviceListInterval)
        {
            RefreshMicrophones();
            if (_active is null && Current.Pending.Count > 0) RefreshPending();
        }
    }

    private void ObserveSessions()
    {
        var now = _platform.Clock.GetTimestamp();
        _lastScanAt = now;
        try { _lastScan = _platform.Scan(_options.AllowedProcesses); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("会议检测暂不可用：" + ex.Message);
            _lastScan = AudioSessionScan.Unavailable;
        }
        var debounce = TimeSpan.FromSeconds(_options.EndDebounceSeconds);
        _detection.Observe(_lastScan, debounce);
        if (_detection.Active is null) ResetStartupAttempts();

        if (_manuallyStoppedMeeting is not null)
        {
            if (!_lastScan.CanConfirmAbsence(_manuallyStoppedMeeting) || _lastScan.Meetings.Any(item => item.InSameSession(_manuallyStoppedMeeting)))
                _suppressedSinceAbsent = null;
            else if (_platform.Clock.GetElapsedTime(_suppressedSinceAbsent ??= now, now) >= debounce)
            {
                _manuallyStoppedMeeting = null;
                _suppressedSinceAbsent = null;
                Publish(Current with { AutoRecordSuppressed = false, Message = _active is null ? IdleMessage() : Current.Message });
            }
        }
        Publish(Current);
    }

    private bool CanRetryStart(long now) =>
        _startFailedAt is { } failedAt && _startFailures is > 0 && _startFailures <= StartupRetrySeconds.Length &&
        _platform.Clock.GetElapsedTime(failedAt, now) >= TimeSpan.FromSeconds(StartupRetrySeconds[_startFailures - 1]);

    private void ResetStartupAttempts()
    {
        _attemptedMeeting = null;
        _startFailures = 0;
        _startFailedAt = null;
        if (Current.Issue?.StartsWith("检测到会议，未录制。", StringComparison.Ordinal) == true)
            Publish(Current with { Message = IdleMessage(), Issue = null });
    }

    // Never retry after a writer opened or when recovery might own a partial file.
    private string ScheduleStartupRetry(string issue)
    {
        _startFailedAt = _platform.Clock.GetTimestamp();
        var suffix = ++_startFailures <= StartupRetrySeconds.Length
            ? $"将在 {StartupRetrySeconds[_startFailures - 1]} 秒后重试（{_startFailures}/{StartupRetrySeconds.Length}）。"
            : "自动重试已用完。请检查归档目录和录音设备，然后手动开始。";
        return $"检测到会议，未录制。{issue} {suffix}";
    }

    private void SuppressCurrentMeeting()
    {
        _manuallyStoppedMeeting = _active?.Meeting ?? _detection.Active ?? _lastScan.Meetings.FirstOrDefault();
        _suppressedSinceAbsent = null;
        Publish(Current with { AutoRecordSuppressed = _manuallyStoppedMeeting is not null });
    }

    private async Task StartLockedAsync(bool automatic, AudioMeeting? meeting)
    {
        if (_closing || _active is not null) return;
        IDisposable? reservation = null;
        CaptureJournalEntry? prepared = null;
        try
        {
            reservation = _platform.TryReserve();
            if (_closing) return;
            if (reservation is null)
            {
                _legacyBlocked = true;
                if (automatic) _attemptedMeeting = null;
                Publish(Current with { CanStart = false, Message = LegacyMessage });
                return;
            }
            _legacyBlocked = false;
            var clock = _platform.Clock;
            var start = clock.GetTimestamp();
            var startedAt = clock.GetLocalNow();
            var title = string.IsNullOrWhiteSpace(meeting?.WindowTitle)
                ? automatic ? meeting?.ProcessName + " 会议" : "手动录音"
                : meeting.WindowTitle;
            Publish(Current with { IsStarting = true, IsSaving = true, CanStart = false, Message = "正在启动录音。", Issue = null, IsRecoveryIssue = false });
            var entry = prepared = await Task.Run(() => _archive.Prepare(Options.ArchiveRoot, title!, meeting?.ProcessName, startedAt, automatic)).ConfigureAwait(false);
            // Preparing a destination can overlap confirmed exit. Install the worker
            // under the close lock so exit either stops it or prevents its creation.
            ActiveRecording? active = null;
            lock (_disposeLock)
            {
                if (!_closing)
                {
                    var worker = new WasapiCaptureRecording(entry, _options, meeting?.OutputDeviceId, _platform.Endpoints, clock, start);
                    active = _active = new(entry, worker, reservation, meeting, start);
                    reservation = null;
                }
            }
            if (active is null)
            {
                _archive.DiscardUnopened(entry);
                Publish(Current with { IsStarting = false, IsSaving = false, CanStart = false });
                return;
            }
            if (await active.Worker.Started.ConfigureAwait(false))
            {
                if (_closing) return;
                _startFailures = 0;
                _startFailedAt = null;
                RefreshActiveState(active);
            }
            else
                await FinishLockedAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var issue = "无法开始录音：" + ex.Message;
            if (automatic && _active is null && (prepared is null || _archive.DiscardUnopened(prepared)))
                issue = ScheduleStartupRetry(issue);
            Publish(Current with { IsStarting = false, IsSaving = false, CanStart = !_legacyBlocked, Message = issue, Issue = issue, IsRecoveryIssue = false });
            RefreshPending();
        }
        finally { reservation?.Dispose(); }
    }

    private void RefreshActiveState(ActiveRecording active)
    {
        active.Meeting ??= _lastScan.Meetings.FirstOrDefault();
        var route = active.Meeting?.InSameSession(_detection.Active) == true ? _detection.Active : _lastScan.Match(active.Meeting);
        if (route is { } latest)
        {
            active.Meeting = latest;
            active.Worker.SetMeetingOutput(latest.OutputDeviceId);
        }
        UpdateMeetingPageSpeakerSampling(active);
        active.Worker.SetMeetingMute(_mute.Poll(active.Entry.Id, active.Meeting, _lastScan, _options.FollowMeetingMicrophoneMute));
        var message = Current.IsRecording ? Current.Message : RecordingMessage(active);
        var report = active.Worker.Report;
        CheckpointEvents(active, report);
        Publish(Current with { IsStarting = false, IsRecording = true, IsSaving = false, CanStart = false, Title = active.Entry.Title,
            HealthWarning = report.HealthWarning,
            StartedAt = active.Entry.StartedAt, Automatic = active.Entry.Automatic, Message = message, Report = report,
            Level = active.Worker.TakeLevel() });
    }

    private void CheckpointEvents(ActiveRecording active, CaptureReport report)
    {
        if (report.EndedAt.HasValue || !active.Checkpoint.IsCompleted ||
            ReferenceEquals(active.LastEvents, report.Events) ||
            report.Duration - active.LastCheckpoint < TimeSpan.FromSeconds(5)) return;
        active.LastCheckpoint = report.Duration;
        active.LastEvents = report.Events;
        // Keep durable journal I/O off the capture thread. Finish awaits the one pending
        // write before publishing the final state, so a stale checkpoint cannot replace it.
        active.Checkpoint = Task.Run(() =>
        {
            try { _archive.Checkpoint(active.Entry, report); }
            catch (Exception ex)
            {
                active.LastEvents = null; // retry after the write throttle, even if no new event arrives
                System.Diagnostics.Debug.WriteLine("暂存录音报告失败：" + ex.Message);
            }
        });
    }

    private void UpdateMeetingPageSpeakerSampling(ActiveRecording active)
    {
        var provider = active.Meeting is { } meeting ? SpeakerProvider(meeting.ProcessName) : null;
        var enabled = provider.HasValue && _options.MeetingPageSpeakerLabelsEnabled;
        var processId = enabled ? active.Meeting!.ProcessId : 0;
        if (active.SpeakerSampling is { } sampling)
        {
            sampling.SetProcessId(provider == sampling.Provider ? processId : 0);
            return;
        }
        if (processId == 0 || provider is not { } source) return;
        var reader = source == MeetingPageProvider.DingTalk
            ? _platform.CreateDingTalkSpeakerReader?.Invoke()
            : _platform.CreateMeetingPageSpeakerReader?.Invoke(source);
        if (reader is not null)
        {
            // Only WeCom needs peak bins, but no page provider can vouch for a different output.
            active.Worker.SpeakerActivity = new(trackLevels: source == MeetingPageProvider.WeCom);
            active.SpeakerSampling = new(_platform.Clock, active.StartTimestamp, processId, reader, source);
        }
    }

    internal static MeetingPageProvider? SpeakerProvider(string processName) =>
        processName.ToUpperInvariant() switch
        {
            "DINGTALK" or "TBLIVE" => MeetingPageProvider.DingTalk,
            "WXWORK" or "WWMAPP" => MeetingPageProvider.WeCom,
            "FEISHU" => MeetingPageProvider.Feishu,
            _ => null
        };

    private async Task FinishLockedAsync(string? reason = null)
    {
        if (_active is not { } active) return;
        Publish(Current with { IsStarting = false, IsRecording = false, IsSaving = true, CanStart = false, Message = "正在保存录音。" });
        try
        {
            var issue = PageSamplingIssue.NoReader;
            var samples = active.SpeakerSampling?.Stop(out issue);
            var result = await active.Worker.StopAsync().ConfigureAwait(false);
            await active.Checkpoint.ConfigureAwait(false);
            if (result.MonitoringInterrupted)
            {
                // Never resume from the pre-suspend PID or a stale automatic start attempt.
                _detection.Reset();
                _lastScan = AudioSessionScan.Unavailable;
                _lastScanAt = null;
                ResetStartupAttempts();
            }
            if (active.Worker.SpeakerActivity is { } activity && (samples != null || _options.MeetingPageSpeakerLabelsEnabled))
            {
                var hadNames = samples != null;
                samples = activity.Filter(samples);
                if (hadNames && samples is null) issue = PageSamplingIssue.Filtered;
            }
            var entry = active.Entry with
            {
                DingTalkSpeakerSamples = samples,
                SpeakerPageIssue = samples is not null ? default :
                    _options.MeetingPageSpeakerLabelsEnabled ? issue : PageSamplingIssue.DisabledAtStop
            };
            Publish(Current with { Report = result.Report });
            var reviewReason = reason ?? result.Failure;
            if (active.Entry.Automatic && result.Report.Duration < TimeSpan.FromSeconds(10))
                reviewReason ??= "自动录音不足 10 秒，恢复后可手动转写。";
            if (reviewReason is not null)
            {
                var report = reason is null ? result.Report : result.Report with
                {
                    Events = Array.AsReadOnly(result.Report.Events.Append(new CaptureEvent(result.Report.Duration, reason)).ToArray())
                };
                if (result.OpenedStage) _archive.NeedsReview(entry, reviewReason, report);
                else if (_archive.DiscardUnopened(entry) && entry.Automatic && reason is null && !_closing)
                    reviewReason = ScheduleStartupRetry("无法开始录音：" + reviewReason);
                Publish(Current with { Message = reviewReason, Issue = reviewReason, IsRecoveryIssue = result.OpenedStage, Report = report });
            }
            else
            {
                var completed = _archive.Seal(entry, result.Report, interrupted: false);
                QueueRegistrationLocked(completed);
                Publish(Current with { Message = "录音已保存在本地，等待入库。" });
            }
        }
        catch (Exception ex)
        {
            PublishIssue("录音暂未加入列表，可从本地恢复：" + ex.Message, isRecoveryIssue: true);
        }
        finally
        {
            active.Reservation.Dispose();
            _active = null;
            Publish(Current with { IsSaving = false, CanStart = !_legacyBlocked && !_closing, ManualMicrophoneMute = false });
            RefreshPending();
        }
    }

    private void QueueRegistrationLocked(CaptureJournalEntry entry)
    {
        if (_queuedRegistrationIds.Add(entry.Id) && !_registrations.Writer.TryWrite(entry))
            _queuedRegistrationIds.Remove(entry.Id);
    }

    private async Task ProcessRegistrationsAsync(CancellationToken ct)
    {
        try
        {
            // Publishing includes screening and moving a local file. Wait before taking
            // the first journal entry, not just before the final database callback.
            var ready = await RegistrationReady.WaitAsync(ct).ConfigureAwait(false);
            await foreach (var entry in _registrations.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await _operations.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var status = Current;
                    if (ready && !status.IsRecording && !status.IsStarting && !status.IsSaving &&
                        (status.Report is null || status.Report.Id == entry.Id))
                        Publish(status with { Message = "录音已保存在本地，正在入库。" });
                }
                finally { _operations.Release(); }
                await RegisterAsync(entry, ready, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task RegisterAsync(CaptureJournalEntry entry, bool ready, CancellationToken ct)
    {
        CapturedRecording? registered = null;
        string? issue = null;
        CapturePending? pending = null;
        var inLibrary = false;
        try
        {
            if (!ready) throw new InvalidOperationException("资料库尚未就绪，已保留录音，等待下次启动。");
            var recording = await _archive.PublishAsync(entry, ct, ScreenCapture).ConfigureAwait(false);
            inLibrary = await _registerAsync(recording, ct).ConfigureAwait(false);
            registered = recording;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            issue = "录音等待加入列表：" + ex.Message;
            // The journal may already contain a newly selected destination. A second IO
            // failure while reading it must not stop the registration worker.
            try { entry = _archive.Load().FirstOrDefault(item => item.Id == entry.Id) ?? entry; }
            catch (Exception readError) when (readError is IOException or UnauthorizedAccessException) { }
            pending = CaptureArchive.Pending(entry);
        }

        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            if (registered is not null)
            {
                try { _archive.Acknowledge(entry); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    issue = "录音已入库，暂存记录等待清理：" + ex.Message;
                    pending = new(entry.Id, entry.Title, entry.StartedAt, registered.FilePath, issue,
                        ReadyToRegister: true, CanRecover: true);
                }
            }
            var completed = registered is not null && issue is null;
            var savedPath = inLibrary ? registered?.FilePath : null;
            _queuedRegistrationIds.Remove(entry.Id);
            var status = Current;
            if (savedPath is not null) status = status with { LastSavedPath = savedPath };
            if (!status.IsRecording && !status.IsStarting && !status.IsSaving &&
                (status.Report is null || status.Report.Id == entry.Id || status.Report.StartedAt <= entry.StartedAt))
            {
                if (completed) status = status with { LastSavedPath = savedPath, Report = savedPath is null ? null : entry.Report,
                    Message = savedPath is null ? "录音已结束。" : "录音已保存并加入录音列表。", Issue = null, IsRecoveryIssue = false };
                else if (issue is not null) status = status with { Report = entry.Report, Message = issue, Issue = issue, IsRecoveryIssue = true };
            }
            if (completed || pending is not null)
            {
                var remaining = status.Pending.Where(item => item.Id != entry.Id);
                if (pending is not null) remaining = remaining.Append(pending).OrderByDescending(item => item.StartedAt);
                status = status with { Pending = Array.AsReadOnly(remaining.ToArray()) };
            }
            Publish(status);
        }
        finally { _operations.Release(); }
    }

    private void RefreshPending()
    {
        try
        {
            var pending = _archive.Load().Where(item => item.Id != _active?.Entry.Id).Select(CaptureArchive.Pending).ToArray();
            if (!Current.Pending.SequenceEqual(pending)) Publish(Current with { Pending = Array.AsReadOnly(pending) });
        }
        catch (Exception ex) { PublishIssue("暂存录音列表暂不可用：" + ex.Message, isRecoveryIssue: true); }
    }

    private void RefreshMicrophones()
    {
        _lastDeviceListAt = _platform.Clock.GetTimestamp();
        try
        {
            var devices = _platform.Endpoints.Microphones();
            if (devices.SequenceEqual(_microphones)) return;
            Volatile.Write(ref _microphones, Array.AsReadOnly(devices.ToArray()));
            Publish(Current, force: true);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("麦克风列表暂不可用：" + ex.Message); }
    }

    private bool ReadLegacyState(bool duringCapture)
    {
        try { return duringCapture ? _platform.IsLegacyProcessRunning() : _platform.IsLegacyRunning(); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("无法确认旧录音器状态：" + ex.Message);
            return true;
        }
    }

    private string IdleMessage() => !_options.AutoRecordMeetings ? "可以手动开始录音。" :
        _manuallyStoppedMeeting is not null ? AutoRecordPausedMessage : "正在等待会议音频。";

    private static string RecordingMessage(ActiveRecording recording) => recording.Entry.Automatic ? "正在自动录音。" : "正在手动录音。";

    private bool IsCompletelyIdle(CaptureStatus status) => _active is null && !_options.AutoRecordMeetings &&
        _manuallyStoppedMeeting is null && !status.IsStarting && !status.IsSaving;

    private TimeSpan MonitorPeriod(CaptureStatus status) =>
        IsCompletelyIdle(status) ? IdlePollInterval :
        _active is null && _lastScanAt.HasValue && !status.HasMeetingAudio && !status.IsSaving && !status.IsStarting
            ? ScanInterval : ActivePollInterval;

    private void PublishIssue(string message, bool isRecoveryIssue = false) =>
        Publish(Current with { Message = message, Issue = message, IsRecoveryIssue = isRecoveryIssue });

    private void Publish(CaptureStatus status, bool force = false)
    {
        status = status with
        {
            IsInitialized = !_closing && _initialized && _registrationWorker is not null,
            CanStart = !_closing && status.CanStart,
            Level = status.IsRecording ? status.Level : default,
            HealthWarning = status.IsRecording ? status.HealthWarning : null,
            IsRegistering = !_closing && _queuedRegistrationIds.Count > 0,
            IsMonitoring = _monitor is { IsCompleted: false } && !_closing && !_legacyBlocked && _options.AutoRecordMeetings,
            HasMeetingAudio = (_options.AutoRecordMeetings || _active is not null || _manuallyStoppedMeeting is not null)
                && (_detection.Active is not null || _lastScan.Meetings.Count > 0),
            BlockedByLegacyRecorder = _legacyBlocked
        };
        if (!_closing && _monitorTimer is { } timer)
        {
            var period = MonitorPeriod(status);
            if (timer.Period != period) timer.Period = period;
        }
        if (!force && Current == status) return;
        Volatile.Write(ref _status, status);
        try { Changed?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("录音状态订阅者错误：" + ex.Message); }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock) return new(_disposeTask ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        _closing = true;
        // An in-flight device scan can own _operations. Fix the recording cutoff
        // immediately; FinishLockedAsync awaits this same worker and seals its file.
        if (Volatile.Read(ref _active) is { } active) _ = active.Worker.StopAsync();
        _lifetime.Cancel();
        try
        {
            await _operations.WaitAsync().ConfigureAwait(false);
            try { await FinishLockedAsync().ConfigureAwait(false); }
            finally
            {
                _registrations.Writer.TryComplete();
                Publish(Current with { CanStart = false });
                _operations.Release();
            }
            if (_monitor is not null) await _monitor.ConfigureAwait(false);
            if (_registrationWorker is not null) await _registrationWorker.ConfigureAwait(false);
        }
        finally
        {
            _monitorTimer?.Dispose();
            _deviceChanges?.Dispose();
            _lifetime.Dispose();
        }
    }

    private sealed class ActiveRecording(CaptureJournalEntry entry, WasapiCaptureRecording worker, IDisposable reservation, AudioMeeting? meeting,
        long startTimestamp)
    {
        internal CaptureJournalEntry Entry { get; } = entry;
        internal WasapiCaptureRecording Worker { get; } = worker;
        internal IDisposable Reservation { get; } = reservation;
        internal AudioMeeting? Meeting { get; set; } = meeting;
        internal long StartTimestamp { get; } = startTimestamp;
        internal DingTalkSpeakerSampling? SpeakerSampling { get; set; }
        internal Task Checkpoint { get; set; } = Task.CompletedTask;
        internal TimeSpan LastCheckpoint { get; set; }
        internal IReadOnlyList<CaptureEvent>? LastEvents { get; set; }
    }
}
