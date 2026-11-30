using System.Globalization;
using System.Text;
using System.Xml;

namespace MeetingAudioAgent.Core.Calendar;

internal sealed class IcsCalendar(List<IcsEvent> events, Dictionary<string, TimeSpan> fixedZones)
{
    internal IReadOnlyList<IcsEvent> Events { get; } = events;
    private static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static IcsCalendar Parse(string text)
    {
        var inCalendar = false;
        var ended = false;
        var stack = new Stack<string>();
        var events = new List<IcsEvent>();
        var zones = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        List<IcsProperty>? properties = null;
        string? zone = null;
        var offsets = new HashSet<TimeSpan>();
        foreach (var line in Unfold(text))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var property = IcsProperty.Parse(line);
            if (property.Name == "BEGIN")
            {
                var component = property.Value.ToUpperInvariant();
                if (stack.Count == 0)
                {
                    if (inCalendar || component != "VCALENDAR") throw BadData();
                    inCalendar = true;
                }
                else if (stack.Count == 1 && component == "VEVENT") properties = [];
                else if (stack.Count == 1 && component == "VTIMEZONE") { zone = null; offsets.Clear(); }
                stack.Push(component);
            }
            else if (property.Name == "END")
            {
                if (stack.Count == 0 || stack.Pop() != property.Value.ToUpperInvariant()) throw BadData();
                if (stack.Count == 1 && property.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
                {
                    if (properties is null) throw BadData();
                    events.Add(new(properties));
                    properties = null;
                }
                else if (stack.Count == 1 && property.Value.Equals("VTIMEZONE", StringComparison.OrdinalIgnoreCase) &&
                    zone is not null && offsets.Count == 1) zones.TryAdd(zone, offsets.First());
                else if (stack.Count == 0) ended = true;
            }
            else if (stack.Count == 2 && stack.Peek() == "VEVENT") properties?.Add(property);
            else if (stack.Count == 2 && stack.Peek() == "VTIMEZONE" && property.Name == "TZID") zone = property.Value;
            else if (stack.Count == 3 && stack.Peek() is "STANDARD" or "DAYLIGHT" &&
                property.Name is "TZOFFSETTO" or "TZOFFSETFROM" && ParseOffset(property.Value) is { } offset) offsets.Add(offset);
        }
        if (!ended || stack.Count != 0 || events.Count == 0) throw BadData();
        return new(events, zones);
    }

    internal CalendarEvent? SingleEvent(CalendarProvider provider, string uid)
    {
        if (Events is not [var item] || item.Uid != uid || item.One("DTEND") is null || item.Cancelled) return null;
        return Read(provider, item)?.Event;
    }

    internal IEnumerable<(string Uid, string? RecurrenceId)> DeclaredIdentities()
    {
        foreach (var item in Events)
        {
            if (item.One("RECURRENCE-ID") is not { } recurrence) yield return (item.Uid, null);
            else if (ReadDate(recurrence) is { } date) yield return (item.Uid, OccurrenceId(date.Value, date.AllDay));
        }
    }

