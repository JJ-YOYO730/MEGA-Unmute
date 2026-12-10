using System.Drawing;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.Views;
using Forms = System.Windows.Forms;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private TrayIconController? _tray;
    private Forms.ToolStripMenuItem? _trayRecording;
    private bool _trayCompanionPending;
    internal Forms.ContextMenuStrip? TrayMenuForCheck => _tray?.Menu;

    private Forms.ContextMenuStrip CreateTrayMenu()
    {
        var menu = new Forms.ContextMenuStrip { ShowImageMargin = false };
        var record = _trayRecording = new("开始录音");
        record.Click += (_, _) => _ = Dispatcher.InvokeAsync(ToggleRecordingAsync);
        menu.Items.Add(record);
        menu.Items.Add($"打开 {App.ProductName}", null, (_, _) => Dispatcher.Invoke(ShowFromTray));
        var pause = menu.Items.Add("暂停 Pip（1 小时）", null, (_, _) => Dispatcher.Invoke(PauseFloatingPip));
        menu.Items.Add("退出", null, (_, _) => Dispatcher.Invoke(async () =>
        {
            if (CanExit()) await ((App)System.Windows.Application.Current).ExitApplicationAsync();
        }));
        menu.Opening += (_, _) =>
        {
            RefreshTrayRecording(Recorder?.Current);
            pause.Enabled = _pipEnabled && !(_pipHiddenUntil > DateTimeOffset.UtcNow);
            var dark = AppearanceResources.DarkTaskbar && !AppearanceResources.IsHighContrastActive;
            if (dark) menu.Renderer = new Forms.ToolStripProfessionalRenderer(new DarkTrayColors());
            else menu.RenderMode = Forms.ToolStripRenderMode.System;
            menu.ForeColor = dark ? Color.FromArgb(229, 233, 240) : SystemColors.MenuText;
        };
        return menu;
    }

    private void RefreshTrayRecording(CaptureStatus? status)
    {
        if (_trayRecording is not { } item) return;
        item.Text = status?.IsRecording == true ? "停止录音" : "开始录音";
        item.Enabled = CanToggleRecording(status);
    }

    private sealed class DarkTrayColors : Forms.ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Color.FromArgb(24, 28, 35);
        public override Color MenuBorder => Color.FromArgb(58, 65, 77);
        public override Color MenuItemBorder => MenuBorder;
        public override Color MenuItemSelected => Color.FromArgb(44, 51, 63);
    }

    private void SetTrayCompanionPending(bool pending)
    {
        _trayCompanionPending = pending;
        UpdateFloatingPip();
        RefreshTrayIcon();
    }

    private void CreateTray()
    {
        _tray = new TrayIconController(CreateTrayMenu(), CurrentTrayIconState(), AppearanceResources.DarkTaskbar);
        _tray.DoubleClicked += () => Dispatcher.Invoke(ShowFromTray);
        _tray.BalloonClicked += (kind, cardId) => Dispatcher.Invoke(() =>
        {
            if (kind == TrayBalloonKind.Companion && cardId is not null) _ = ActivateCompanionNotificationAsync(cardId);
            else if (kind == TrayBalloonKind.FollowUp) ShowFollowUpsFromTray();
        });
        _tray.BalloonClosed += () => Dispatcher.Invoke(RequestCompanionEvaluation);
    }

    private bool TrayBalloonAvailable => _tray?.BalloonAvailable == true;

    private TrayIconState CurrentTrayIconState()
    {
        var capture = Volatile.Read(ref _captureOverview)?.Phase;
        var captureNeedsAttention = capture is CaptureOverviewPhase.Attention
            or CaptureOverviewPhase.Blocked or CaptureOverviewPhase.Unavailable;
        var needsAttention = captureNeedsAttention || _trayCompanionPending || _followUpsDue
            || _queueNeedsAttention || _localComponentsNeedAttention;
        return capture == CaptureOverviewPhase.Recording ? TrayIconState.Recording
            : needsAttention ? TrayIconState.Attention : TrayIconState.Normal;
    }

    private void RefreshTrayIcon() => _tray?.SetState(CurrentTrayIconState(), AppearanceResources.DarkTaskbar);

    private void DisposeTray()
    {
        _tray?.Dispose();
        _tray = null;
        _trayRecording = null;
    }
}
