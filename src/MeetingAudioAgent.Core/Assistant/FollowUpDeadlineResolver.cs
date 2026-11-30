using System.Globalization;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

public static partial class FollowUpDeadlineResolver
{
    private const string HanNumber = @"[零〇一二两三四五六七八九十]{1,3}";
    private const string Number = @"(?:[0-9]{1,2}|" + HanNumber + ")";
    private const string Period = @"凌晨|早上|上午|中午|下午|傍晚|晚上";
    private const string TimePattern = @"(?:(?<period>" + Period + @")\s*)?(?<hour>[0-9]{1,2})\s*[:：]\s*(?<minute>[0-9]{2})(?![0-9])"
        + @"|(?:(?<period>" + Period + @")\s*)?(?<hour>" + Number + @")\s*(?:点钟?|时)\s*(?:(?<half>半)|(?<quarter>[一三])刻|(?<minute>" + Number + @")分?)?";
    private const string DatePattern = @"(?<![0-9])(?:(?<year>[0-9]{4})(?<separator>[-/.])(?<month>[0-9]{1,2})\k<separator>(?<day>[0-9]{1,2})(?![0-9])"
        + @"|(?:(?<year>[0-9]{4})年\s*)?(?<month>" + Number + @")月\s*(?<day>" + Number + @")(?:日|号)?(?![0-9零〇一二两三四五六七八九十])"
        + @"|(?<![0-9./-])(?<month>[0-9]{1,2})/(?<day>[0-9]{1,2})(?![0-9/]))"
        + @"|(?<relative>大后天|后天|明天|今天|当日|次日)"
        + @"|(?:(?<week>下|上|本|这)(?:个)?(?:星期|礼拜|周)(?<weekday>[一二三四五六日天1-7]|末)?|(?:星期|礼拜|周)(?<weekday>[一二三四五六日天1-7]|末))";

