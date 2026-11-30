using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MeetingAudioAgent.Core.Calendar;

namespace MeetingAudioAgent.App.Presentation;

internal sealed record CalendarAgendaRow(string Key, string Title, string Provider, string Start, string? End,
    CalendarAgendaCopyRow[] Targets);

internal sealed record CalendarAgendaCopyRow(string Provider, string Status);

internal sealed record CalendarAgenda(CalendarAgendaRow[] Rows, string? Notice);

internal static class CalendarOverview
{
    private static readonly CalendarProvider[] WriteTargets = [CalendarProvider.DingTalk, CalendarProvider.WeCom];

    internal static CalendarAgenda? Read(CalendarIntegration calendar, DateOnly day, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (!calendar.IsOverviewEnabled) return null;
        try
        {
            var agenda = Build(calendar.LoadSnapshot(), day, zone, calendar.IsBusyWriteEnabled, now);
            return calendar.IsOverviewEnabled ? agenda : null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return calendar.IsOverviewEnabled ? new([], "暂时无法读取日程。") : null;
        }
    }

    internal static CalendarAgenda Build(CalendarSnapshot snapshot, DateOnly day, TimeZoneInfo zone,
        Func<CalendarProvider, bool> writeEnabled, DateTimeOffset now)
    {
        if (snapshot.Events.Length == 0 && snapshot.Providers.Length == 0) return new([], "尚未完成首次同步。");
        var states = snapshot.Providers.ToLookup(state => state.Provider);
        var copies = snapshot.Copies.ToLookup(copy => (copy.Source, copy.SourceId));
        var originals = snapshot.Events.ToLookup(item => (item.Provider, item.Start, item.End, item.AllDay));
        var rows = snapshot.Events
            .Select(item => (Item: item, Dates: LocalDates(item, zone)))
            .Where(item => item.Dates.First <= day && item.Dates.Last >= day)
            .OrderByDescending(item => item.Item.AllDay)
            .ThenBy(item => item.Dates.Start)
            .ThenBy(item => item.Item.Title, StringComparer.CurrentCulture)
            .Select(item =>
            {
                var source = item.Item;
                var dates = item.Dates;
                var sourceId = CalendarSyncEngine.GetSourceId(source);
                var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{source.Provider}:{sourceId}")));
                var start = source.AllDay ? "全天" : dates.First == day ? Time(dates.Start) : "00:00";
                var end = source.AllDay || source.End <= source.Start ? null :
                    DateOnly.FromDateTime(dates.End) > day ? "24:00" : Time(dates.End);
                var eventCopies = copies[(source.Provider, sourceId)];
                var inWriteWindow = CalendarSyncEngine.IsInBusyWindow(source, now);
                var sourceIsStale = IsStale(states[source.Provider].FirstOrDefault(), inWriteWindow);
                var targets = WriteTargets
                    .Where(target => target != source.Provider)
                    .Select(target =>
                    {
                        var state = states[target].FirstOrDefault();
                        var hasOriginal = !IsStale(state, inWriteWindow) && originals[(target, source.Start, source.End, source.AllDay)]
                            .Any(existing => CalendarSyncEngine.IsSameOriginal(existing, source));
                        return BuildCopy(source, target, eventCopies.FirstOrDefault(copy => copy.Target == target),
                            writeEnabled(target), sourceIsStale, state, inWriteWindow, hasOriginal);
                    })
                    .OfType<CalendarAgendaCopyRow>()
                    .ToArray();
                return new CalendarAgendaRow(key, source.Title, ProviderName(source.Provider), start, end, targets);
            })
            .DistinctBy(row => row.Key)
            .ToArray();

        var failed = snapshot.Providers.Where(state => state.Error is not null).ToArray();
        var notice = failed switch
        {
            [] => null,
            [{ Provider: CalendarProvider.WeCom }] when snapshot.Events.Any(item => item.Provider == CalendarProvider.WeCom)
                => "企业微信部分日程暂时不可读，仍可查看已读取的日程。",
            _ when failed.Any(state => state.LastSuccess is not null) => "部分平台读取失败，日程可能未更新。",
            _ => "部分平台暂未读取成功。"
        };
        return new CalendarAgenda(rows, notice);
    }

    internal static IReadOnlyList<DateOnly> MergeMarkedDates(IReadOnlyList<DateOnly> meetingDates,
        CalendarSnapshot snapshot, DateOnly month, TimeZoneInfo zone, CancellationToken ct)
    {
        if (snapshot.Events.Length == 0) return meetingDates;
        var first = new DateOnly(month.Year, month.Month, 1);
        var last = new DateOnly(month.Year, month.Month, DateTime.DaysInMonth(month.Year, month.Month));
        var dates = new HashSet<DateOnly>(meetingDates);
        foreach (var item in snapshot.Events)
        {
            ct.ThrowIfCancellationRequested();
            var span = LocalDates(item, zone);
            var from = Math.Max(first.DayNumber, span.First.DayNumber);
            var through = Math.Min(last.DayNumber, span.Last.DayNumber);
            for (var number = from; number <= through; number++) dates.Add(DateOnly.FromDayNumber(number));
        }
        return dates.Order().ToArray();
    }

    private static (DateTime Start, DateTime End, DateOnly First, DateOnly Last) LocalDates(CalendarEvent item, TimeZoneInfo zone)
    {
        var start = item.AllDay ? item.Start.DateTime : TimeZoneInfo.ConvertTime(item.Start, zone).DateTime;
        var end = item.AllDay ? item.End.DateTime : TimeZoneInfo.ConvertTime(item.End, zone).DateTime;
        var first = DateOnly.FromDateTime(start);
        var last = DateOnly.FromDateTime(end);
        if (last > first && (item.AllDay || end.TimeOfDay == TimeSpan.Zero)) last = last.AddDays(-1);
        return (start, end, first, last >= first ? last : first);
    }

    private static CalendarAgendaCopyRow? BuildCopy(CalendarEvent source, CalendarProvider target, CalendarBusyCopy? copy,
        bool enabled, bool sourceIsStale, CalendarProviderState? state, bool inWriteWindow, bool hasOriginal)
    {
        if (copy is null && !inWriteWindow && !hasOriginal) return null;
        string status;
        if (hasOriginal) status = "已有会议";
        else if (!enabled) status = copy is null ? "占位已关闭" : "已暂停，保留占位";
        else if (sourceIsStale || state?.WriteError is not null || IsStale(state, inWriteWindow)) status = copy is null ? "暂未同步" : "保留上次占位";
        else if (copy is null) status = "暂无占位记录";
        else status = copy.Start == source.Start && copy.End == source.End && copy.AllDay == source.AllDay && source.IsBusy
            ? "已占位" : "待更新";
        return new CalendarAgendaCopyRow(ProviderName(target), status);
    }

    private static bool IsStale(CalendarProviderState? state, bool inWriteWindow) =>
        state?.Error is not null && (!inWriteWindow || state.WriteWindowReadAt is null);

    private static string Time(DateTime value) => value.ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string ProviderName(CalendarProvider provider) => provider switch
    {
        CalendarProvider.Feishu => "飞书",
        CalendarProvider.DingTalk => "钉钉",
        CalendarProvider.WeCom => "企业微信",
        _ => "日历"
    };
}