    internal static (CalendarEvent[] Events, bool Complete) Expand(CalendarProvider provider, IEnumerable<IcsCalendar> calendars,
        DateTimeOffset rangeStart, DateTimeOffset rangeEnd, CancellationToken ct)
    {
        var result = new List<CalendarEvent>();
        var complete = true;
        var entries = calendars.SelectMany(calendar => calendar.Events.Select(item => (Calendar: calendar, Item: item))).ToArray();
        if (entries.Any(x => string.IsNullOrWhiteSpace(x.Item.Uid))) complete = false;
        foreach (var series in entries.Where(x => !string.IsNullOrWhiteSpace(x.Item.Uid)).GroupBy(x => x.Item.Uid, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var exceptions = new Dictionary<string, CalendarEvent?>(StringComparer.Ordinal);
            foreach (var entry in series.Where(x => x.Item.One("RECURRENCE-ID") is not null))
            {
                var recurrence = entry.Item.One("RECURRENCE-ID")!;
                if (recurrence.Parameter("RANGE") is not null || entry.Calendar.ReadDate(recurrence) is not { } occurrence)
                { complete = false; continue; }
                var id = OccurrenceId(occurrence.Value, occurrence.AllDay);
                var replacement = entry.Item.Cancelled ? null : entry.Calendar.Read(provider, entry.Item)?.Event;
                if (!entry.Item.Cancelled && replacement is null) { complete = false; continue; }
                exceptions[id] = replacement is null ? null : replacement with { RecurrenceId = id };
            }

            foreach (var entry in series.Where(x => x.Item.One("RECURRENCE-ID") is null && !x.Item.Cancelled))
            {
                var parsed = entry.Calendar.Read(provider, entry.Item);
                if (parsed is null) { complete = false; continue; }
                var (original, start) = parsed.Value;
                var rule = entry.Item.One("RRULE");
                var inclusion = entry.Item.All("RDATE");
                var exclusion = entry.Item.All("EXDATE");
                if (rule is null && inclusion.Length == 0 && exclusion.Length == 0 && exceptions.Count == 0)
                {
                    if (InRange(original, rangeStart, rangeEnd)) result.Add(original);
                    continue;
                }

                if (!entry.Calendar.ReadDateList(exclusion, out var omitted) || !entry.Calendar.ReadDateList(inclusion, out var extra))
                { complete = false; continue; }
                var occurrences = new List<CalendarDate> { start };
                if (rule is not null)
                {
                    if (!Recurrence.TryParse(rule.Value, start, out var recurrence)) { complete = false; continue; }
                    try { occurrences.AddRange(recurrence!.Between(start, rangeStart - (original.End - original.Start), rangeEnd, ct)); }
                    catch (InvalidDataException) { complete = false; continue; }
                }
                occurrences.AddRange(extra);
                var ignored = omitted.Select(x => OccurrenceId(x.Value, x.AllDay)).ToHashSet(StringComparer.Ordinal);
                foreach (var occurrence in occurrences.DistinctBy(x => OccurrenceId(x.Value, x.AllDay), StringComparer.Ordinal))
                {
                    var id = OccurrenceId(occurrence.Value, occurrence.AllDay);
                    if (ignored.Contains(id) || exceptions.ContainsKey(id)) continue;
                    var end = original.AllDay ? occurrence.Value.AddDays((original.End.Date - original.Start.Date).TotalDays)
                        : occurrence.Value + (original.End - original.Start);
                    var item = original with { Start = occurrence.Value, End = end, RecurrenceId = id };
                    if (InRange(item, rangeStart, rangeEnd)) result.Add(item);
                }
            }

            result.AddRange(exceptions.Values.OfType<CalendarEvent>().Where(x => InRange(x, rangeStart, rangeEnd)));
        }
        return (result.DistinctBy(CalendarSyncEngine.GetSourceId).ToArray(), complete);
    }

    private (CalendarEvent Event, CalendarDate Start)? Read(CalendarProvider provider, IcsEvent item)
    {
        if (string.IsNullOrWhiteSpace(item.Uid) || item.One("DTSTART") is not { } property || ReadDate(property) is not { } start)
            return null;
        DateTimeOffset end;
        if (item.One("DTEND") is { } endProperty)
        {
            if (ReadDate(endProperty) is not { } knownEnd || start.AllDay != knownEnd.AllDay) return null;
            end = knownEnd.Value;
        }
        else if (item.One("DURATION") is { } duration)
        {
            try { end = start.Value + XmlConvert.ToTimeSpan(duration.Value); }
            catch (FormatException) { return null; }
        }
        else end = start.AllDay ? start.Value.AddDays(1) : start.Value;
        if (end < start.Value) return null;
        var title = Unescape(item.One("SUMMARY")?.Value ?? "");
        if (string.IsNullOrWhiteSpace(title)) title = "无标题日程";
        var busy = !string.Equals(item.One("TRANSP")?.Value, "TRANSPARENT", StringComparison.OrdinalIgnoreCase);
        return (new CalendarEvent(provider, item.Uid, title, start.Value, end, start.AllDay, IsBusy: busy), start);
    }

    private bool ReadDateList(IcsProperty[] properties, out List<CalendarDate> dates)
    {
        dates = [];
        foreach (var field in properties)
        foreach (var part in field.Value.Split(','))
        {
            // Value=PERIOD needs a duration specific to the included instance.
            if (ReadDate(field with { Value = part }) is not { } date) return false;
            dates.Add(date);
        }
        return true;
    }

    private CalendarDate? ReadDate(IcsProperty property)
    {
        var value = property.Value.Trim();
        var allDay = string.Equals(property.Parameter("VALUE"), "DATE", StringComparison.OrdinalIgnoreCase) || value.Length == 8;
        if (allDay)
            return DateTime.TryParseExact(value, "yyyyMMdd", Invariant, DateTimeStyles.None, out var day)
                ? new(new DateTimeOffset(day, ChinaOffset), null, true) : null;
        var utc = value.EndsWith('Z');
        if (!DateTime.TryParseExact(value, utc ? "yyyyMMdd'T'HHmmss'Z'" : "yyyyMMdd'T'HHmmss", Invariant,
            DateTimeStyles.None, out var local)) return null;
        if (utc) return new(new DateTimeOffset(local, TimeSpan.Zero), null, false);
        var zone = property.Parameter("TZID");
        if (zone is null || zone.Equals("TZ08", StringComparison.OrdinalIgnoreCase))
            return new(new DateTimeOffset(local, ChinaOffset), null, false);
        if (fixedZones.TryGetValue(zone, out var offset)) return new(new DateTimeOffset(local, offset), null, false);
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(zone);
            return new(AtLocal(local, tz), tz, false);
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { return null; }
    }

    internal static DateTimeOffset AtLocal(DateTime local, TimeZoneInfo zone)
    {
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max()
            : zone.GetUtcOffset(zone.IsInvalidTime(local) ? local.AddHours(-2) : local);
        return new DateTimeOffset(local, offset);
    }

    private static bool InRange(CalendarEvent item, DateTimeOffset start, DateTimeOffset end) =>
        item.Start < end && (item.End > start || (item.End == item.Start && item.Start >= start));

    private static string OccurrenceId(DateTimeOffset value, bool allDay) => allDay ? value.ToString("yyyyMMdd", Invariant)
        : value.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", Invariant);

    internal static string SerializeBusy(CalendarEvent item, CalendarProvider target, string uid, string title, DateTimeOffset now)
    {
        var lines = new List<string> { "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Unmute//Calendar Sync//CN", "CALSCALE:GREGORIAN" };
        var useWeComZone = target == CalendarProvider.WeCom && !item.AllDay;
        if (useWeComZone)
            lines.AddRange(["BEGIN:VTIMEZONE", "TZID:TZ08", "BEGIN:STANDARD", "DTSTART:19700101T000000",
                "TZOFFSETFROM:+0800", "TZOFFSETTO:+0800", "END:STANDARD", "END:VTIMEZONE"]);
        lines.AddRange(["BEGIN:VEVENT", "UID:" + uid, "DTSTAMP:" + OccurrenceId(now, false), DateLine("DTSTART", item.Start),
            DateLine("DTEND", item.End), "SUMMARY:" + Escape(title), "CLASS:PRIVATE", "TRANSP:OPAQUE",
            "STATUS:CONFIRMED", "X-UNMUTE-BUSY:1", "END:VEVENT", "END:VCALENDAR"]);
        return string.Join("\r\n", lines.Select(Fold)) + "\r\n";

        string DateLine(string name, DateTimeOffset value) => item.AllDay ? $"{name};VALUE=DATE:{OccurrenceId(value, true)}"
            : useWeComZone ? $"{name};TZID=TZ08:{value.ToOffset(ChinaOffset).ToString("yyyyMMdd'T'HHmmss", Invariant)}"
            : $"{name}:{OccurrenceId(value, false)}";
    }

    private static TimeSpan? ParseOffset(string value)
    {
        if (value.Length is not (5 or 7) || value[0] is not ('-' or '+') ||
            !int.TryParse(value.AsSpan(1, 2), out var hour) || !int.TryParse(value.AsSpan(3, 2), out var minute) ||
            hour > 14 || minute > 59 || (hour == 14 && minute != 0) || (value.Length == 7 && value[5..] != "00")) return null;
        return TimeSpan.FromMinutes((hour * 60 + minute) * (value[0] == '-' ? -1 : 1));
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\r\n", "\\n").Replace("\n", "\\n")
        .Replace("\r", "\\n").Replace(",", "\\,").Replace(";", "\\;");

    private static string Unescape(string value)
    {
        var result = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var character = value[i];
            if (character == '\\' && i + 1 < value.Length)
            {
                var next = value[++i];
                character = next is 'n' or 'N' ? '\n' : next;
            }
            result.Append(character);
        }
        return result.ToString();
    }

    private static string Fold(string value)
    {
        var result = new StringBuilder(value.Length);
        var octets = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (octets + rune.Utf8SequenceLength > 75) { result.Append("\r\n "); octets = 1; }
            result.Append(rune.ToString());
            octets += rune.Utf8SequenceLength;
        }
        return result.ToString();
    }

