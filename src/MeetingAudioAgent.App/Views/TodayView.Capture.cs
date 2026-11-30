using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App.Views;

internal enum CaptureOverviewPhase { Preparing, Idle, Monitoring, Starting, Recording, Saving, Attention, Blocked, Unavailable }

internal sealed record CaptureOverview(CaptureOverviewPhase Phase, string? Detail = null, string? Explanation = null)
{
    internal static CaptureOverview From(CaptureStatus status)
    {
        if (status.IsRecording) return new(CaptureOverviewPhase.Recording);
        if (status.IsStarting) return new(CaptureOverviewPhase.Starting);
        if (status.IsSaving) return new(CaptureOverviewPhase.Saving);
        if (status.BlockedByLegacyRecorder)
            return new(CaptureOverviewPhase.Blocked, "旧版 MeetingRecorder 正在运行");
        if (!status.IsInitialized) return new(CaptureOverviewPhase.Preparing);

        var currentActivity = status.IsMonitoring ? "自动监控中" : "空闲";
        if (!status.IsRecoveryIssue && !string.IsNullOrWhiteSpace(status.Issue))
            return new(CaptureOverviewPhase.Attention, currentActivity, status.Issue);
        if (status.IsMonitoring) return new(CaptureOverviewPhase.Monitoring,
            status.AutoRecordSuppressed ? "本场已手动停止。" : null);
        return new(CaptureOverviewPhase.Idle);
    }
}

public partial class TodayView
{
    private readonly DispatcherTimer _captureElapsedTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private RecordingCaptureController? _captureController;
    private CaptureOverview? _captureOverview;
    private Action? _openCaptureOverview;

    internal void ConnectCaptureOverview(RecordingCaptureController capture, Action open)
    {
        if (_captureController is not null) return;
        _captureController = capture;
        _openCaptureOverview = open;
        _captureElapsedTimer.Tick += (_, _) => UpdateCaptureElapsed();
        IsVisibleChanged += (_, _) => UpdateCaptureElapsedTimer();
        Loaded += (_, _) => UpdateCaptureElapsedTimer();
        Unloaded += (_, _) => _captureElapsedTimer.Stop();
        ShowCaptureOverview(CaptureOverview.From(capture.Current));
        CaptureOverviewPanel.Visibility = Visibility.Visible;
    }

    internal void EnableCaptureOverviewControls() => OpenCaptureOverview.IsEnabled = true;

    internal void ShowCaptureOverview(CaptureOverview overview)
    {
        if (_captureOverview == overview) return;
        var phaseChanged = _captureOverview?.Phase != overview.Phase;
        _captureOverview = overview;
        var (label, foreground) = overview.Phase switch
        {
            CaptureOverviewPhase.Idle => ("空闲", "Brush.Text.Secondary"),
            CaptureOverviewPhase.Monitoring => ("自动监控中", "Brush.Info.Foreground"),
            CaptureOverviewPhase.Starting => ("正在启动", "Brush.Info.Foreground"),
            CaptureOverviewPhase.Recording => ("录音中", "Brush.Danger.Foreground"),
            CaptureOverviewPhase.Saving => ("正在保存", "Brush.Info.Foreground"),
            CaptureOverviewPhase.Attention => ("录音待处理", "Brush.Warning.Foreground"),
            CaptureOverviewPhase.Blocked => ("录音被占用", "Brush.Warning.Foreground"),
            CaptureOverviewPhase.Unavailable => ("录音不可用", "Brush.Danger.Foreground"),
            _ => ("正在准备", "Brush.Text.Secondary")
        };
        if (phaseChanged)
        {
            CaptureOverviewLabel.Text = label;
            CaptureOverviewLabel.SetResourceReference(TextBlock.ForegroundProperty, foreground);
            UIElementAutomationPeer.FromElement(CaptureOverviewLabel)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
        CaptureOverviewDetail.Text = overview.Detail ?? "";
        CaptureOverviewDetail.Visibility = string.IsNullOrEmpty(overview.Detail) ? Visibility.Collapsed : Visibility.Visible;
        CaptureOverviewPanel.ToolTip = overview.Explanation;
        AutomationProperties.SetHelpText(CaptureOverviewLabel, overview.Explanation ?? "");
        if (overview.Phase == CaptureOverviewPhase.Recording && _captureController?.Current.StartedAt is { } started)
        {
            CaptureOverviewPipTime.Text = PipAvatar.At(started, MeetingTime.GetTimeZone(_services?.Settings.MeetingsTimeZoneId));
            CaptureOverviewPipTime.Visibility = Visibility.Visible;
        }
        else CaptureOverviewPipTime.Visibility = Visibility.Collapsed;
        if (phaseChanged) UpdateCaptureElapsedTimer();
    }

    private void UpdateCaptureElapsedTimer()
    {
        if (!IsVisible || _captureOverview?.Phase != CaptureOverviewPhase.Recording)
        {
            _captureElapsedTimer.Stop();
            CaptureOverviewElapsed.Visibility = Visibility.Collapsed;
            return;
        }
        if (_captureElapsedTimer.IsEnabled) return;
        UpdateCaptureElapsed();
        _captureElapsedTimer.Start();
    }

    private void UpdateCaptureElapsed()
    {
        if (_captureController?.Current is not { IsRecording: true, Report: { } report }) return;
        var elapsed = report.Duration;
        var text = elapsed.TotalHours >= 1 ? $"{(long)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        if (CaptureOverviewElapsed.Text != text) CaptureOverviewElapsed.Text = text;
        CaptureOverviewElapsed.Visibility = Visibility.Visible;
    }

    private void OpenCaptureOverview_Click(object sender, RoutedEventArgs e) => _openCaptureOverview?.Invoke();
}
