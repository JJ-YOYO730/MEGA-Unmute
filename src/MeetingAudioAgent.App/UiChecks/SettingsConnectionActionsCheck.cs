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
            TextApiModel = "fixture-text", OutputDirectory = Path.Combine(Path.GetDirectoryName(paths.DataRoot)!, "synthetic-outputs")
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
            var testedRequests = requests;
            const string glossary = "ECU=电控单元,电子控制单元\nASIL\nFTTI";
            async Task<bool> IsAsync(string code) => await surface.EvalAsync(code) == "true";
            async Task EditAsync(string name, string value)
            {
                await surface.EvalAsync($"$('#{name}').value = {JsonSerializer.Serialize(value)}; $('#{name}').dispatchEvent(new Event('input', {{ bubbles: true }}));");
            }
            checks["compatible-defaults"] = await IsAsync("!$('#EnableLongMeetingSplit').checked && !$('#MinutesGlossary').value && !$('#TextBackupModel').value && $('[data-action=use-backup]').disabled && $('#textPausePanel').hidden");
            await EditAsync("MinutesGlossary", glossary);
            await EditAsync("TextBackupModel", "draft-backup");
            await surface.EvalAsync("$('#EnableLongMeetingSplit').click()");
            await UntilAsync(() => IsAsync("!$('[data-action=use-backup]').disabled && $('#EnableLongMeetingSplit').checked"), "enable-backup");
            await surface.EvalAsync("$('[data-action=use-backup]').click()");
            await UntilAsync(() => IsAsync("$('#TextApiModel').value === 'draft-backup' && !$('#TextApiModel').disabled"), "swap-backup");
            checks["manual-backup-draft"] = Settings.TextApiModel == "fixture-text" && !Settings.EnableLongMeetingSplit
                && await IsAsync("$('#TextBackupModel').value === 'fixture-text'");
            // A full form from the swap can still be in flight when the next URL edit is sent.
            // Hold only its JS acknowledgement. The desktop edit itself runs normally.
            var previousScope = window.Settings.ReadWebForm();
            await surface.EvalAsync("""
                (() => {
                    const call = bridge.call;
                    const wait = new Promise(resolve => window.releaseUrlEdit = resolve);
                    bridge.call = (method, args) => {
                        const result = call(method, args);
                        if (method !== 'edit' || args.name !== 'TextApiBaseUrl') return result;
                        bridge.call = call;
                        return result.then(async flags => { await wait; window.urlEditReleased = true; return flags; });
                    };
                    bridge.on('scope-test', id => window.scopeMarker = id);
                    bridge.on('scope-state', state => window.previousScope = state);
                })()
                """);
            await EditAsync("TextApiBaseUrl", "https://other-fixture.invalid/v1");
            async Task ReplayPreviousScopeAsync(int marker)
            {
                surface.Push("settings", previousScope);
                surface.Push("scope-test", marker);
                await UntilAsync(() => IsAsync($"window.scopeMarker === {marker}"), "scope-replay");
            }
            await ReplayPreviousScopeAsync(1);
            checks["provider-cleared-during-refresh"] = await IsAsync("""
                $('#TextApiBaseUrl').value === 'https://other-fixture.invalid/v1' &&
                !$('#TextBackupModel').value && $('[data-action=use-backup]').disabled
                """);
            await surface.EvalAsync("window.releaseUrlEdit()");
            await UntilAsync(() => IsAsync("window.urlEditReleased && !$('[data-action=cancel]').disabled && $('[data-action=use-backup]').disabled"), "changed-scope");
            checks["different-provider-clears-backup"] = window.Settings.TextBackupModel.Text.Length == 0 &&
                await IsAsync("!$('#TextBackupModel').value");
            await EditAsync("TextBackupModel", "replacement-backup");
            await UntilAsync(() => IsAsync("!$('[data-action=use-backup]').disabled"), "replacement-ready");
            surface.Push("scope-state", previousScope);
            await ReplayPreviousScopeAsync(2);
            checks["retired-provider-cannot-replace-new-draft"] = window.Settings.TextBackupModel.Text == "replacement-backup" &&
                await IsAsync("$('#TextApiBaseUrl').value === 'https://other-fixture.invalid/v1' && $('#TextBackupModel').value === 'replacement-backup'");
            await EditAsync("TextApiBaseUrl", "https://other-fixture.invalid/v1");
            checks["unchanged-provider-preserves-backup"] = window.Settings.TextBackupModel.Text == "replacement-backup" &&
                await IsAsync("$('#TextBackupModel').value === 'replacement-backup'");
            // A delayed action reply goes through the same form reader. It must restore
            // the enabled controls without replacing the current draft.
            await surface.EvalAsync("""
                (() => {
                    const call = bridge.call;
                    bridge.call = (method, args) => {
                        if (method !== 'action' || args !== 'cancel') return call(method, args);
                        bridge.call = call;
                        window.previousActionSent = !!window.previousScope;
                        return Promise.resolve(window.previousScope);
                    };
                    $('[data-action=cancel]').click();
                })()
                """);
            await UntilAsync(() => IsAsync("window.previousActionSent && !$('[data-action=cancel]').disabled"), "stale-action-finished");
            checks["stale-action-reenables-settings"] = await IsAsync("""
                !$('#TextApiBaseUrl').disabled && $('#TextApiBaseUrl').value === 'https://other-fixture.invalid/v1' &&
                !$('#TextBackupModel').disabled && $('#TextBackupModel').value === 'replacement-backup'
                """);
            await surface.EvalAsync("$('[data-action=cancel]').click()");
            await UntilAsync(() => IsAsync("$('#TextApiModel').value === 'fixture-text' && !$('#MinutesGlossary').value && !$('#TextApiModel').disabled"), "discard-draft");
            checks["discard-restores-all"] = await IsAsync("!$('#EnableLongMeetingSplit').checked && $('#TextApiBaseUrl').value === 'https://text-fixture.invalid/v1'");
            await EditAsync("TextBackupModel", "fixture-text");
            await UntilAsync(() => IsAsync("!$('#saveBar').hidden && !$('[data-action=save]').disabled"), "duplicate-model");
            await surface.EvalAsync("$('[data-action=save]').click()");
            await UntilAsync(() => IsAsync("$('#TextBackupModel').getAttribute('aria-invalid') === 'true' && !$('#TextBackupModel').disabled"), "backup-validation");
            checks["reject-same-id"] = Settings.TextBackupModel is null;
            await EditAsync("TextBackupModel", "fixture-backup");
            await EditAsync("MinutesGlossary", glossary);
            await surface.EvalAsync("$('#EnableLongMeetingSplit').click(); $('[data-action=save]').click()");
            await UntilAsync(() => IsAsync("$('#saveBar').hidden && !$('#TextApiModel').disabled"), "save-new-fields", 30);
            var persisted = window.ViewModel.SettingsService.Load();
            checks["persist-multiline"] = persisted.MinutesGlossary == glossary && persisted.EnableLongMeetingSplit;
            checks["persist-backup-without-switch"] = persisted.TextBackupModel == "fixture-backup" && persisted.TextApiModel == "fixture-text";
            var service = window.ViewModel.SettingsService;
            var state = TextServiceHistory.For(service);
            var scope = TextServiceHistory.SavedScope(service, Settings.TextApiBaseUrl)!;
            state.Pause(scope, new(DateTimeOffset.UtcNow, 402, true, ""));
            window.Settings.LoadValues();
            await UntilAsync(() => IsAsync("!$('#textPausePanel').hidden && !$('[data-action=resume-text]').disabled"), "scoped-paused");
            checks["pause-explained"] = window.Settings.TextPausePanel.Visibility == System.Windows.Visibility.Visible
                && await IsAsync("$('#textPauseStatus').textContent.includes('手动重试')");
            await surface.EvalAsync("$('#panels').scrollTop = 0");
            await Task.Delay(180);
            await surface.CaptureAsync(Path.Combine(folder, "settings-preview.png"));
            await surface.EvalAsync("$('#MinutesGlossary').scrollIntoView({block:'center',behavior:'instant'})");
            await Task.Delay(180);
            await surface.CaptureAsync(Path.Combine(folder, "glossary-preview.png"));
            await surface.EvalAsync("$('[data-action=resume-text]').click()");
            await UntilAsync(() => IsAsync("$('#textPausePanel').hidden && !$('#TextApiModel').disabled"), "resume-without-send");
            checks["resume-preserves-settings"] = !window.Settings.TextRequestsPaused
                && state.Paused(scope) is null && window.Settings.TextApiModel.Text == "fixture-text";
            checks["no-billable-probe"] = requests == testedRequests;
        }
        catch (Exception error)
        {
            checks[error.Message] = false;
            var panel = window.StatusPanel;
            var connected = System.Windows.PresentationSource.FromVisual(panel) is not null;
            failure = new { requests, window.StatusPopup.IsOpen, PanelWidth = panel.ActualWidth,
                Center = connected ? panel.PointToScreen(new Point(panel.ActualWidth / 2, 0)).X : (double?)null,
                PageCenter = window.Pages.PointToScreen(new Point(window.Pages.ActualWidth / 2, 0)).X,
                Status = window.Status.Text, FormNotice = window.Settings.Notice.Text, SurfaceError = window.SettingsSurface?.FailureReason };
        }
        finally { response.TrySetCanceled(); }
        var passed = checks.Count == 22 && checks.Values.All(value => value);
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
