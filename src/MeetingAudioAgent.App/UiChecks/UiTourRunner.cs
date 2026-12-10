using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MeetingAudioAgent.App;

/// <summary>
/// Diagnostic walkthrough (<c>--ui-tour &lt;folder&gt;</c>) on isolated data.
/// Visits every page at 900 × 620 DIPs and three scaling levels, then at the
/// 1366 × 768 and 1920 × 1080 (125%) sizes that DESIGN.md also requires.
/// </summary>
internal static class UiTourRunner
{
    private const int TourWidth = 900;
    private const int TourHeight = 620;

    /// <summary>Name, size in DIPs and DPI. 1536 × 864 DIPs at 120 DPI is a 1920 × 1080 screen at 125%;
    /// on a smaller work area the window is clamped and the report records the size actually used.</summary>
    private static readonly (string Name, int Width, int Height, int Dpi)[] Scenarios =
    [
        ("900x620-100pct", 900, 620, 96),
        ("900x620-125pct", 900, 620, 120),
        ("900x620-150pct", 900, 620, 144),
        ("1366x768-100pct", 1366, 768, 96),
        ("1920x1080-125pct", 1536, 864, 120),
    ];
    private const uint WmDpiChanged = 0x02E0;

    public static async Task RunAsync(MainWindow window, string outputFolder, TimeSpan startupElapsed)
    {
        Directory.CreateDirectory(outputFolder);
        var timings = new List<object>();
        var layouts = new List<object>();
        var notes = new List<string>();
        window.WindowState = WindowState.Normal;
        window.Left = 20;
        window.Top = 20;
        var handle = new WindowInteropHelper(window).Handle;
        var monitorDpi = GetDpiForWindow(handle);

        async Task<double> Measure(string label, Func<Task> action)
        {
            var watch = Stopwatch.StartNew();
            await action();
            await Idle(window);
            watch.Stop();
            timings.Add(new { label, ms = Math.Round(watch.Elapsed.TotalMilliseconds, 1), workingSetMb = WorkingSetMb() });
            return watch.Elapsed.TotalMilliseconds;
        }

        await Idle(window);
        await Task.Delay(800); // Let the initial WebView draw after startup-to-ready.
        foreach (var (markName, markMs) in StartupTimeline.Marks) timings.Add(new { label = "startup/" + markName, ms = markMs, workingSetMb = 0.0 });
        timings.Add(new { label = "startup-to-ready", ms = Math.Round(startupElapsed.TotalMilliseconds, 1), workingSetMb = WorkingSetMb() });

        var rows = window.ViewModel.Recordings.ToArray();
        var withMinutes = rows.Where(x => x.Meeting?.HasMinutes == true).ToArray();
        var longest = withMinutes.OrderByDescending(x => x.Model.DurationMs ?? 0).FirstOrDefault();
        var latest = withMinutes.OrderByDescending(x => x.Meeting?.StartUtc ?? DateTimeOffset.MinValue).FirstOrDefault();
        notes.Add($"recordings={rows.Length} withMinutes={withMinutes.Length} longest={longest?.DisplayTitle} latest={latest?.DisplayTitle}");

        foreach (var (name, width, height, dpi) in Scenarios)
        {
            var scale = dpi / 96.0;
            await ResizeForTourAsync(window, dpi, width, height);
            foreach (var page in new[] { AppPage.Today, AppPage.Recordings, AppPage.Assistant, AppPage.Persons, AppPage.Settings, AppPage.Capture })
            {
                await Measure($"{name}/navigate/{page}", () => { window.Navigate(page); return Task.CompletedTask; });
                if (page == AppPage.Assistant)
                    await Measure($"{name}/assistant-data-ready", () => window.Assistant.WaitForInteractionAsync());
                await CaptureLayoutAsync(window, outputFolder, name, page, page.ToString(), scale, layouts);
            }
            foreach (var (tag, row) in new[] { ("latest", latest), ("longest", longest) })
            {
                if (row is null) continue;
                await Measure($"{name}/open-minutes/{tag}", () => window.OpenMeetingAsync(row.Id));
                await CaptureLayoutAsync(window, outputFolder, name, AppPage.Minutes, $"minutes_{tag}", scale, layouts);
                await Measure($"{name}/open-transcript/{tag}", () => window.OpenTranscriptAsync(row.Id));
                await CaptureLayoutAsync(window, outputFolder, name, AppPage.Transcript, $"transcript_{tag}", scale, layouts);
            }
        }

        CaptureDarkTrayPreview(Path.Combine(outputFolder, "tray-dark-preview.png"));
        notes.Add("Tray icons rendered on a dark taskbar preview at 100%, 125%, and 150%.");
        await ResizeForTourAsync(window, (int)monitorDpi);
        window.Navigate(AppPage.Today);
        await Idle(window);
        if (FindVisibleBrowser(window) is { } overview) overview.ZoomFactor = 1;
        using var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime; var wall = Stopwatch.StartNew();
        await Task.Delay(TimeSpan.FromSeconds(20));
        process.Refresh();
        var idleCpuPct = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds / wall.Elapsed.TotalMilliseconds / Environment.ProcessorCount * 100;
        timings.Add(new { label = "idle-20s-cpu-percent-of-machine", ms = Math.Round(idleCpuPct, 3), workingSetMb = WorkingSetMb() });

        var report = new
        {
            version = typeof(App).Assembly.GetName().Version?.ToString(),
            at = DateTimeOffset.Now, monitorDpi,
            scenarios = Scenarios.Select(x => new { name = x.Name, widthDip = x.Width, heightDip = x.Height, dpi = x.Dpi }),
            layouts, timings, notes
        };
        await File.WriteAllTextAsync(Path.Combine(outputFolder, "ui-tour.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    internal static async Task ResizeForTourAsync(Window window, int dpi, int width = TourWidth, int height = TourHeight)
    {
        window.WindowState = WindowState.Normal;
        window.Width = width;
        window.Height = height;
        window.UpdateLayout();
        await Idle(window);
        var handle = new WindowInteropHelper(window).Handle;
        if (!GetWindowRect(handle, out var rect)) throw new IOException("无法读取走查窗口的位置。");

        // Send WPF the same notification used on a monitor DPI change, scoped to this
        // window. This exercises native re-layout without changing Windows display settings.
        if (!MainWindow.TryGetWindowWorkArea(handle, out var workArea)) throw new IOException("无法读取走查显示器的工作区。");
        var fitted = MainWindow.FitWindowBounds(new Rectangle(rect.Left, rect.Top, width * dpi / 96, height * dpi / 96), workArea);
        rect.Left = fitted.Left;
        rect.Top = fitted.Top;
        rect.Right = fitted.Right;
        rect.Bottom = fitted.Bottom;
        if (Math.Abs(VisualTreeHelper.GetDpi(window).PixelsPerInchX - dpi) > 0.01)
        {
            SendMessage(handle, WmDpiChanged, new IntPtr((dpi << 16) | dpi), ref rect);
            await Idle(window);
        }
        const uint keepZOrderAndActivation = 0x0004 | 0x0010;
        if (!SetWindowPos(handle, IntPtr.Zero, fitted.Left, fitted.Top, fitted.Width, fitted.Height, keepZOrderAndActivation))
            throw new IOException("无法调整走查窗口。");
        var scale = dpi / 96.0;
        var expectedWidth = fitted.Width / scale;
        var expectedHeight = fitted.Height / scale;
        var resizeClock = Stopwatch.StartNew();
        do
        {
            await Idle(window);
            if (Math.Abs(VisualTreeHelper.GetDpi(window).DpiScaleX - scale) <= 0.001 &&
                Math.Abs(window.ActualWidth - expectedWidth) <= 2 && Math.Abs(window.ActualHeight - expectedHeight) <= 2) return;
            await Task.Delay(50);
        } while (resizeClock.Elapsed < TimeSpan.FromSeconds(3));
        throw new InvalidOperationException($"走查窗口未达到 {expectedWidth:F1} × {expectedHeight:F1} DIP、{dpi} DPI。"
            + $"实测 {window.ActualWidth:F1} × {window.ActualHeight:F1}、{VisualTreeHelper.GetDpi(window).PixelsPerInchX:F1} DPI。");
    }

    private static async Task CaptureLayoutAsync(MainWindow window, string outputFolder, string scenario,
        AppPage page, string name, double scale, List<object> layouts)
    {
        try { await CaptureLayoutCoreAsync(window, outputFolder, scenario, page, name, scale, layouts); }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException { InnerException: COMException })
        {
            // When msedgewebview2.exe exits, WebSurface releases the control on a later dispatcher turn,
            // so the tour first meets a disposed CoreWebView2. Say what happened and where to look.
            throw new InvalidOperationException(
                $"走查在 {scenario}/{name} 截图时 WebView2 已不可用，多半是浏览器进程退出（受限沙箱中常见）。"
                + "请查看数据副本 cache 目录下的 web-ui.log 和 WebView2 用户数据目录下的 EBWebView\\Crashpad。", error);
        }
    }

    private static async Task CaptureLayoutCoreAsync(MainWindow window, string outputFolder, string scenario,
        AppPage page, string name, double scale, List<object> layouts)
    {
        // Allow the navigation's WebView2 host and its first DOM state to attach.
        for (var attempt = 0; attempt < 60 && (page switch
        {
            AppPage.Today => window.TodayWeb is { IsShown: false },
            AppPage.Recordings => window.RecordingsWeb is { IsShown: false },
            AppPage.Assistant => window.FollowUpsWeb is { IsShown: false },
            AppPage.Minutes => window.MinutesWeb is { IsShown: false },
            AppPage.Settings => App.WebUiEnabled && window.SettingsSurface is not { IsReady: true },
            _ => false
        }); attempt++) await Task.Delay(100);
        await Task.Delay(300);

        JsonElement? webLayout = null;
        if (FindVisibleBrowser(window) is { CoreWebView2: { } web } view)
        {
            if (web.IsSuspended) web.Resume();
            if (page == AppPage.Today)
            {
                const string overviewLoaded = "!!document.querySelector('#dayDate')?.textContent";
                var clock = Stopwatch.StartNew();
                while (await web.ExecuteScriptAsync(overviewLoaded).WaitAsync(TimeSpan.FromSeconds(5)) != "true")
                {
                    if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new InvalidOperationException("今日概览未加载走查资料。");
                    await Task.Delay(100);
                }
            }
            const string sample = """
                (() => ({ scale: devicePixelRatio, width: innerWidth, height: innerHeight,
                    scrollWidth: Math.max(document.documentElement.scrollWidth, document.querySelector('.page')?.scrollWidth ?? 0,
                        document.querySelector('.settings-scroll')?.scrollWidth ?? 0) }))()
                """;
            var metrics = await web.ExecuteScriptAsync(sample).WaitAsync(TimeSpan.FromSeconds(10));
            using (var document = JsonDocument.Parse(metrics))
            {
                var ratio = document.RootElement.GetProperty("scale").GetDouble();
                // Chromium tracks the real display. Apply the remainder of the simulated
                // WPF DPI to the WebView's layout as browser zoom.
                if (Math.Abs(ratio - scale) > 0.001) view.ZoomFactor *= scale / ratio;
            }
            for (var attempt = 0; attempt < 20; attempt++)
            {
                await Task.Delay(50);
                using var document = JsonDocument.Parse(await web.ExecuteScriptAsync(sample).WaitAsync(TimeSpan.FromSeconds(10)));
                webLayout = document.RootElement.Clone();
                if (Math.Abs(webLayout.Value.GetProperty("scale").GetDouble() - scale) < 0.01) break;
            }
            if (webLayout is null || Math.Abs(webLayout.Value.GetProperty("scale").GetDouble() - scale) >= 0.01)
                throw new InvalidOperationException($"WebView2 未达到走查缩放比例 {scale:P0}。");
        }
        var screenshot = $"{scenario}_{name}.png";
        await CapturePageAsync(window, Path.Combine(outputFolder, screenshot));
        layouts.Add(new { scenario, page = page.ToString(), screenshot, wpfDpi = VisualTreeHelper.GetDpi(window).PixelsPerInchX,
            widthDip = window.ActualWidth, heightDip = window.ActualHeight, web = webLayout });
    }

    private static double WorkingSetMb() { using var p = Process.GetCurrentProcess(); p.Refresh(); return Math.Round(p.WorkingSet64 / 1048576.0, 1); }
    private static Task Idle(Window window) => window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;

    private static void CaptureDarkTrayPreview(string path)
    {
        var states = new[] { ("TrayNormalDark.ico", "正常"), ("TrayAttentionDark.ico", "需要处理"), ("TrayRecordingDark.ico", "录音中") };
        using var bitmap = new Bitmap(448, 176);
        using var graphics = Graphics.FromImage(bitmap);
        using var font = new System.Drawing.Font("Microsoft YaHei UI", 11);
        using var text = new SolidBrush(System.Drawing.Color.FromArgb(242, 240, 237));
        graphics.Clear(System.Drawing.Color.FromArgb(28, 28, 30));
        for (var column = 0; column < states.Length; column++)
            graphics.DrawString(states[column].Item2, font, text, 102 + column * 112, 12);
        foreach (var (size, y) in new[] { (16, 48), (20, 88), (24, 128) })
        {
            graphics.DrawString($"{size * 100 / 16}%", font, text, 16, y);
            for (var column = 0; column < states.Length; column++)
            {
                var uri = new Uri("pack://application:,,,/Resources/" + states[column].Item1);
                using var stream = System.Windows.Application.GetResourceStream(uri).Stream;
                using var icon = new Icon(stream, size, size);
                graphics.DrawIcon(icon, new Rectangle(122 + 112 * column - size / 2, y, size, size));
            }
        }
        bitmap.Save(path, ImageFormat.Png);
    }

    private static WebView2? FindVisibleBrowser(DependencyObject parent)
    {
        if (parent is WebView2 browser && browser.IsVisible) return browser;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindVisibleBrowser(VisualTreeHelper.GetChild(parent, i)) is { } child) return child;
        return null;
    }

    internal static async Task CapturePageAsync(MainWindow window, string path, FrameworkElement? popup = null, int? outputWidth = null)
    {
        await Idle(window);
        using var bitmap = CaptureWindow(window, out var rect);
        if (FindVisibleBrowser(window) is { CoreWebView2: { } web } view)
        {
            var origin = view.PointToScreen(new System.Windows.Point());
            var end = view.PointToScreen(new System.Windows.Point(view.ActualWidth, view.ActualHeight));
            if (web.IsSuspended) web.Resume();
            using var buffer = new MemoryStream();
            await web.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, buffer).WaitAsync(TimeSpan.FromSeconds(10));
            buffer.Position = 0;
            using var image = Image.FromStream(buffer);
            using var graphics = Graphics.FromImage(bitmap);
            graphics.DrawImage(image, Rectangle.FromLTRB((int)origin.X - rect.Left, (int)origin.Y - rect.Top,
                (int)end.X - rect.Left, (int)end.Y - rect.Top));
        }
        if (popup is not null)
        {
            var origin = popup.PointToScreen(new System.Windows.Point());
            var end = popup.PointToScreen(new System.Windows.Point(popup.ActualWidth, popup.ActualHeight));
            var dpi = VisualTreeHelper.GetDpi(popup);
            var popupBitmap = new RenderTargetBitmap((int)Math.Ceiling(popup.ActualWidth * dpi.DpiScaleX),
                (int)Math.Ceiling(popup.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            popupBitmap.Render(popup);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(popupBitmap));
            using var buffer = new MemoryStream();
            encoder.Save(buffer);
            buffer.Position = 0;
            using var image = Image.FromStream(buffer);
            using var graphics = Graphics.FromImage(bitmap);
            graphics.DrawImage(image, Rectangle.FromLTRB((int)origin.X - rect.Left, (int)origin.Y - rect.Top,
                (int)end.X - rect.Left, (int)end.Y - rect.Top));
        }
        if (outputWidth is { } width && width != bitmap.Width)
        {
            using var resized = new Bitmap(width, (int)Math.Round((double)bitmap.Height * width / bitmap.Width));
            using var graphics = Graphics.FromImage(resized);
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(bitmap, 0, 0, resized.Width, resized.Height);
            resized.Save(path, ImageFormat.Png);
        }
        else bitmap.Save(path, ImageFormat.Png);
    }

    internal static void CaptureVisibleWindow(Window window, string path)
    {
        if (!GetWindowRect(new WindowInteropHelper(window).Handle, out var rect))
            throw new IOException("无法读取截图窗口的位置。");
        using var bitmap = new Bitmap(rect.Right - rect.Left, rect.Bottom - rect.Top);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(rect.Left, rect.Top, 0, 0, bitmap.Size);
        bitmap.Save(path, ImageFormat.Png);
    }

    internal static void Capture(Window window, string path)
    {
        if (window.AllowsTransparency)
        {
            var dpi = VisualTreeHelper.GetDpi(window);
            var image = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX),
                (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            image.Render(window);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(path);
            encoder.Save(file);
            return;
        }
        using var bitmap = CaptureWindow(window, out _);
        bitmap.Save(path, ImageFormat.Png);
    }

    /// <summary>
    /// Renders the window's WPF content into a bitmap the size of the window rectangle.
    /// PrintWindow returned black for the hardware-rendered WPF shell, so the native
    /// sidebar, top bar and the transcript and capture pages were missing from screenshots.
    /// RenderTargetBitmap draws the visual tree directly and does not depend on the window
    /// being repainted or unobscured. Hosted HWNDs (WebView2) stay empty here; callers paint
    /// them on top from CapturePreviewAsync.
    /// </summary>
    private static Bitmap CaptureWindow(Window window, out Rect rect)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (!GetWindowRect(handle, out rect)) throw new IOException("无法读取截图窗口的尺寸。");
        var width = Math.Max(1, rect.Right - rect.Left);
        var height = Math.Max(1, rect.Bottom - rect.Top);
        window.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(window);
        var rendered = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        rendered.Render(window);
        var bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try { rendered.CopyPixels(Int32Rect.Empty, data.Scan0, data.Stride * height, data.Stride); }
        finally { bitmap.UnlockBits(data); }
        return bitmap;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, uint message, IntPtr wParam, ref Rect lParam);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
