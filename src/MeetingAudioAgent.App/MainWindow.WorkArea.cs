using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private (double Width, double Height) _normalWindowMinimum;
    private (Rectangle Area, double DpiX, double DpiY)? _lastWindowWorkArea;
    private bool _windowFitPending;
    private bool _windowInSizeMove;

    private void WatchWindowWorkArea(HwndSource source)
    {
        _normalWindowMinimum = (MinWidth, MinHeight);
        source.AddHook(WindowWorkAreaMessage);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) RefitWindowWorkArea();
        };
        StateChanged += (_, _) => RefitWindowWorkArea();
        DpiChanged += (_, _) => RefitWindowWorkArea();
        LocationChanged += (_, _) => QueueFitWindowWorkArea();
        SizeChanged += (_, _) =>
        {
            // Leave more room for the scrollable pages when the monitor forces a narrower window.
            SidebarColumn.Width = new GridLength(ActualWidth < 880 ? 154 : 220);
            ToolbarSearch.Width = Math.Clamp(ActualWidth - SidebarColumn.Width.Value - 300, 105, 232);
            QueueFitWindowWorkArea();
        };
        QueueFitWindowWorkArea();
    }

    private IntPtr WindowWorkAreaMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int enterSizeMove = 0x0231, exitSizeMove = 0x0232;
        const int displayChange = 0x007E, settingChange = 0x001A, setWorkArea = 0x002F;
        switch (message)
        {
            case enterSizeMove: _windowInSizeMove = true; break;
            case exitSizeMove:
                _windowInSizeMove = false;
                QueueFitWindowWorkArea();
                break;
            case displayChange:
            case settingChange when wParam == setWorkArea:
                RefitWindowWorkArea();
                break;
        }
        return IntPtr.Zero;
    }

    private void RefitWindowWorkArea()
    {
        _lastWindowWorkArea = null;
        QueueFitWindowWorkArea();
    }

    private void QueueFitWindowWorkArea()
    {
        if (_windowFitPending || _windowInSizeMove || Dispatcher.HasShutdownStarted) return;
        _windowFitPending = true;
        // Let WPF apply the WM_DPICHANGED position before selecting the destination display.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _windowFitPending = false;
            if (_windowInSizeMove || !IsVisible || WindowState != WindowState.Normal) return;
            var handle = new WindowInteropHelper(this).Handle;
            if (!TryGetWindowWorkArea(handle, out var workArea) || !GetWindowRect(handle, out var bounds)) return;
            var scale = VisualTreeHelper.GetDpi(this);
            var area = (workArea, scale.DpiScaleX, scale.DpiScaleY);
            var changedArea = _lastWindowWorkArea != area;
            _lastWindowWorkArea = area;
            var minimum = FitWindowMinimum(workArea.Size, scale, _normalWindowMinimum);
            SetCurrentValue(MinWidthProperty, minimum.Width);
            SetCurrentValue(MinHeightProperty, minimum.Height);
            var current = bounds.ToRectangle();
            // Keep intentional moves on the same display, including native snap behavior.
            if (!changedArea && current.Width <= workArea.Width && current.Height <= workArea.Height) return;
            var target = FitWindowBounds(current, workArea);
            if (target != current)
                SetWindowPos(handle, IntPtr.Zero, target.X, target.Y, target.Width, target.Height, 0x0004 | 0x0010);
        });
    }

    // The owner may already have moved to a different DPI while an owned HWND is
    // still using the original scale. Position both surfaces in device pixels.
    internal static void AlignModalWindow(Window owner, Window layer, bool backdrop)
    {
        var handle = new WindowInteropHelper(layer).Handle;
        if (handle == IntPtr.Zero || !owner.IsVisible || owner.WindowState == WindowState.Minimized
            || !GetWindowRect(handle, out var bounds)) return;
        var start = owner.PointToScreen(new System.Windows.Point());
        var end = owner.PointToScreen(new System.Windows.Point(owner.ActualWidth, owner.ActualHeight));
        var rect = Rectangle.FromLTRB((int)Math.Round(start.X), (int)Math.Round(start.Y),
            (int)Math.Round(end.X), (int)Math.Round(end.Y));
        if (rect.Width <= 0 || rect.Height <= 0) return;
        var current = bounds.ToRectangle();
        if (!backdrop)
        {
            rect = new Rectangle(rect.X + (rect.Width - current.Width) / 2,
                rect.Y + (rect.Height - current.Height) / 2, current.Width, current.Height);
            if (TryGetWindowWorkArea(new WindowInteropHelper(owner).Handle, out var area))
                rect = FitWindowBounds(rect, area);
        }
        if (rect != current)
            SetWindowPos(handle, IntPtr.Zero, rect.X, rect.Y, rect.Width, rect.Height, 0x0004 | 0x0010);
    }

    internal static Rectangle FitWindowBounds(Rectangle current, Rectangle workArea)
    {
        var width = Math.Min(current.Width, workArea.Width);
        var height = Math.Min(current.Height, workArea.Height);
        return new Rectangle(Math.Clamp(current.Left, workArea.Left, workArea.Right - width),
            Math.Clamp(current.Top, workArea.Top, workArea.Bottom - height), width, height);
    }

    internal static (double Width, double Height) FitWindowMinimum(System.Drawing.Size workArea, DpiScale scale,
        (double Width, double Height) preferred) =>
        (Math.Min(preferred.Width, Math.Floor(workArea.Width / scale.DpiScaleX)),
         Math.Min(preferred.Height, Math.Floor(workArea.Height / scale.DpiScaleY)));

    internal static bool TryGetWindowWorkArea(IntPtr handle, out Rectangle workArea)
    {
        workArea = Rectangle.Empty;
        if (handle == IntPtr.Zero) return false;
        const uint nearestMonitor = 2;
        var monitor = MonitorFromWindow(handle, nearestMonitor);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return false;
        workArea = info.Work.ToRectangle();
        return workArea.Width > 0 && workArea.Height > 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect bounds);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
