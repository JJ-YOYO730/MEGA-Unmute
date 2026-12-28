using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.App;

internal static class SettingsActionsCheck
{
    internal static async Task<bool> RunAsync(MainWindow window, AppServices services, string folder)
    {
        var checks = new Dictionary<string, bool>();
        var service = window.ViewModel.SettingsService;
        var saved = service.Load();
        var original = saved.RecordingMinimumSeconds;
        var changed = original == 1 ? 2 : 1;
        try
        {
            window.Navigate(AppPage.Settings);
            await WaitAsync(() => Task.FromResult(window.SettingsSurface is { IsReady: true }), "settings-ready");
            var surface = window.SettingsSurface!;
            await WaitAsync(async () => await surface.EvalAsync($"""
                Array.from(document.querySelectorAll('#groups [data-group]')).map(item => item.dataset.group).join(',') ===
                    'recording,speech,minutes,calendar,assistant,about' &&
                !document.querySelector('#RecordingMinimumSeconds').disabled &&
                document.querySelector('#saveBar').hidden &&
                Number(document.querySelector('#RecordingMinimumSeconds').value) === {original}
                """) == "true", "form-ready");
            checks["groups-and-initial-state"] = true;

            await SetThresholdAsync(surface, changed);
            await WaitAsync(() => DraftVisibleAsync(surface), "draft-visible");
            checks["edit-stays-in-draft"] = window.Settings.HasUnsavedChanges && service.Load().RecordingMinimumSeconds == original;
            checks["save-bar-counts-fields"] = await surface.EvalAsync("$('#draftCount').textContent === '1 项修改未保存'") == "true";
            await surface.EvalAsync("$('[data-remove-folder]')?.click()");
            await WaitAsync(async () => await surface.EvalAsync("$('#draftCount').textContent === '2 项修改未保存'") == "true", "folder-draft-count");
            checks["remove-folder-stays-in-draft"] = service.Load().InputDirectories.SequenceEqual(saved.InputDirectories) &&
                await surface.EvalAsync($"$$('#folderList li').length === {saved.InputDirectories.Count - 1}") == "true";
            await ClickAsync(surface, "cancel");
            await WaitAsync(async () => !await DraftVisibleAsync(surface), "cancel-complete");
            checks["cancel-restores-value"] = service.Load().RecordingMinimumSeconds == original &&
                await surface.EvalAsync($"Number($('#RecordingMinimumSeconds').value) === {original} && $$('#folderList li').length === {saved.InputDirectories.Count}") == "true";

            await SetThresholdAsync(surface, changed);
            await WaitAsync(() => DraftVisibleAsync(surface), "save-draft-visible");
            await ClickAsync(surface, "save");
            await WaitAsync(async () => !await DraftVisibleAsync(surface), "save-complete");
            checks["save-persists-value"] = service.Load().RecordingMinimumSeconds == changed;

            await SetThresholdAsync(surface, original);
            await WaitAsync(() => DraftVisibleAsync(surface), "leave-draft-visible");
            var prompts = 0;
            window.ConfirmDiscardSettingsForCheck = () => { prompts++; return false; };
            window.Navigate(AppPage.Today);
            checks["navigation-can-stay"] = prompts == 1 && window.NavSettings.IsChecked == true && window.Settings.HasUnsavedChanges;
            window.ConfirmDiscardSettingsForCheck = () => { prompts++; return true; };
            window.Navigate(AppPage.Today);
            checks["navigation-can-discard"] = prompts == 2 && window.NavToday.IsChecked == true &&
                !window.Settings.HasUnsavedChanges && service.Load().RecordingMinimumSeconds == changed;

            window.Navigate(AppPage.Settings);
            await WaitAsync(async () => !await DraftVisibleAsync(surface) &&
                await surface.EvalAsync($"Number(document.querySelector('#RecordingMinimumSeconds').value) === {changed}") == "true", "reopen-saved-value");
            checks["reopen-shows-saved-value"] = true;
            await SetThresholdAsync(surface, original);
            await WaitAsync(() => DraftVisibleAsync(surface), "restore-fixture-draft");
            await ClickAsync(surface, "save");
            await WaitAsync(async () => !await DraftVisibleAsync(surface), "restore-fixture");
            checks["fixture-restored"] = service.Load().RecordingMinimumSeconds == original;
            await surface.EvalAsync("$('[data-group=assistant]').click()");
            const string weekday = "$('#CompanionWeekdaysOnly')";
            var initial = (await services.FollowUps.ReadStoredCenterAsync()).Settings;
            var checkedValue = initial.WeekdaysOnly ? "true" : "false";
            await WaitAsync(async () => await surface.EvalAsync($"!{weekday}.disabled && {weekday}.checked === {checkedValue}") == "true", "weekday-ready");
            checks["weekday-switch-style"] = await surface.EvalAsync($"{weekday}.getAttribute('role') === 'switch' && getComputedStyle({weekday}).borderRadius === '12px'") == "true";
            await UiTourRunner.ResizeForTourAsync(window, 96, 1366, 768);
            await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, "settings-toggles.png"));
            await surface.EvalAsync($"{weekday}.click()");
            await WaitAsync(() => DraftVisibleAsync(surface), "weekday-draft");
            var unchanged = (await services.FollowUps.ReadStoredCenterAsync()).Settings == initial;
            await ClickAsync(surface, "cancel");
            await WaitAsync(async () => !await DraftVisibleAsync(surface), "weekday-cancel");
            checks["weekday-draft-and-cancel"] = unchanged && await surface.EvalAsync($"{weekday}.checked === {checkedValue}") == "true";
            await surface.EvalAsync($"{weekday}.click()");
            await WaitAsync(() => DraftVisibleAsync(surface), "weekday-save-draft");
            await ClickAsync(surface, "save");
            await WaitAsync(async () => !await DraftVisibleAsync(surface), "weekday-save");
            var expected = initial with { WeekdaysOnly = !initial.WeekdaysOnly };
            await WaitAsync(async () => (await services.FollowUps.ReadStoredCenterAsync()).Settings == expected, "weekday-persists-profile");
            checks["weekday-persists-profile"] = await surface.EvalAsync($"{weekday}.checked !== {checkedValue}") == "true";
            await services.FollowUps.SaveSettingsAsync(initial);
            window.Settings.RefreshCompanionPreferences(discardChanges: true);
            await surface.EvalAsync("$('[data-group=about]').click()");
            await WaitAsync(async () => await surface.EvalAsync("""
                !$('#group-about').hidden && $('.settings-about img').width === 96 && !!$('#version').textContent &&
                !!$('#dataDirectory').textContent && !$('[data-action=open-data]').disabled
                """) == "true", "about-exposes-version-and-directory");
            checks["about-exposes-version-and-directory"] = true;
            var buildRevision = typeof(App).Assembly.GetName().Version?.Revision ?? 0;
            checks["issue-export-under-collapsed-about-advanced"] = !window.Settings.AboutAdvanced.IsExpanded &&
                (buildRevision == 0 || window.Settings.ProductVersion.Text.EndsWith($".{buildRevision}", StringComparison.Ordinal)) &&
                await surface.EvalAsync("""
                    (() => {
                      const action = $('[data-action=export-issue-log]'), details = action.closest('details');
                      if (details.open || details.firstElementChild.textContent !== '高级选项') return false;
                      details.firstElementChild.click();
                      return details.open && action.getClientRects().length > 0 && !action.disabled &&
                        action.textContent === '导出问题日志…' && $('#issueExportStatus').getAttribute('role') === 'status';
                    })()
                    """) == "true";
            await surface.EvalAsync("$('[data-action=database-check]').click()");
            await WaitAsync(async () => await surface.EvalAsync("""
                $('#databaseStatus').textContent.includes('检查通过') && !$('#databaseStatus').dataset.tone &&
                !document.querySelector('[data-action=database-backup]').disabled
                """) == "true", "database-check-local");
            checks["database-check-local"] = true;
            await surface.EvalAsync("$('[data-action=database-backup]').click()");
            await WaitAsync(async () => await surface.EvalAsync("""
                $('#databaseStatus').textContent.includes('备份已通过检查') &&
                !document.querySelector('[data-action=database-restore]').disabled
                """) == "true", "database-backup-local");
            checks["database-backup-local"] = Directory.EnumerateDirectories(
                MeetingAudioAgent.Core.Storage.DatabaseMaintenance.BackupRoot(services.Paths), "Unmute-*")
                .Any(directory => File.Exists(Path.Combine(directory, "unmute-databases.json")));
            using var transport = new CatalogFixture();
            using var http = new HttpClient(transport);
            window.Settings.ModelCatalogForCheck = new ApiModelCatalog(services.Settings, service, http);
            checks["speech-model-catalog-and-draft"] = await CheckModelCatalogAsync(window, surface, transport, speech: true);
            checks["minutes-model-catalog-and-draft"] = await CheckModelCatalogAsync(window, surface, transport, speech: false);
        }
        catch (TimeoutException error)
        {
            checks[error.Message] = false;
        }
        finally
        {
            window.Settings.ModelCatalogForCheck = null;
            window.ConfirmDiscardSettingsForCheck = null;
            if (window.Settings.HasUnsavedChanges) window.Settings.DiscardChanges();
        }
        Directory.CreateDirectory(folder);
        var passed = checks.Count == 19 && checks.Values.All(value => value);
        await File.WriteAllTextAsync(Path.Combine(folder, "ui-actions-settings.json"),
            JsonSerializer.Serialize(new { passed, checks }, new JsonSerializerOptions { WriteIndented = true }));
        return passed;
    }

    private static async Task<bool> CheckModelCatalogAsync(MainWindow window, WebSurface surface, CatalogFixture fixture, bool speech)
    {
        var group = speech ? "speech" : "minutes";
        var urlField = speech ? "ApiBaseUrl" : "TextApiBaseUrl";
        var keyField = speech ? "ApiKey" : "TextApiKey";
        var modelField = speech ? "AsrModel" : "TextApiModel";
        var service = window.ViewModel.SettingsService;
        string ReadSavedModel() => speech ? service.Load().Model : service.Load().TextApiModel;
        string ReadDraftModel() => speech ? window.Settings.AsrModel.Text : window.Settings.TextApiModel.Text;
        var savedModel = ReadSavedModel();
        var action = speech ? "list-speech-models" : "list-text-models";
        var origin = $"https://{group}-catalog-fixture.invalid";
        var key = $"{group}-fixture-key";
        var chosen = $"{group}-fixture-beta";

        await surface.EvalAsync($"$('[data-group={group}]').click()");
        await SetFormTextAsync(surface, urlField, speech ? origin : origin + "/v1");
        await SetFormTextAsync(surface, keyField, key);
        await SetFormTextAsync(surface, modelField, "manual-before-fetch");
        await WaitAsync(() => Task.FromResult(ReadDraftModel() == "manual-before-fetch"), action + "-draft");
        await ClickAsync(surface, action);
        await WaitAsync(async () => await surface.EvalAsync($"""
            !$('#{modelField}Options').disabled &&
            Array.from($('#{modelField}Options').options).some(option => option.value === '{chosen}')
            """) == "true", action + "-results");
        var fetchedWithoutChangingModel = ReadDraftModel() == "manual-before-fetch" && ReadSavedModel() == savedModel
            && fixture.Requests.Contains((origin, speech ? "/api/v1/models" : "/v1/models", key));

        await surface.EvalAsync($$"""
            (() => {
                const picker = $('#{{modelField}}Options');
                picker.value = '{{chosen}}';
                picker.dispatchEvent(new Event('change', { bubbles: true }));
            })()
            """);
        await WaitAsync(async () => ReadDraftModel() == chosen &&
            await surface.EvalAsync($"$('#{modelField}Options').value === '{chosen}'") == "true", action + "-selection");
        await SetFormTextAsync(surface, urlField, origin + "/changed");
        await WaitAsync(async () => await surface.EvalAsync($"""
            !Array.from($('#{modelField}Options').options).some(option => option.value === '{chosen}')
            """) == "true", action + "-clear-stale-options");
        await SetFormTextAsync(surface, modelField, "manual-after-selection");
        await WaitAsync(() => Task.FromResult(ReadDraftModel() == "manual-after-selection"), action + "-manual");
        var entriesStayedInDraft = ReadSavedModel() == savedModel && window.Settings.HasUnsavedChanges;
        await ClickAsync(surface, "cancel");
        await WaitAsync(async () => !await DraftVisibleAsync(surface), action + "-discard");
        return fetchedWithoutChangingModel && entriesStayedInDraft && ReadDraftModel() == savedModel && ReadSavedModel() == savedModel;
    }

    private static Task<string> SetFormTextAsync(WebSurface surface, string field, string value) =>
        surface.EvalAsync($$"""
            (() => {
                const input = document.getElementById({{JsonSerializer.Serialize(field)}});
                input.value = {{JsonSerializer.Serialize(value)}};
                input.dispatchEvent(new Event('input', { bubbles: true }));
            })()
            """);

    private sealed class CatalogFixture : HttpMessageHandler
    {
        public List<(string Origin, string Path, string? Key)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add((uri.GetLeftPart(UriPartial.Authority), uri.AbsolutePath, request.Headers.Authorization?.Parameter));
            var group = uri.Host.StartsWith("speech-", StringComparison.Ordinal) ? "speech" : "minutes";
            var payload = JsonSerializer.Serialize(new { data = new[] { new { id = group + "-fixture-alpha" }, new { id = group + "-fixture-beta" } } });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
        }
    }

    private static async Task SetThresholdAsync(WebSurface surface, int value)
    {
        await WaitAsync(async () => await surface.EvalAsync("!document.querySelector('#RecordingMinimumSeconds').disabled") == "true",
            "threshold-editable");
        await surface.EvalAsync($$"""
        (() => {
            const input = document.querySelector('#RecordingMinimumSeconds');
            input.value = '{{value}}';
            input.dispatchEvent(new Event('input', { bubbles: true }));
        })()
        """);
    }

    private static Task<string> ClickAsync(WebSurface surface, string action) =>
        surface.EvalAsync($"document.querySelector('[data-action={action}]').click()");

    private static async Task<bool> DraftVisibleAsync(WebSurface surface) =>
        await surface.EvalAsync("!document.querySelector('#saveBar').hidden") == "true";

    private static async Task WaitAsync(Func<Task<bool>> predicate, string name)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(12))
        {
            if (await predicate()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException(name);
    }
}
