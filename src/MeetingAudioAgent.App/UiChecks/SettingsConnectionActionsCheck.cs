using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using Point = System.Windows.Point;
using System.Windows.Controls;
using System.Windows.Media;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.App;

internal sealed class SettingsConnectionActionsCheck : IAsrClient, ITextCompletionClient
{
    internal AppSettings Settings { get; }
    private TaskCompletionSource<int> response = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int requests;

    internal SettingsConnectionActionsCheck(AppPaths paths)
    {
        if (File.Exists(paths.CredentialPath) || File.Exists(paths.TextCredentialPath))
            throw new InvalidOperationException("连接测试需要独立的空白测试资料目录。");
        Settings = new AppSettings
        {
            ApiBaseUrl = "https://asr-fixture.invalid", TextApiBaseUrl = "https://text-fixture.invalid/v1",
            TextApiModel = "fixture-text", OutputDirectory = Path.Combine(paths.DataRoot, "outputs")
        };
        var service = new SettingsService(paths);
        service.SaveApiKey("synthetic-asr-key");
        service.SaveTextApiKey("synthetic-text-key", Settings.TextApiBaseUrl);
    }

    public async Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default)
    {
        requests++;
        return (await response.Task.WaitAsync(ct)) switch
        {
            200 => new(200, """{"output":{"choices":[{"message":{"content":[{"text":"ok"}]}}]}}"""),
            400 => new(400, """{"code":"CLIENT_ERROR","message":"ASR_RESPONSE_HAVE_NO_WORDS"}"""),
            var status => new(status, "{}")
        };
    }

    public Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
        CancellationToken ct = default) => throw new NotSupportedException();

    public async Task<TextConnectionResult> TestConnectionAsync(TextApiConfiguration configuration, string? unsavedApiKey = null,
        CancellationToken ct = default)
    {
        requests++;
        if (await response.Task.WaitAsync(ct) != 200) throw new HttpRequestException("synthetic transport failure");
        return new(true, "模型已返回测试文字。" + string.Concat(Enumerable.Repeat("这是用于验证自动换行和居中位置的测试响应。", 5)));
    }

    internal async Task<bool> RunAsync(MainWindow window, string folder)
    {
        var checks = new Dictionary<string, bool>();
        object? failure = null;
        try
        {
            window.Navigate(AppPage.Settings);
            await UntilAsync(() => Task.FromResult(window.SettingsSurface?.IsReady == true), "settings-ready", 50);
            var surface = window.SettingsSurface!;
            foreach (var speech in new[] { true, false })
            {
                var group = speech ? "speech" : "minutes";
                var action = speech ? "test-speech" : "test";
                await surface.EvalAsync($"$('[data-group={group}]').click()");
                foreach (var code in speech ? new[] { 200, 400, 429 } : new[] { 200, 503 })
                {
                    var success = code is 200 or 400;
                    response = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    var startCount = requests;
                    var button = $"$('[data-action={action}]')";
                    await UntilAsync(async () => await surface.EvalAsync($"!{button}.disabled") == "true", group + "-enabled");
                    await surface.EvalAsync($"{button}.click(); {button}.click()");
                    await UntilAsync(() => Task.FromResult(requests == startCount + 1 && VisibleCentered(window, window.BusyLabel)),
                        group + "-busy-position");
                    checks[group + "-busy"] = window.BusyLabel.Text.Contains(speech ? "语音转写" : "纪要文字") &&
                        await surface.EvalAsync($"{button}.disabled && $('#{action}-status').textContent.includes('正在测试')") == "true";
                    response.SetResult(code);
                    var expected = success ? "连接成功" : "连接失败";
                    var tone = success ? "ok" : "error";
                    await UntilAsync(async () => VisibleCentered(window, window.Status) && window.Status.Text.Contains(expected) &&
                        await surface.EvalAsync($"!{button}.disabled && $('#{action}-status').dataset.tone === '{tone}'") == "true",
                        group + "-" + expected);
                    var text = JsonSerializer.Serialize(window.Status.Text);
                    var matchingResult = await surface.EvalAsync($"$('#{action}-status').textContent === {text}") == "true";
                    checks[$"{group}-{code}"] = matchingResult
                        && (code != 429 || window.Status.Text.Contains("429"))
                        && (code != 400 || window.Status.Text.Contains("未识别到人声"))
                        && (speech || !success || window.Status.ActualHeight > 2 * window.Status.FontSize)
                        && requests == startCount + 1;
                }
            }
            await UntilAsync(() => Task.FromResult(!window.StatusPopup.IsOpen), "result-dismissed");
            window.SetStatus("  ");
            checks["empty-popup-suppressed"] = !window.StatusPopup.IsOpen;
        }
        catch (Exception error)
        {
            checks[error.Message] = false;
            var panel = window.StatusPanel;
            var connected = System.Windows.PresentationSource.FromVisual(panel) is not null;
            failure = new { requests, window.StatusPopup.IsOpen, PanelWidth = panel.ActualWidth,
                Center = connected ? panel.PointToScreen(new Point(panel.ActualWidth / 2, 0)).X : (double?)null,
                PageCenter = window.Pages.PointToScreen(new Point(window.Pages.ActualWidth / 2, 0)).X,
                Status = window.Status.Text, SurfaceError = window.SettingsSurface?.FailureReason };
        }
        finally { response.TrySetCanceled(); }
        var passed = checks.Count == 8 && checks.Values.All(value => value);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "settings-connection-check.json"), JsonSerializer.Serialize(new { passed, checks, failure }));
        return passed;
    }

    private static bool VisibleCentered(MainWindow window, TextBlock text)
    {
        if (!window.StatusPopup.IsOpen || !text.IsVisible || string.IsNullOrWhiteSpace(text.Text)
            || text.ActualWidth < 10 || text.ActualHeight < text.FontSize) return false;
        var panel = window.StatusPanel;
        var center = panel.PointToScreen(new Point(panel.ActualWidth / 2, 0));
        var target = window.Pages.PointToScreen(new Point(window.Pages.ActualWidth / 2, 0));
        return Math.Abs(center.X - target.X) <= 3 * VisualTreeHelper.GetDpi(panel).DpiScaleX
            && text.ActualWidth <= panel.ActualWidth && text.ActualHeight <= panel.ActualHeight;
    }

    private static async Task UntilAsync(Func<Task<bool>> predicate, string name, int seconds = 12)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            if (await predicate()) return;
            await Task.Delay(40);
        }
        throw new TimeoutException(name);
    }
}
