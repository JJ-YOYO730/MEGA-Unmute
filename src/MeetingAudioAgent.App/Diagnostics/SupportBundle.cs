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
        var capturedAtUtc = DateTimeOffset.UtcNow;
        var environment = new
        {
            schemaVersion = 2,
            generatedAt = capturedAtUtc,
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
            intake = new
            {
                settings.AutoProcessNewRecordings, settings.ScanIntervalSeconds, settings.CompletionPolicy,
                settings.StableSeconds, settings.RecordingMinimumSeconds, settings.RecordingSpeechMinimumSeconds,
                settings.RawAudioRetentionDays, ffmpegOverrideConfigured = !string.IsNullOrWhiteSpace(settings.FfmpegPath)
            },
            speech = new
            {
                endpoint = EndpointState(settings.ApiBaseUrl), credentialPresent = services.SettingsService.HasApiKey,
                settings.AsrInFlightLimit, settings.RequestTimeoutSeconds, settings.MaxRateLimitRetries, settings.RetryBaseSeconds,
                modelConfigured = !string.IsNullOrWhiteSpace(settings.Model)
            },
            minutes = new
            {
                endpoint = EndpointState(settings.TextApiBaseUrl), credentialPresent = File.Exists(paths.TextCredentialPath),
                settings.AutoGenerateMinutes, settings.TextConcurrency, settings.TextRequestTimeoutSeconds,
                settings.TextMaxRateLimitRetries, settings.TextInputCharacterLimit, settings.TextOutputTokenLimit,
                modelConfigured = !string.IsNullOrWhiteSpace(settings.TextApiModel)
            },
            voice = new
            {
                settings.KeepOnlySelfOnMicrophone, modelOverrideConfigured = !string.IsNullOrWhiteSpace(settings.ModelPath)
            },
            startup = StartupTimeline.Marks.Select(mark => new { name = mark.Name, elapsedMs = mark.Ms }).ToArray()
        };
        return Task.Run(() =>
        {
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var ids = new SupportExportIds();
                var activity = JsonSerializer.SerializeToElement(SupportActivity.Capture(paths, ids, capturedAtUtc, ct), Json);
                var (events, eventCoverage) = SupportEvents.Read(paths.DataRoot, ct);
                var (logObservations, logObservationCoverage) = SupportLogEvidence.Read(paths.DataRoot, paths.CacheDirectory, ct);
                ct.ThrowIfCancellationRequested();
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
                {
                    WriteJson(zip, "environment.json", environment);
                    WriteJson(zip, "activity.json", activity);
                    WriteJson(zip, "errors.json", new
                    {
                        events, eventCoverage, logObservations, logObservationCoverage
                    });
                    // ZipArchive in Create mode allows only one open entry at a time.
                    var report = new System.Text.StringBuilder();
                    using (var summary = new StringWriter(report))
                    using (var timeline = new StreamWriter(zip.CreateEntry("timeline.jsonl", CompressionLevel.Fastest).Open()))
                        SupportReport.Write(summary, timeline, capturedAtUtc, activity, events, logObservations, ct);
                    using (var summary = new StreamWriter(zip.CreateEntry("summary.md", CompressionLevel.Fastest).Open()))
                        summary.Write(report);

                    using var readme = new StreamWriter(zip.CreateEntry("README.txt").Open());
                    readme.WriteLine("Unmute 问题日志");
                    readme.WriteLine("发送给开发者时，可同时描述发生时间、操作步骤、预期结果和实际结果。");
                    readme.WriteLine("summary.md 是排查入口。timeline.jsonl 按 UTC 时间排列已记录的事件。");
                    readme.WriteLine("environment.json 包含版本、系统和与诊断有关的配置状态。");
                    readme.WriteLine("activity.json 包含录音、转写、纪要、归档和请求的脱敏诊断证据。");
                    readme.WriteLine("errors.json 包含程序异常类型、代码位置和从已有日志提取的固定类别。");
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

    private static void WriteJson<T>(ZipArchive zip, string name, T data)
    {
        using var entry = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
        JsonSerializer.Serialize(entry, data, Json);
    }
}
