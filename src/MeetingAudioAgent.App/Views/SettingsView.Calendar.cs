using System.Text.Json;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Calendar;

namespace MeetingAudioAgent.App.Views;

public partial class SettingsView
{
    private sealed record CalendarWebDraft(bool Enabled, bool IncludeOriginalTitle, CalendarAccountDraft[]? Accounts);
    private sealed record CalendarAccountDraft(string? Provider, string? CalendarUrl, string? UserName, string? Password, bool WriteBusy);

    internal object ReadCalendarWebForm()
    {
        // Offline reviews never read calendar credentials or cached meetings.
        var configuration = _services.IsReviewOnly ? new CalendarConfiguration() : _services.Calendar.LoadConfiguration();
        return new
        {
            editable = !_services.IsReviewOnly,
            configuration.Enabled,
            configuration.IncludeOriginalTitle,
            accounts = (configuration.Accounts ?? []).Select(account => new
            {
                provider = account.Provider.ToString(),
                account.CalendarUrl,
                account.UserName,
                hasPassword = !string.IsNullOrEmpty(account.Password),
                account.WriteBusy
            }).ToArray(),
            syncStatus = ReadCalendarWebStatuses()
        };
    }

    internal object ReadCalendarWebStatuses(CalendarSnapshot? snapshot = null) => new
    {
        backgroundError = _services.IsReviewOnly ? null : _services.Calendar.BackgroundError,
        providers = (_services.IsReviewOnly ? CalendarSnapshot.Empty : snapshot ?? _services.Calendar.LoadSnapshot()).Providers.Select(state => new
        {
            provider = state.Provider.ToString(),
            lastSuccess = state.LastSuccess?.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            writeWindowReadAt = state.WriteWindowReadAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            state.Error,
            state.WriteError
        }).ToArray()
    };

    internal async Task SaveCalendarWebAsync(JsonElement arguments)
    {
        if (_services.IsReviewOnly) return;
        var draft = arguments.Deserialize<CalendarWebDraft>(WebSurface.Json)
            ?? throw new ArgumentException("无法读取日历设置，请重新打开设置后再试。");
        var accounts = new List<CalendarAccount>();
        foreach (var input in draft.Accounts ?? [])
        {
            if (!Enum.TryParse<CalendarProvider>(input.Provider, out var provider) || !Enum.IsDefined(provider))
                throw new ArgumentException("日历平台无效。");
            accounts.Add(new(provider, input.CalendarUrl ?? "", input.UserName ?? "", input.Password ?? "", input.WriteBusy));
        }
        await _services.Calendar.SaveConfigurationAsync(new(draft.Enabled, draft.IncludeOriginalTitle, accounts.ToArray()));
    }
}
