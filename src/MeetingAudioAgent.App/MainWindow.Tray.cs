using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.Views;
using Forms = System.Windows.Forms;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private enum TrayIconState { Normal, Recording, Attention }

    private Icon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayRecording;
    private (TrayIconState State, bool Dark)? _trayIconState;
    private bool _trayCompanionPending;
    internal Forms.ContextMenuStrip? TrayMenuForCheck => _tray?.ContextMenuStrip;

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

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        source?.AddHook(CaptionHitTest);
        if (source is not null) WatchWindowWorkArea(source);
    }

    private IntPtr CaptionHitTest(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message is not (0x84 or 0xA1 or 0xA2 or 0x202) || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return IntPtr.Zero;
        if (message == 0xA1 && wParam == 9) { handled = CaptionMax.CaptureMouse(); return IntPtr.Zero; }
        if (message is 0x202 or 0xA2 && CaptionMax.IsMouseCaptured)
        {
            var cursor = System.Windows.Forms.Cursor.Position;
            var inside = new System.Windows.Rect(CaptionMax.RenderSize).Contains(CaptionMax.PointFromScreen(new(cursor.X, cursor.Y)));
            CaptionMax.ReleaseMouseCapture();
            if (inside) CaptionMax.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            handled = true;
        }
        if (message != 0x84) return IntPtr.Zero;
        var position = CaptionMax.PointFromScreen(new System.Windows.Point((short)lParam.ToInt64(), (short)(lParam.ToInt64() >> 16)));
        handled = position.X >= 0 && position.X < CaptionMax.ActualWidth && position.Y >= 5 && position.Y < CaptionMax.ActualHeight;
        return handled ? new IntPtr(9) : IntPtr.Zero;
    }

    private void Caption_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender == CaptionMin) System.Windows.SystemCommands.MinimizeWindow(this);
        else if (sender == CaptionClose) System.Windows.SystemCommands.CloseWindow(this);
        else if (WindowState == System.Windows.WindowState.Maximized) System.Windows.SystemCommands.RestoreWindow(this);
        else System.Windows.SystemCommands.MaximizeWindow(this);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    private void ApplyFrameTheme()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        var dark = AppearanceResources.DarkCaption ? 1 : 0;
        if (DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int)) < 0) DwmSetWindowAttribute(handle, 19, ref dark, sizeof(int));
        var square = 1;
        DwmSetWindowAttribute(handle, 33, ref square, sizeof(int));
        RefreshTrayIcon();
    }

    private void SetTrayCompanionPending(bool pending)
    {
        _trayCompanionPending = pending;
        UpdateFloatingPip();
        RefreshTrayIcon();
    }

    private void RefreshTrayIcon()
    {
        if (_tray is not { } tray) return;
        var capture = Volatile.Read(ref _captureOverview)?.Phase;
        var captureNeedsAttention = capture is CaptureOverviewPhase.Attention
            or CaptureOverviewPhase.Blocked or CaptureOverviewPhase.Unavailable;
        var needsAttention = captureNeedsAttention || _trayCompanionPending || _followUpsDue
            || _queueNeedsAttention || _localComponentsNeedAttention;
        var state = capture == CaptureOverviewPhase.Recording ? TrayIconState.Recording
            : needsAttention ? TrayIconState.Attention : TrayIconState.Normal;
        var key = (state, AppearanceResources.DarkTaskbar);
        if (_trayIconState == key) return;

        var (file, text) = state switch
        {
            TrayIconState.Recording => ("TrayRecording.ico", $"{App.ProductName} · 录音中"),
            TrayIconState.Attention => ("TrayAttention.ico", $"{App.ProductName} · 需要处理"),
            _ => ("TrayNormal.ico", App.ProductName)
        };
        var uri = new Uri("pack://application:,,,/Resources/" + (key.DarkTaskbar ? file.Replace(".ico", "Dark.ico") : file));
        using var stream = System.Windows.Application.GetResourceStream(uri).Stream;
        var next = new Icon(stream, System.Windows.Forms.SystemInformation.SmallIconSize);
        tray.Icon = next;
        tray.Text = text;
        _trayIcon?.Dispose();
        _trayIcon = next;
        _trayIconState = key;
    }

    private void DisposeTray()
    {
        var menu = _tray?.ContextMenuStrip;
        _tray?.Dispose();
        menu?.Dispose();
        _tray = null;
        _trayRecording = null;
        _trayIcon?.Dispose();
        _trayIcon = null;
        _trayIconState = null;
    }
}
