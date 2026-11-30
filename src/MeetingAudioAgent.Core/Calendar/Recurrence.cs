using System.Globalization;

namespace MeetingAudioAgent.Core.Calendar;

internal sealed class Recurrence(string frequency, int interval, int? count, DateTimeOffset? until,
    DayOfWeek weekStart, (DayOfWeek Day, int Rank)[] weekdays, int[] monthDays, int[] months)
{
    private static readonly string[] DayCodes = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];
    private static readonly HashSet<string> Supported = new(StringComparer.Ordinal)
        { "FREQ", "INTERVAL", "COUNT", "UNTIL", "WKST", "BYDAY", "BYMONTHDAY", "BYMONTH" };

    internal static bool TryParse(string value, CalendarDate start, out Recurrence? recurrence)
    {
        recurrence = null;
        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in value.ToUpperInvariant().Split(';'))
        {
            var pieces = field.Split('=', 2);
            if (pieces.Length != 2 || !Supported.Contains(pieces[0]) || !parts.TryAdd(pieces[0], pieces[1])) return false;
        }
        var frequency = parts.GetValueOrDefault("FREQ");
        if (frequency is not ("DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY")) return false;
        if (!int.TryParse(parts.GetValueOrDefault("INTERVAL", "1"), NumberStyles.None, CultureInfo.InvariantCulture, out var interval) || interval < 1)
            return false;
        int? count = null;
        if (parts.TryGetValue("COUNT", out var countText))
        {
            if (!int.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out var amount) || amount < 1) return false;
            count = amount;
        }
        DateTimeOffset? until = null;
        if (parts.TryGetValue("UNTIL", out var untilText))
        {
            if (count is not null) return false;
            var utc = untilText.EndsWith('Z');
            var format = utc ? "yyyyMMdd'T'HHmmss'Z'" : untilText.Length == 8 ? "yyyyMMdd" : "yyyyMMdd'T'HHmmss";
            if (!DateTime.TryParseExact(untilText, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return false;
            until = utc ? new DateTimeOffset(date, TimeSpan.Zero) : start.At(date).Value;
        }
        var weekStart = Array.IndexOf(DayCodes, parts.GetValueOrDefault("WKST", "MO"));
        if (weekStart < 0 || !Numbers(parts.GetValueOrDefault("BYMONTHDAY"), -31, 31, out var monthDays) ||
            !Numbers(parts.GetValueOrDefault("BYMONTH"), 1, 12, out var months)) return false;
        var byDay = new List<(DayOfWeek Day, int Rank)>();
        if (parts.TryGetValue("BYDAY", out var days))
        {
            foreach (var field in days.Split(','))
            {
                if (field.Length < 2) return false;
                var day = Array.IndexOf(DayCodes, field[^2..]);
                if (day < 0) return false;
                var rank = 0;
                if (field.Length != 2 && (!int.TryParse(field[..^2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out rank) ||
                    rank is < -5 or 0 or > 5 || frequency is "WEEKLY" or "DAILY" || (frequency == "YEARLY" && months.Length == 0))) return false;
                byDay.Add(((DayOfWeek)day, rank));
            }
        }
        if (frequency == "WEEKLY" && monthDays.Length > 0) return false;
        recurrence = new(frequency, interval, count, until, (DayOfWeek)weekStart, byDay.ToArray(), monthDays, months);
        return true;
    }

    internal IEnumerable<CalendarDate> Between(CalendarDate start, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var dayOne = start.Value.Date;
        var firstQueryDate = CloseToLocalDate(from, start).AddDays(-1);
        var lastDate = CloseToLocalDate(to, start).AddDays(1);
        var date = count is null && firstQueryDate > dayOne ? firstQueryDate : dayOne.AddDays(1);
        var ordinal = 1;  // DTSTART is the first occurrence for COUNT purposes.
        var processed = 0;
        for (; date <= lastDate; date = date.AddDays(1))
        {
            if ((processed++ & 255) == 0) ct.ThrowIfCancellationRequested();
            if (processed > 200_000) throw new InvalidDataException("日程循环范围过大。");
            if (count is not null && ordinal >= count.Value) yield break;
            var occurrence = start.At(date + start.Value.TimeOfDay);
            if (until is not null && occurrence.Value > until.Value) yield break;
            if (!Match(date, dayOne)) continue;
            ordinal++;
            if (occurrence.Value >= from && occurrence.Value < to) yield return occurrence;
        }
    }

    private bool Match(DateTime date, DateTime origin)
    {
        var distance = (date - origin).Days;
        var monthLength = DateTime.DaysInMonth(date.Year, date.Month);
        if (months.Length > 0 && !months.Contains(date.Month)) return false;
        if (monthDays.Length > 0 && !monthDays.Any(day => date.Day == (day > 0 ? day : monthLength + day + 1))) return false;
        if (weekdays.Length > 0 && !weekdays.Any(day => day.Day == date.DayOfWeek && (day.Rank == 0 ||
            day.Rank == (day.Rank > 0 ? ((date.Day - 1) / 7) + 1 : -((monthLength - date.Day) / 7) - 1)))) return false;
        return frequency switch
        {
            "DAILY" => distance % interval == 0,
            "WEEKLY" => ((distance + ((int)origin.DayOfWeek - (int)weekStart + 7) % 7) / 7) % interval == 0 &&
                (weekdays.Length != 0 || date.DayOfWeek == origin.DayOfWeek),
            "MONTHLY" => (((date.Year - origin.Year) * 12) + date.Month - origin.Month) % interval == 0 &&
                (monthDays.Length != 0 || weekdays.Length != 0 || date.Day == origin.Day),
            "YEARLY" => (date.Year - origin.Year) % interval == 0 &&
                (monthDays.Length != 0 || weekdays.Length != 0 || date.Day == origin.Day) &&
                (months.Length != 0 || monthDays.Length != 0 || weekdays.Length != 0 || date.Month == origin.Month),
            _ => false
        };
    }

    private static DateTime CloseToLocalDate(DateTimeOffset time, CalendarDate start) => start.Zone is null
        ? time.ToOffset(start.Value.Offset).Date : TimeZoneInfo.ConvertTime(time, start.Zone).Date;

    private static bool Numbers(string? value, int minimum, int maximum, out int[] result)
    {
        var numbers = new List<int>();
        foreach (var field in value?.Split(',') ?? [])
        {
            if (!int.TryParse(field, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ||
                number < minimum || number > maximum || number == 0)
            { result = []; return false; }
            numbers.Add(number);
        }
        result = numbers.Distinct().ToArray();
        return true;
    }
}
