namespace MeetingAudioAgent.Core.Calendar;

public enum CalendarProvider { Feishu, DingTalk, WeCom }

public sealed record CalendarAccount(CalendarProvider Provider, string CalendarUrl, string UserName, string Password,
    bool WriteBusy = false);

public sealed record CalendarConfiguration(bool Enabled = false, bool IncludeOriginalTitle = false,
    CalendarAccount[]? Accounts = null)
{
    public bool IsActive => Enabled && Accounts is { Length: > 0 };
}

public sealed record CalendarEvent(CalendarProvider Provider, string Id, string Title, DateTimeOffset Start,
    DateTimeOffset End, bool AllDay = false, string? RecurrenceId = null, bool IsBusy = true);

public sealed record CalendarProviderState(CalendarProvider Provider, DateTimeOffset? LastSuccess,
    string? Error = null, string? WriteError = null, DateTimeOffset? WriteWindowReadAt = null);

public sealed record CalendarBusyCopy(CalendarProvider Source, string SourceId, CalendarProvider Target, string Uid,
    string ResourceUrl, DateTimeOffset Start, DateTimeOffset End, bool AllDay, string Title);

public sealed record CalendarSnapshot(CalendarEvent[] Events, CalendarProviderState[] Providers, CalendarBusyCopy[] Copies)
{
    public static CalendarSnapshot Empty { get; } = new([], [], []);
}
