using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;

namespace MeetingAudioAgent.App.Diagnostics;

internal static class SupportBundle
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    internal static Task ExportAsync(AppServices services, string destination, CancellationToken ct = default)
    {
        destination = Path.GetFullPath(destination);
        if (!string.Equals(Path.GetExtension(destination), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("问题日志请保存为 ZIP 文件。", nameof(destination));
        ct.ThrowIfCancellationRequested();
        var paths = services.Paths;
        var settings = services.Settings;
        var mainWindow = System.Windows.Application.Current?.MainWindow;
        var scale = mainWindow?.CheckAccess() == true ? VisualTreeHelper.GetDpi(mainWindow) : (System.Windows.DpiScale?)null;
        var environment = new
        {
            schemaVersion = 1,
            generatedAt = DateTimeOffset.UtcNow,
            appVersion = typeof(App).Assembly.GetName().Version?.ToString(),
            buildVersion = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            windowsVersion = Environment.OSVersion.Version.ToString(),
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            dotnetVersion = Environment.Version.ToString(),
            webViewVersion = WebViewVersion(),
            webInterfaceEnabled = App.WebUiEnabled,
            services.IsReviewOnly,
            display = System.Windows.Forms.Screen.AllScreens.Select(screen => new
            {
                screen.Primary, workWidthPx = screen.WorkingArea.Width, workHeightPx = screen.WorkingArea.Height
            }).ToArray(),
            windowDpi = scale?.PixelsPerInchX,
            speech = new { endpoint = EndpointState(settings.ApiBaseUrl), credentialPresent = services.SettingsService.HasApiKey },
            minutes = new { endpoint = EndpointState(settings.TextApiBaseUrl), credentialPresent = File.Exists(paths.TextCredentialPath) },
            startup = StartupTimeline.Marks.Select(mark => new { name = mark.Name, elapsedMs = mark.Ms }).ToArray()
        };
        return Task.Run(() =>
        {
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
                {
                    WriteJson(zip, "environment.json", environment);
                    ct.ThrowIfCancellationRequested();
                    WriteJson(zip, "activity.json", SupportActivity.Capture(paths));
                    WriteJson(zip, "errors.json", new
                    {
                        events = SupportEvents.Read(paths.DataRoot),
                        localLogs = new[]
                        {
                            LogInfo(paths.DataRoot, "app-errors.log"), LogInfo(paths.DataRoot, "scan-errors.log"),
                            LogInfo(paths.DataRoot, "minutes-recovery.log"), LogInfo(paths.CacheDirectory, "web-ui.log")
                        }
                    });
                    using var readme = new StreamWriter(zip.CreateEntry("README.txt").Open());
                    readme.WriteLine("Unmute 问题日志");
                    readme.WriteLine("发送给开发者时，可同时描述发生时间、操作步骤、预期结果和实际结果。");
                    readme.WriteLine("environment.json 包含程序版本、系统和组件信息。");
                    readme.WriteLine("activity.json 包含转写和纪要任务状态及错误分类。");
                    readme.WriteLine("errors.json 包含程序异常的类型和代码位置，以及历史日志的时间和大小。");
                }
                ct.ThrowIfCancellationRequested();
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }, ct);
    }

    private static string EndpointState(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Missing";
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? "Https" : "Invalid";
    }

    private static string? WebViewVersion()
    {
        try { return CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch (Exception error) when (error is WebView2RuntimeNotFoundException or COMException) { return null; }
    }

    private static object LogInfo(string root, string name)
    {
        try
        {
            var file = new FileInfo(Path.Combine(root, name));
            if (file.Exists) return new { name, bytes = file.Length, lastModifiedUtc = file.LastWriteTimeUtc };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return new { name, available = false };
    }

    private static void WriteJson<T>(ZipArchive zip, string name, T data)
    {
        using var entry = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
        JsonSerializer.Serialize(entry, data, Json);
    }
}
