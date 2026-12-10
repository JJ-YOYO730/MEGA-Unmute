using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using MeetingAudioAgent.App.Presentation;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private WebSurface? _settingsSurface;
    private bool _applyingSettingsEdit;
    private bool _settingsRefreshPending;
    private bool _settingsLeavePromptOpen;
    private bool _calendarWebOpened;
    private bool _calendarWebDirty;
    private bool _calendarWebSaving;
    private string? _settingsConnectionActivity;
    internal WebSurface? SettingsSurface => _settingsSurface;
    internal Func<bool>? ConfirmDiscardSettingsForCheck { get; set; }

    private async Task ShowSettingsWebAsync()
    {
        if (_settingsSurface is null)
        {
            var surface = new WebSurface(SettingsWebHost, System.IO.Path.Combine(_services.Paths.CacheDirectory, "web-ui"), "settings.html", HandleSettingsMessageAsync);
            _settingsSurface = surface;
            SettingsWebHost.IsVisibleChanged += (_, _) => { if (_settingsConnectionActivity is not null) UpdateStatusVisibility(); };
            surface.PageReady += (_, _) =>
            {
                _calendarWebOpened = _calendarWebDirty = false;
                RefreshSettingsWeb();
            };
            surface.Failed += (_, _) => ShowWebPageError(SettingsWebHost, "设置页暂不可用", surface.FailureReason);
            Settings.WebFormChanged += (_, _) => QueueSettingsWebRefresh();
            _services.Calendar.Changed += CalendarSettingsChanged;
            Closed += (_, _) =>
            {
                _services.Calendar.Changed -= CalendarSettingsChanged;
                surface.Dispose();
            };
        }
        SettingsWebHost.Visibility = Visibility.Visible;
        Settings.Visibility = Visibility.Collapsed;
        Settings.RefreshCompanionPreferences();
        await _settingsSurface.StartAsync(_todayWeb?.BrowserEnvironment);
        QueueSettingsWebRefresh();
        RefreshCalendarWebStatuses();
    }

    internal void OpenCalendarSettings()
    {
        Navigate(AppPage.Settings);
        if (Pages.SelectedIndex == (int)AppPage.Settings && App.WebUiEnabled && _settingsSurface is { } surface)
        {
            surface.Push("group", "calendar");
            surface.Focus();
        }
    }

    private void CalendarSettingsChanged(object? sender, EventArgs args) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshCalendarWebStatuses));

    private void RefreshCalendarWebStatuses()
    {
        if (_calendarWebOpened && SettingsWebHost.IsVisible && _settingsSurface is { IsReady: true } surface)
            surface.Push("calendar-status", Settings.ReadCalendarWebStatuses());
    }

    private void QueueSettingsWebRefresh()
    {
        if (_applyingSettingsEdit || _settingsRefreshPending || !SettingsWebHost.IsVisible) return;
        _settingsRefreshPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _settingsRefreshPending = false;
            RefreshSettingsWeb();
        }));
    }

    private void RefreshSettingsWeb()
    {
        if (_settingsSurface is { IsReady: true } && SettingsWebHost.IsVisible)
            _settingsSurface.Push("settings", Settings.ReadWebForm());
        RefreshRecordingSettings();
    }

    private async Task<object?> HandleSettingsMessageAsync(string method, JsonElement args)
    {
        if (!SettingsWebHost.IsVisible) return null;
        if (method == "capture-refresh") { RefreshRecordingSettings(); return null; }
        if (method is "capture-edit" or "capture-action") return await EditRecordingSettingsAsync(method, args);
        if (method.StartsWith("calendar-", StringComparison.Ordinal)) return await HandleCalendarSettingsAsync(method, args);
        if (method == "edit")
        {
            _applyingSettingsEdit = true;
            try { return Settings.ApplyWebEdit(args.GetProperty("name").GetString() ?? "", args.GetProperty("value")); }
            finally { _applyingSettingsEdit = false; }
        }
        if (method == "action")
        {
            var action = args.GetString() ?? "";
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (!SettingsWebHost.IsVisible) return null;
            if (action is "test" or "test-speech")
            {
                if (_settingsConnectionActivity is not null) return null;
                var speech = action == "test-speech";
                _settingsConnectionActivity = speech ? "正在测试语音转写服务连接…" : "正在测试纪要文字服务连接…";
                DismissStatus();
                try
                {
                    var result = await Settings.TestServiceConnectionAsync(speech);
                    if (SettingsWebHost.IsVisible)
                        SetStatus(result.Message, result.Success ? StatusTone.Success : StatusTone.Error);
                    return Settings.ReadWebForm();
                }
                finally { _settingsConnectionActivity = null; UpdateStatusVisibility(); }
            }
            // A modal dialog: running it as busy work would leave "处理中" over the dialog.
            if (action == "hotwords") await Settings.RunWebActionAsync(action);
            else await RunAsync(() => Settings.RunWebActionAsync(action));
            return Settings.ReadWebForm();
        }
        return null;
    }

    private async Task<object?> HandleCalendarSettingsAsync(string method, JsonElement args)
    {
        if (method == "calendar-read")
        {
            _calendarWebOpened = true;
            return Settings.ReadCalendarWebForm();
        }
        if (_services.IsReviewOnly || !_calendarWebOpened) return null;
        if (method == "calendar-draft")
        {
            _calendarWebDirty = args.ValueKind == JsonValueKind.True;
            return null;
        }
        if (method == "calendar-save" && !_calendarWebSaving)
        {
            _calendarWebSaving = true;
            try
            {
                await Settings.SaveCalendarWebAsync(args);
                _calendarWebDirty = false;
                return Settings.ReadCalendarWebForm();
            }
            finally { _calendarWebSaving = false; }
        }
        if (method == "calendar-sync")
        {
            if (_calendarWebDirty || _calendarWebSaving) throw new InvalidOperationException("请先保存日历设置再同步。");
            var result = await _services.Calendar.SyncNowAsync();
            return new { result.AlreadyRunning, status = Settings.ReadCalendarWebStatuses(result.Snapshot) };
        }
        return null;
    }

    private bool CanLeaveSettings(AppPage destination)
    {
        if (!App.WebUiEnabled || Pages.SelectedIndex != (int)AppPage.Settings || destination == AppPage.Settings)
            return true;
        if (_calendarWebSaving) return false;
        if (!Settings.HasUnsavedChanges && !_calendarWebDirty) return true;
        if (_settingsLeavePromptOpen) return false;
        _settingsLeavePromptOpen = true;
        try
        {
            var discard = ConfirmDiscardSettingsForCheck?.Invoke() ?? Views.DangerConfirmationDialog.Confirm(this,
                "未保存的设置", "设置有未保存的更改。放弃更改并离开？", "放弃更改");
            if (discard)
            {
                if (Settings.HasUnsavedChanges) Settings.DiscardChanges();
                if (_calendarWebDirty)
                {
                    _calendarWebDirty = false;
                    _settingsSurface?.Push("calendar-discard", new { });
                }
            }
            return discard;
        }
        finally { _settingsLeavePromptOpen = false; }
    }
}
