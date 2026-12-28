using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using MeetingAudioAgent.App.Presentation;
using UserControl = System.Windows.Controls.UserControl;

namespace MeetingAudioAgent.App.Capture;

public partial class CapturePanel : UserControl
{
    private readonly RecordingCaptureController _controller;
    private bool _refreshing;
    private int _refreshPending;

    private readonly Action _openSettings;
    private void Settings_Click(object sender, RoutedEventArgs e) => _openSettings();
    public CapturePanel(RecordingCaptureController controller, Action openSettings)
    {
        _openSettings = openSettings;
        _controller = controller;
        InitializeComponent();
        RecordingReport.Expanded += (_, _) => Refresh();
        SuppressionLine.Text = RecordingCaptureController.AutoRecordPausedMessage;
        Loaded += (_, _) => { _controller.Changed += Controller_Changed; Refresh(); };
        Unloaded += (_, _) => _controller.Changed -= Controller_Changed;
    }

    private void Controller_Changed(object? sender, EventArgs args)
    {
        if (Interlocked.Exchange(ref _refreshPending, 1) != 0 || Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            Interlocked.Exchange(ref _refreshPending, 0);
            if (IsLoaded) Refresh();
        }));
    }

    private void Refresh()
    {
        _refreshing = true;
        try
        {
            var status = _controller.Current;
            var settings = _controller.Options;
            RecordingMarker.Visibility = status.IsRecording ? Visibility.Visible : Visibility.Collapsed;
            Clock.Text = status.Report is { } report ? FormatDuration(report.Duration) : "";
            RecordingTitle.Text = status.IsRecording || status.IsSaving ? status.Title ?? "" : "";
            PipTime.Text = status.IsRecording && status.StartedAt is { } started ? PipAvatar.At(started, TimeZoneInfo.Local) : "";
            PipTime.Visibility = PipTime.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            StatusLine.Text = status.Message;
            HealthLine.Text = status.HealthWarning ?? "";
            HealthLine.Visibility = HealthLine.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            SuppressionLine.Visibility = status.AutoRecordSuppressed && !status.IsRecording && settings.AutoRecordMeetings &&
                status.Message != RecordingCaptureController.AutoRecordPausedMessage ? Visibility.Visible : Visibility.Collapsed;
            StartButton.IsEnabled = status.CanStart;
            StopButton.IsEnabled = status.IsRecording;
            ManualMute.IsEnabled = status.IsRecording;
            ManualMute.IsChecked = status.ManualMicrophoneMute;
            ChannelStatus.Text = status.IsRecording && status.Report is { } active ?
                $"左声道 · {active.MicrophoneMuteReason ?? active.Microphone ?? "麦克风不可用，补零"}    右声道 · {active.ComputerOutput ?? "播放设备不可用，补零"}\n{active.MeetingMuteStatus}" :
                "";
            ChannelStatus.Visibility = ChannelStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

            PendingPanel.Visibility = status.Pending.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!ReferenceEquals(PendingFiles.ItemsSource, status.Pending))
            {
                var previous = (PendingFiles.SelectedItem as CapturePending)?.Id;
                PendingFiles.ItemsSource = status.Pending;
                PendingFiles.SelectedItem = status.Pending.FirstOrDefault(item => item.Id == previous) ?? status.Pending.FirstOrDefault();
            }
            RefreshPendingSelection();
            ReportPanel.Visibility = status.Report is not null ? Visibility.Visible : Visibility.Collapsed;
            if (RecordingReport.IsExpanded)
                Report.Text = status.Report is { } details ? FormatReport(details, status.LastSavedPath) : "";
        }
        finally { _refreshing = false; }

    }

    private void RefreshPendingSelection()
    {
        var pending = PendingFiles.SelectedItem as CapturePending;
        var status = _controller.Current;
        PendingPath.Text = pending?.LocalPath ?? "";
        Recover.IsEnabled = pending is not null && (pending.CanRecover || pending.ReadyToRegister) && !status.IsRecording && !status.IsSaving;
        OpenPending.IsEnabled = pending is not null;
    }

    private static string FormatReport(CaptureReport report, string? savedPath)
    {
        var lines = new List<string>
        {
            report.Title,
            $"{report.StartedAt:yyyy-MM-dd HH:mm:ss} 开始 · {FormatDuration(report.Duration)} · {(report.Automatic ? "自动录制" : "手动录制")}",
            "44.1 kHz 立体声 MP3 · 左麦克风 · 右电脑声音",
            "麦克风 · " + (report.Microphone ?? "不可用"),
            "播放设备 · " + (report.ComputerOutput ?? "不可用"),
            report.MicrophoneMuteReason ?? report.MeetingMuteStatus,
            $"左声道补零 {report.MicrophoneSilentFrames / (double)CaptureTimeline.SampleRate:0.0} 秒，右声道补零 {report.ComputerSilentFrames / (double)CaptureTimeline.SampleRate:0.0} 秒",
            "补零包含主动静音和设备没有发送数据的时段。疑似异常见下方记录。"
        };
        if (report.EndedAt is not null && savedPath?.Contains(report.Id.ToString("N"), StringComparison.OrdinalIgnoreCase) == true)
            lines.Add(savedPath);
        lines.AddRange(report.Events.Select(item => $"{FormatDuration(item.At)}  {item.Description}"));
        return string.Join(Environment.NewLine, lines);
    }

    private static string FormatDuration(TimeSpan value) => $"{(long)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}";

    private async void Start_Click(object sender, RoutedEventArgs args) => await RunAsync(_controller.StartManualAsync);
    private async void Stop_Click(object sender, RoutedEventArgs args) => await RunAsync(_controller.StopAsync);

    private async void ManualMute_Changed(object sender, RoutedEventArgs args)
    {
        if (!_refreshing && IsLoaded) await RunAsync(() => _controller.SetManualMicrophoneMutedAsync(ManualMute.IsChecked == true));
    }

    private void PendingFiles_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (!_refreshing) RefreshPendingSelection();
    }

    private async void Recover_Click(object sender, RoutedEventArgs args)
    {
        if (PendingFiles.SelectedItem is CapturePending pending) await RunAsync(() => _controller.RecoverAsync(pending.Id));
    }

    private void OpenPending_Click(object sender, RoutedEventArgs args) => OpenFolder(Path.GetDirectoryName(PendingPath.Text));

    private void OpenFolder(string? path)
    {
        try
        {
            if (!Directory.Exists(path)) throw new DirectoryNotFoundException("文件夹暂不可用。");
            using var process = Process.Start(new ProcessStartInfo(path!) { UseShellExecute = true });
        }
        catch (Exception ex) { PanelError.Text = "无法打开文件夹：" + ex.Message; }
    }

    private async Task RunAsync(Func<Task> action)
    {
        PanelError.Text = "";
        try { await action(); }
        catch (Exception ex) { PanelError.Text = ex.Message; }
        finally { if (IsLoaded) Refresh(); }
    }
}
