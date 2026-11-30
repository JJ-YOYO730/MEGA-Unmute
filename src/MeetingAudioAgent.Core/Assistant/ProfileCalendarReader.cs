using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MeetingAudioAgent.Core.Assistant;

internal static partial class ProfileCalendarReader
{
    internal static (IReadOnlyList<ProfileCalendarEvent> Events, int Skipped) Read(string path, string timeZoneId, CancellationToken ct)
    {
        var source = "本机日程文件 · " + Path.GetFileName(path);
        var events = new List<ProfileCalendarEvent>();
        CalendarEventFields? entry = null;
        var skipped = 0;
        var foundCalendar = false;
        var nested = 0;
        foreach (var line in Unfold(File.ReadLines(path, Encoding.UTF8)))
        {
            ct.ThrowIfCancellationRequested();
            if (line.Equals("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase)) foundCalendar = true;
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (entry is not null) throw new InvalidDataException("日程文件的事件结构有误。");
                nested = 0;
                entry = new();
                continue;
            }
            if (entry is null) continue;
            if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                if (nested == 0 && TryCreate(entry, timeZoneId, source) is { } result) events.Add(result);
                else skipped++;
                entry = null;
                continue;
            }
            if (line.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase)) { nested++; continue; }
            if (line.StartsWith("END:", StringComparison.OrdinalIgnoreCase)) { nested--; continue; }
            if (nested != 0) continue;
            var delimiter = line.IndexOf(':');
            if (delimiter <= 0) continue;
            var parts = line[..delimiter].Split(';');
            var value = line[(delimiter + 1)..].Trim();
            switch (parts[0].ToUpperInvariant())
            {
                case "SUMMARY": entry.Title = EscapedText().Replace(value, match => match.Groups[1].Value is "n" or "N" ? " " : match.Groups[1].Value); break;
                case "UID": entry.Uid = value; break;
                case "DTSTART":
                    entry.Starts = value;
                    entry.TimeZoneId = parts.Skip(1).FirstOrDefault(value => value.StartsWith("TZID=", StringComparison.OrdinalIgnoreCase))?[5..].Trim('"');
                    entry.AllDay = parts.Any(value => value.Equals("VALUE=DATE", StringComparison.OrdinalIgnoreCase));
                    break;
                case "RRULE": case "RDATE": case "EXDATE": case "RECURRENCE-ID": entry.Recurs = true; break;
                case "STATUS": entry.Cancelled = value.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase); break;
            }
        }
        if (!foundCalendar || entry is not null) throw new InvalidDataException("请选择完整的 iCalendar (.ics) 文件。");
        return (events.DistinctBy(item => item.Id, StringComparer.Ordinal).ToArray(), skipped);
    }

    private static ProfileCalendarEvent? TryCreate(CalendarEventFields entry, string defaultZone, string source)
    {
        if (entry.Cancelled || entry.Recurs || entry.Uid is not { Length: > 0 } uid || entry.Title?.Trim() is not { Length: > 0 and <= 500 } title
            || entry.Starts is not { Length: > 0 } when) return null;
        var id = "ics:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uid)));
        if (entry.AllDay) return DateOnly.TryParseExact(when, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? new(id, title, null, day, source) : null;
        if (when.EndsWith('Z')) return DateTimeOffset.TryParseExact(when, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc) ? new(id, title, utc, null, source) : null;
        if (!DateTime.TryParseExact(when, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) return null;
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(entry.TimeZoneId ?? defaultZone);
            if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local)) return null;
            return new(id, title, new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime(), null, source);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { return null; }
    }

    private static IEnumerable<string> Unfold(IEnumerable<string> lines)
    {
        string? previous = null;
        foreach (var line in lines)
        {
            if ((line.StartsWith(' ') || line.StartsWith('\t')) && previous is not null) { previous += line[1..]; continue; }
            if (previous is not null) yield return previous;
            previous = line;
        }
        if (previous is not null) yield return previous;
    }

    private sealed class CalendarEventFields
    {
        internal string? Uid { get; set; }
        internal string? Title { get; set; }
        internal string? Starts { get; set; }
        internal string? TimeZoneId { get; set; }
        internal bool AllDay { get; set; }
        internal bool Recurs { get; set; }
        internal bool Cancelled { get; set; }
    }

    [GeneratedRegex(@"\\([nN,;\\])", RegexOptions.CultureInvariant)]
    private static partial Regex EscapedText();
}
