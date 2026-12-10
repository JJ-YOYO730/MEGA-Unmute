using System.Runtime.InteropServices;
using System.Windows.Interop;
using MeetingAudioAgent.App.Presentation;

namespace MeetingAudioAgent.App;

/// <summary>Custom caption buttons, snap-layout hit testing and DWM frame theming.</summary>
public partial class MainWindow
{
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
}
