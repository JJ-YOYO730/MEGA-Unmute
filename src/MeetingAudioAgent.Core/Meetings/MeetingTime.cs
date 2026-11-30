using System.Globalization;
using System.Text.RegularExpressions;

namespace MeetingAudioAgent.Core.Meetings;

public static partial class MeetingTime
{
    private const string FilenameDate = @"(?<date>20[0-9]{2}(?:[0-9]{4}|(?<dateSeparator>[-_./])[0-9]{1,2}\k<dateSeparator>[0-9]{1,2}|年[0-9]{1,2}月[0-9]{1,2}日))";
    private static readonly string[] DateFormats = ["yyyyMMdd", "yyyy-M-d", "yyyy_M_d", "yyyy.M.d", "yyyy/M/d", "yyyy年M月d日"];
    private static readonly string[] TimeFormats = ["HHmmss", "HHmm", "H:mm:ss", "H:mm", "H时mm分ss秒", "H时mm分"];

    public static TimeZoneInfo GetTimeZone(string? id)
    {
        var zoneId = string.IsNullOrWhiteSpace(id) ? "Asia/Shanghai" : id;
        try { return TimeZoneInfo.FindSystemTimeZoneById(zoneId); }
        catch (TimeZoneNotFoundException)
        {
            // Windows 10 installations without ICU still support the default Beijing zone.
            if (OperatingSystem.IsWindows() && zoneId.Equals("Asia/Shanghai", StringComparison.OrdinalIgnoreCase))
                return TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");
            throw new ArgumentException("会议时区无效：" + zoneId);
        }
        catch (InvalidTimeZoneException) { throw new ArgumentException("会议时区无效：" + zoneId); }
    }

    public static DateOnly? GetDay(DateTimeOffset? startUtc, string timeZoneId) => startUtc is { } time
        ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, GetTimeZone(timeZoneId)).DateTime) : null;

    public static DateTimeOffset? AtOffset(DateTimeOffset? startUtc, long? offsetMs, string? timeZoneId)
    {
        if (startUtc is not { } start || offsetMs is not { } offset || offset < 0) return null;
        var utc = start.ToUniversalTime();
        if (offset > (DateTimeOffset.MaxValue.Ticks - utc.Ticks) / TimeSpan.TicksPerMillisecond) return null;
        return TimeZoneInfo.ConvertTime(utc.AddTicks(offset * TimeSpan.TicksPerMillisecond), GetTimeZone(timeZoneId));
    }

    public static void Validate(DateTimeOffset? startUtc, DateTimeOffset? endUtc)
    {
        if (startUtc.HasValue && endUtc.HasValue && endUtc < startUtc)
            throw new ArgumentException("结束时间不能早于开始时间");
    }

    public static DateTimeOffset? FilenameStartUtc(string? name, string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        DateTimeOffset? start = null;
        foreach (Match match in TimestampRegex().Matches(name))
        {
            var clock = match.Groups["time"].Value.Replace('：', ':').Replace('-', ':').Replace('.', ':').Replace('_', ':');
            if (!ReadDate(match, out var date) || !TimeOnly.TryParseExact(clock, TimeFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time)) continue;

            var local = date.ToDateTime(time);
            var fraction = match.Groups["fraction"];
            if (fraction.Success)
            {
                var hasSeconds = clock.Count(character => character == ':') == 2
                    || (clock.Length == 6 && clock.All(char.IsAsciiDigit)) || clock.EndsWith('秒');
                if (!hasSeconds) continue;
                local = local.AddTicks(int.Parse(fraction.Value.PadRight(7, '0'), CultureInfo.InvariantCulture));
            }
            var explicitOffset = match.Groups["offsetSign"];
            DateTimeOffset utc;
            if (match.Groups["utc"].Success) utc = new DateTimeOffset(local, TimeSpan.Zero);
            else if (explicitOffset.Success)
            {
                var hours = int.Parse(match.Groups["offsetHours"].Value, CultureInfo.InvariantCulture);
                var minutes = int.Parse(match.Groups["offsetMinutes"].Value, CultureInfo.InvariantCulture);
                if (minutes >= 60 || hours * 60 + minutes > 14 * 60) continue;
                var offset = TimeSpan.FromMinutes((explicitOffset.Value == "-" ? -1 : 1) * (hours * 60 + minutes));
                utc = new DateTimeOffset(local, offset).ToUniversalTime();
            }
            else
            {
                var zone = GetTimeZone(timeZoneId);
                if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local)) continue;
                utc = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone));
            }
            if (start.HasValue && start.Value != utc) return null;
            start = utc;
        }
        return start;
    }

    public static string? FilenameCandidate(string name)
    {
        var match = CandidateRegex().Match(name);
        if (!match.Success || !ReadDate(match, out var date)) return null;
        return $"文件名日期候选：{date:yyyy-MM-dd}（需确认）";
    }

    internal static DateOnly? FilenameDay(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        DateOnly? day = null;
        foreach (Match match in CandidateRegex().Matches(name))
        {
            if (!ReadDate(match, out var candidate)) continue;
            if (day.HasValue && day.Value != candidate) return null;
            day = candidate;
        }
        return day;
    }

    internal static string WithoutFilenameTimestamp(string name) => TimestampRegex().Replace(name, " ");

    internal static bool HasSecondPrecision(string name) => TimestampRegex().Matches(name).Any(match =>
    {
        var time = match.Groups["time"].Value;
        return time.EndsWith('秒') || time.Length == 6 && time.All(char.IsAsciiDigit)
            || time.Count(character => character is ':' or '：' or '.' or '-' or '_') == 2;
    });

    private static bool ReadDate(Match match, out DateOnly date) => DateOnly.TryParseExact(match.Groups["date"].Value,
        DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    [GeneratedRegex(@"(?<![0-9])" + FilenameDate + @"(?![0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex CandidateRegex();

    [GeneratedRegex(@"(?<![0-9])" + FilenameDate + @"(?:[Tt]|[ \t_.-]+|(?<=日)|(?=[0-9]{6}(?![0-9])))" +
        @"(?<time>[0-9]{6}|[0-9]{4}|[0-9]{1,2}(?<clockSeparator>[:：._-])[0-9]{2}(?:\k<clockSeparator>[0-9]{2})?(?!\k<clockSeparator>[0-9])|[0-9]{1,2}时[0-9]{2}分(?:[0-9]{2}秒)?)(?:\.(?<fraction>[0-9]{1,7}))?(?:(?<utc>[Zz])(?![a-zA-Z0-9])|(?<offsetSign>[+-])(?<offsetHours>[0-9]{2}):?(?<offsetMinutes>[0-9]{2}))?(?![0-9]|[:：+.-][0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex TimestampRegex();
}