    public static FollowUpDeadline? Resolve(string? rawText, DateTimeOffset? meetingStartUtc, string? timeZoneId,
        TimeOnly defaultDueTime, bool tentative = false)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;
        var normalized = rawText.Normalize(System.Text.NormalizationForm.FormKC);
        tentative |= IsTentative(normalized);
        FollowUpDeadline Unresolved(string reason) => new(rawText, null, null, tentative, false, reason);
        if (meetingStartUtc is not { } start) return Unresolved("会议起始时间待确认，无法换算期限。");
        var zone = MeetingTime.GetTimeZone(timeZoneId);
        if (OffsetTimestamps().Match(normalized) is { Success: true } timestamp)
        {
            var rest = normalized.Remove(timestamp.Index, timestamp.Length);
            if (Dates().IsMatch(rest) || Times().IsMatch(rest) || !DateTimeOffset.TryParse(timestamp.Value, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var explicitDue)) return Unresolved("原话中的多个时间或时区待确认。");
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(explicitDue, zone).DateTime);
            return new(rawText, day, explicitDue.ToUniversalTime(), tentative, false,
                tentative ? "原话带有试行或尽力含义，提醒时间须由本人确认。" : null);
        }
        var localDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime);
        var dates = MatchDates(normalized, localDay);
        if (dates.Count == 0) return Unresolved("原话中的具体日期待确认。");
        var first = dates[0];
        if (dates.Any(date => date != first)) return Unresolved("原话有多个日期或时间范围，请确认要提醒的时间。");
        if (first.Start != first.End)
            return Unresolved("原话只指定了日期范围，请选择具体提醒时间。") with
            { WindowStartLocal = first.Start, WindowEndLocal = first.End };

        var times = Times().Matches(normalized);
        if (times.Count > 1 || LaterOrTimePeriod().IsMatch(Times().Replace(normalized, "")))
            return new(rawText, first.Start, null, tentative, false, "原话中的具体时刻待确认。");
        var dueClock = defaultDueTime;
        var dateOnly = times.Count == 0;
        if (!dateOnly && !TryReadTime(times[0], out dueClock))
            return new(rawText, first.Start, null, tentative, false, "原话中的具体时刻待确认。");
        var localDue = first.Start.ToDateTime(dueClock);
        if (zone.IsInvalidTime(localDue) || zone.IsAmbiguousTime(localDue))
            return new(rawText, first.Start, null, tentative, dateOnly, "该时间在会议时区发生夏令时切换，请选择具体时刻。");
        var due = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localDue, zone));
        var note = tentative ? "原话带有试行或尽力含义，提醒时间须由本人确认。"
            : dateOnly ? "原话只指定了日期，已按设置给出建议时刻。" : null;
        return new(rawText, first.Start, due, tentative, dateOnly, note);
    }

    internal static bool IsTentative(string text) => TentativeWords().IsMatch(text);

    internal static string? ExtractRaw(string text)
    {
        var matches = DateAndTime().Matches(text);
        return matches.Count switch
        {
            0 => null,
            1 => matches[0].Value,
            _ => text[matches[0].Index..(matches[^1].Index + matches[^1].Length)]
        };
    }

    private static List<(DateOnly Start, DateOnly End)> MatchDates(string text, DateOnly meetingDay)
    {
        var dates = new List<(DateOnly, DateOnly)>();
        foreach (Match match in Dates().Matches(text))
        {
            try
            {
                if (match.Groups["month"].Success)
                {
                    var year = match.Groups["year"].Success ? ReadNumber(match.Groups["year"].Value) : meetingDay.Year;
                    var date = new DateOnly(year, ReadNumber(match.Groups["month"].Value), ReadNumber(match.Groups["day"].Value));
                    dates.Add((date, date));
                    continue;
                }
                if (match.Groups["relative"].Success)
                {
                    var date = meetingDay.AddDays(match.Groups["relative"].Value switch
                    { "明天" or "次日" => 1, "后天" => 2, "大后天" => 3, _ => 0 });
                    dates.Add((date, date));
                    continue;
                }
                var week = match.Groups["week"].Value;
                var weekday = match.Groups["weekday"].Value;
                var elapsed = ((int)meetingDay.DayOfWeek + 6) % 7;
                var monday = meetingDay.AddDays(-elapsed + (week == "下" ? 7 : week == "上" ? -7 : 0));
                if (weekday.Length == 0 || weekday == "末")
                {
                    dates.Add((monday.AddDays(weekday == "末" ? 5 : 0), monday.AddDays(6)));
                    continue;
                }
                var index = weekday is "日" or "天" ? 6 : ReadNumber(weekday) - 1;
                var target = monday.AddDays(index + (week.Length == 0 && index < elapsed ? 7 : 0));
                dates.Add((target, target));
            }
            catch (ArgumentOutOfRangeException) { return []; }
        }
        return dates;
    }

    private static bool TryReadTime(Match match, out TimeOnly time)
    {
        time = default;
        var hour = ReadNumber(match.Groups["hour"].Value);
        var minute = match.Groups["half"].Success ? 30
            : match.Groups["quarter"].Success ? 15 * ReadNumber(match.Groups["quarter"].Value)
            : match.Groups["minute"].Success ? ReadNumber(match.Groups["minute"].Value) : 0;
        var period = match.Groups["period"].Value;
        if (period is "下午" or "傍晚" or "晚上")
        {
            if (hour == 0 || hour > 12 || hour == 12 && period != "下午") return false;
            if (hour < 12) hour += 12;
        }
        else if (period is "凌晨" or "早上" or "上午")
        {
            if (hour > 12 || hour == 12 && period != "凌晨") return false;
            if (hour == 12) hour = 0;
        }
        else if (period == "中午")
        {
            if (hour is < 11 or > 12) return false;
        }
        else if (hour is > 0 and <= 12 && !match.Value.Contains(':') && !match.Value.Contains('：')
            && !(match.Groups["hour"].Value.Length == 2 && match.Groups["hour"].Value.StartsWith('0')))
            return false;
        if (hour is < 0 or >= 24 || minute is < 0 or >= 60) return false;
        time = new TimeOnly(hour, minute);
        return true;
    }

    private static int ReadNumber(string text)
    {
        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return number;
        int Digit(char value) => value == '两' ? 2 : value == '〇' ? 0 : "零一二三四五六七八九".IndexOf(value);
        var tens = text.IndexOf('十');
        return tens < 0 ? text.Aggregate(0, (value, digit) => value * 10 + Digit(digit))
            : 10 * (tens == 0 ? 1 : Digit(text[tens - 1])) + (tens == text.Length - 1 ? 0 : Digit(text[tens + 1]));
    }

    [GeneratedRegex(DatePattern, RegexOptions.CultureInvariant)]
    private static partial Regex Dates();
    [GeneratedRegex(@"(?<![0-9])[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}(?::[0-9]{2}(?:\.[0-9]{1,7})?)?(?:Z|[+-][0-9]{2}:[0-9]{2})(?![0-9])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex OffsetTimestamps();
    [GeneratedRegex(TimePattern, RegexOptions.CultureInvariant)]
    private static partial Regex Times();
    [GeneratedRegex(@"(?:" + DatePattern + @")(?:\s*(?:(?:" + TimePattern + @")|" + Period + @"|下班前|一早))?(?:之前|以前|前|左右)?", RegexOptions.CultureInvariant)]
    private static partial Regex DateAndTime();
    [GeneratedRegex(@"尽量|争取|预计|计划|希望|力争|暂定|大概|可能|左右|视情况|待定|不一定|顺利的话|来得及的话", RegexOptions.CultureInvariant)]
    private static partial Regex TentativeWords();
    [GeneratedRegex(Period + "|一早|午前|午后|晚些|稍后", RegexOptions.CultureInvariant)]
    private static partial Regex LaterOrTimePeriod();
}
