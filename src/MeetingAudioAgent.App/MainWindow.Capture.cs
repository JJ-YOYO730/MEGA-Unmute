using System.Windows;
using System.Windows.Threading;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.Views;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private bool _captureOverviewConnected;
    private CaptureOverview? _captureOverview;
    private int _captureOverviewUpdateQueued;
    private int _companionCaptureBusy;
    private int _pipCaptureSignal;
    internal RecordingCaptureController? CaptureForCheck { get; set; }
    private RecordingCaptureController? Recorder => CaptureForCheck ?? _services.Capture;
    private DispatcherTimer? _recordingClock;
    private DispatcherTimer? _waveClock;
    private bool _recordingCommand;

    private void ConnectCaptureOverview()
    {
        if (_captureOverviewConnected || Recorder is not { } capture) return;
        _captureOverviewConnected = true;
        Today.ConnectCaptureOverview(capture, () => Navigate(AppPage.Capture));
        _captureOverview = CaptureOverview.From(capture.Current);
        capture.Changed += Capture_Changed;
        Closed += (_, _) => capture.Changed -= Capture_Changed;
        _recordingClock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _recordingClock.Tick += (_, _) => RefreshTopRecord();
        IsVisibleChanged += (_, _) => RefreshTopRecord();
        StateChanged += (_, _) => RefreshTopRecord();
        AppearanceResources.Changed += RefreshRecordingWaveforms;
        Closed += (_, _) =>
        {
            AppearanceResources.Changed -= RefreshRecordingWaveforms;
            _recordingClock.Stop();
            _waveClock?.Stop();
        };
    }

    internal async Task InitializeCaptureAsync()
    {
        if (Recorder is not { } capture) { TopRecord.ToolTip = _services.IsReviewOnly ? "只读预览中无法录音" : "此会话未启用录音服务"; return; }
        ConnectCaptureOverview();
        try
        {
            CaptureHost.Content = new CapturePanel(capture, () => { Navigate(AppPage.Settings); _settingsSurface?.Push("group", "recording"); });
            var startup = ReferenceEquals(capture, _services.Capture) ? _services.CaptureStartup : null;
            await (startup ?? new CaptureStartup(capture, StartupTimeline.Mark)).ActivateAsync();
            if (System.Windows.Application.Current is App { IsExiting: true }) return;
            OpenCapture.Visibility = Visibility.Visible;
            Today.EnableCaptureOverviewControls();
            Capture_Changed(capture, EventArgs.Empty);
            ApplyCaptureOverview();
        }
        catch (Exception ex) when (IsCaptureInitializationError(ex))
        {
            capture.Changed -= Capture_Changed;
            var explanation = "内置录音暂不可用。" + ex.Message;
            Volatile.Write(ref _captureOverview, new(CaptureOverviewPhase.Unavailable, Explanation: explanation));
            ApplyCaptureOverview();
            TopRecord.ToolTip = explanation;
            SetStatus(explanation, StatusTone.Error);
        }
    }

    internal static bool IsCaptureInitializationError(Exception error) => error is IOException or InvalidDataException or
        UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException;

    private void Capture_Changed(object? sender, EventArgs e)
    {
        if (sender is not RecordingCaptureController capture || Dispatcher.HasShutdownStarted) return;
        var status = capture.Current;
        var previousWarning = Interlocked.Exchange(ref _captureHealthWarning, status.HealthWarning);
        if (status.IsRecording && previousWarning != status.HealthWarning)
        {
            var warning = status.HealthWarning;
            var id = status.Report?.Id;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                var current = capture.Current;
                if (!current.IsRecording || current.Report?.Id != id || current.HealthWarning != warning) return;
                RefreshTopRecord();
                // If only one channel recovered, the remaining message is already visible.
                if (warning is not null && previousWarning?.Contains(warning, StringComparison.Ordinal) == true) return;
                ShowCaptureHealth(warning);
            }));
        }
        var overview = CaptureOverview.From(status);
        var busy = status.IsRecording || status.IsStarting || status.HasMeetingAudio ? 1 : 0;
        var busyChanged = Interlocked.Exchange(ref _companionCaptureBusy, busy) != busy;
        if (busyChanged) _ = Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(CompanionCaptureChanged));
        var pipSignal = status.IsRecording ? (int)status.Level : 0;
        var pipChanged = Interlocked.Exchange(ref _pipCaptureSignal, pipSignal) != pipSignal;
        if (Interlocked.Exchange(ref _captureOverview, overview) == overview)
        {
            if (pipChanged && Volatile.Read(ref _pipEnabled)) _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(UpdateFloatingPip));
            return;
        }
        if (Interlocked.Exchange(ref _captureOverviewUpdateQueued, 1) == 0)
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ApplyCaptureOverview));
    }

    private string? _captureHealthWarning;

    private void ShowCaptureHealth(string? warning)
    {
        // Never dismiss a user's undo/confirmation when a device changes state.
        if (_statusUndoAction is null && _statusSecondaryAction is null && _webToastDecision is null)
            SetStatus(warning ?? "当前录音提示已解除。可展开录音报告查看具体时段。", warning is null ? StatusTone.Info : StatusTone.Warning);
        if (!IsVisible && warning is not null)
            _tray?.ShowUntrackedBalloon(6000, App.ProductName, warning, System.Windows.Forms.ToolTipIcon.Warning);
    }

    private void ApplyCaptureOverview()
    {
        Interlocked.Exchange(ref _captureOverviewUpdateQueued, 0);
        if (Volatile.Read(ref _captureOverview) is not { } overview) return;
        RefreshTopRecord();
        RefreshRecordingSettings();
        UpdateFloatingPip();
        RefreshTrayIcon();
        Today.ShowCaptureOverview(overview);
        var caption = overview.Phase switch
        {
            CaptureOverviewPhase.Starting => "会议录音 · 正在启动",
            CaptureOverviewPhase.Recording => "会议录音 · 正在录制",
            CaptureOverviewPhase.Saving => "会议录音 · 正在保存",
            _ => "会议录音"
        };
        if (!Equals(OpenCapture.Content, caption)) OpenCapture.Content = caption;
        ActiveCommandPalette?.RefreshEntries(preserveSelection: true);
    }

    private void OpenCapture_Click(object sender, RoutedEventArgs e) => Navigate(AppPage.Capture);

    private void RefreshTopRecord()
    {
        var status = Recorder?.Current;
        var recording = status?.IsRecording == true;
        CaptureWave.Visibility = CaptureRecordingDot.Visibility = CaptureElapsed.Visibility =
            recording ? Visibility.Visible : Visibility.Collapsed;
        var elapsed = DateTimeOffset.UtcNow - (status?.StartedAt ?? DateTimeOffset.UtcNow);
        CaptureElapsed.Text = $"{Math.Max(0, (int)elapsed.TotalHours):00}:{Math.Max(0, elapsed.Minutes):00}:{Math.Max(0, elapsed.Seconds):00}";
        CaptureAction.Text = recording ? "停止" : status?.IsStarting == true ? "正在启动" :
            status?.IsSaving == true ? "正在保存" : "开始录音";
        TopRecord.Tag = recording ? "Recording" : null;
        TopRecord.IsEnabled = CanToggleRecording(status);
        TopRecord.ToolTip = status is { IsRecording: true, HealthWarning: not null } ? status.HealthWarning :
            status is { IsRecoveryIssue: true } && !_recordingCommand
            ? CaptureAction.Text : status?.Issue ?? status?.Message ?? "当前录音不可用";
        System.Windows.Automation.AutomationProperties.SetName(TopRecord, recording ? $"录音中 {CaptureElapsed.Text}，停止" : CaptureAction.Text);
        if (recording && IsVisible && WindowState != WindowState.Minimized) _recordingClock?.Start(); else _recordingClock?.Stop();
        RefreshTrayRecording(status);
        RefreshRecordingWaveforms();
    }

    private void RefreshRecordingWaveforms()
    {
        var recorder = Recorder;
        var animate = recorder?.Current.IsRecording == true && TryFindResource("Motion.Enabled") is true &&
            !AppearanceResources.IsHighContrastActive;
        CaptureWave.SetLive(animate && IsVisible && WindowState != WindowState.Minimized);
        CaptureRecordingDot.Tag = CaptureWave.IsLive;
        var pip = _floatingPip;
        pip?.PanelWave.SetLive(animate && pip.PanelWave.IsVisible && pip.WindowState != WindowState.Minimized);
        if (!CaptureWave.IsLive && pip?.PanelWave.IsLive != true)
        {
            _waveClock?.Stop();
            return;
        }
        if (_waveClock?.IsEnabled == true) return;
        recorder!.TakeWavePeak();
        if (_waveClock is null)
        {
            _waveClock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(55) };
            _waveClock.Tick += (_, _) => SampleRecordingWaveforms();
        }
        _waveClock.Start();
    }

    private void SampleRecordingWaveforms()
    {
        if (Recorder is not { Current.IsRecording: true } recorder)
        {
            RefreshRecordingWaveforms();
            return;
        }
        var peak = recorder.TakeWavePeak();
        if (CaptureWave.IsLive) CaptureWave.AddPeak(peak);
        if (_floatingPip?.PanelWave is { IsLive: true } panel) panel.AddPeak(peak);
    }

    private bool CanToggleRecording(CaptureStatus? status) => !_recordingCommand && !_services.IsReviewOnly &&
        status is { IsStarting: false, IsSaving: false } && (status.IsRecording || status.CanStart);

    private async void TopRecord_Click(object sender, RoutedEventArgs e) => await ToggleRecordingAsync();

    private async Task ToggleRecordingAsync()
    {
        if (Recorder is not { } capture || !CanToggleRecording(capture.Current)) return;
        _recordingCommand = true; RefreshTopRecord();
        try { await RunAsync(async () => { if (capture.Current.IsRecording) await capture.StopAsync(); else if (capture.Current.CanStart) await capture.StartManualAsync(); }); }
        finally { _recordingCommand = false; RefreshTopRecord(); }
    }
}