    private static IEnumerable<string> Unfold(string text)
    {
        using var reader = new StringReader(text);
        var current = new StringBuilder();
        while (reader.ReadLine() is { } line)
        {
            if ((line.StartsWith(' ') || line.StartsWith('\t')) && current.Length != 0)
                current.Append(line.AsSpan(1));
            else
            {
                if (current.Length != 0) yield return current.ToString();
                current.Clear().Append(line);
            }
        }
        if (current.Length != 0) yield return current.ToString();
    }

    internal static CalDavException BadData() => new("日历服务器返回了不完整或无法识别的日程内容。");
}

internal readonly record struct CalendarDate(DateTimeOffset Value, TimeZoneInfo? Zone, bool AllDay)
{
    internal CalendarDate At(DateTime local) => this with
    { Value = Zone is null ? new DateTimeOffset(local, Value.Offset) : IcsCalendar.AtLocal(local, Zone) };
}

internal sealed record IcsEvent(List<IcsProperty> Fields)
{
    internal string Uid => One("UID")?.Value ?? "";
    internal bool Cancelled => string.Equals(One("STATUS")?.Value, "CANCELLED", StringComparison.OrdinalIgnoreCase);
    internal IcsProperty? One(string name) => Fields.FirstOrDefault(x => x.Name == name);
    internal IcsProperty[] All(string name) => Fields.Where(x => x.Name == name).ToArray();
}

internal sealed record IcsProperty(string Name, string Value, Dictionary<string, string> Parameters)
{
    internal string? Parameter(string name) => Parameters.GetValueOrDefault(name);

    internal static IcsProperty Parse(string line)
    {
        var quoted = false;
        var segments = new List<string>();
        var start = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var character = line[i];
            if (character == '"') quoted = !quoted;
            if (quoted || character is not (';' or ':')) continue;
            segments.Add(line[start..i]);
            start = i + 1;
            if (character == ';') continue;
            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var segment in segments.Skip(1))
            {
                var separator = segment.IndexOf('=');
                if (separator > 0) parameters[segment[..separator]] = segment[(separator + 1)..].Trim('"');
            }
            return new(segments[0].ToUpperInvariant(), line[start..], parameters);
        }
        throw IcsCalendar.BadData();
    }
}
