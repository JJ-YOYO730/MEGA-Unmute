using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace MeetingAudioAgent.App;

internal static class WindowBoundsActionsCheck
{
    public static async Task<bool> RunAsync(MainWindow window, string folder)
    {
        var results = new List<object>();
        var success = false;
        try
        {
            var laptop = new Rectangle(0, 0, 1366, 728);
            var defaultBounds = new Rectangle(23, -56, 1320, 880);
            Require(MainWindow.FitWindowBounds(defaultBounds, laptop) == new Rectangle(23, 0, 1320, 728),
                "1366×768 laptop keeps the title bar and bottom within the taskbar-reduced area");
            var leftMonitor = new Rectangle(-1920, -200, 1920, 1040);
            var crossing = new Rectangle(-900, -300, 1980, 1320);
            Require(MainWindow.FitWindowBounds(crossing, leftMonitor) == leftMonitor,
                "oversized window fits a monitor left of and above the primary monitor");
            var minimum = MainWindow.FitWindowMinimum(laptop.Size, new DpiScale(1.5, 1.5), (900, 620));
            Require(minimum == (900d, 485d), "150% scale lowers only the minimum dimension constrained by the screen");
            var handSized = new Rectangle(-1540, 35, 1000, 650);
            Require(MainWindow.FitWindowBounds(handSized, leftMonitor) == handSized,
                "already visible manual size and position are preserved");

            var hWnd = new WindowInteropHelper(window).Handle;
            if (!MainWindow.TryGetWindowWorkArea(hWnd, out var area)) throw new IOException("No monitor work area.");
            var originalDpi = (int)Math.Round(VisualTreeHelper.GetDpi(window).PixelsPerInchX);
            await Settle(window, () => area.Contains(ReadBounds(hWnd)));
            Record("real startup within work area", area.Contains(ReadBounds(hWnd)));

            var outside = new Rectangle(area.X, area.Y, area.Width, area.Height + 64);
            Record("native oversized request sent", SetWindowPos(hWnd, IntPtr.Zero,
                outside.X, outside.Y, outside.Width, outside.Height, 0x0004 | 0x0010));
            await Settle(window, () => area.Contains(ReadBounds(hWnd)));
            Record("native window returned to work area", area.Contains(ReadBounds(hWnd)));

            // Simulate a DPI notification whose requested size cannot fit, without changing display settings.
            var highDpi = Math.Max(144, (int)Math.Ceiling(area.Height * 96 / 620.0) + 24);
            var suggested = new NativeRect { Left = outside.Left, Top = outside.Top, Right = outside.Right, Bottom = outside.Bottom };
            SendMessage(hWnd, 0x02E0, new IntPtr((highDpi << 16) | highDpi), ref suggested);
            await Settle(window, () => Math.Abs(VisualTreeHelper.GetDpi(window).PixelsPerInchY - highDpi) < 1
                && area.Contains(ReadBounds(hWnd)) && window.MinHeight < 620);
            Record("synthetic DPI notification clamps actual window and minimum size",
                Math.Abs(VisualTreeHelper.GetDpi(window).PixelsPerInchY - highDpi) < 1 && area.Contains(ReadBounds(hWnd))
                && window.MinHeight <= Math.Floor(area.Height * 96.0 / highDpi));

            await UiTourRunner.ResizeForTourAsync(window, originalDpi, 950, 630);
            Record("existing walkthrough can resize after DPI change", area.Contains(ReadBounds(hWnd)));
            window.WindowState = WindowState.Maximized;
            await Settle(window, () => window.WindowState == WindowState.Maximized);
            Record("native maximize preserved", window.WindowState == WindowState.Maximized);
            window.WindowState = WindowState.Normal;
            await Settle(window, () => area.Contains(ReadBounds(hWnd)));
            Record("restored window is visible", area.Contains(ReadBounds(hWnd)));
            success = true;
        }
        catch (Exception ex) { results.Add(new { failure = ex.ToString() }); }
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "ui-actions-window.json"),
            JsonSerializer.Serialize(new { success, results }, new JsonSerializerOptions { WriteIndented = true }));
        return success;

        void Record(string name, bool pass)
        {
            results.Add(new { name, pass });
            Require(pass, name);
        }
    }

    private static async Task Settle(Window window, Func<bool> accepted)
    {
        for (var test = 0; test < 20; test++)
        {
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            if (accepted()) return;
            await Task.Delay(40);
        }
    }

    private static void Require(bool pass, string name)
    {
        if (!pass) throw new InvalidOperationException(name);
    }

    private static Rectangle ReadBounds(IntPtr window) => GetWindowRect(window, out var rect)
        ? Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom) : throw new IOException("No native window bounds.");

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, ref NativeRect rect);
}
