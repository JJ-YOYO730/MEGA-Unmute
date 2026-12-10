using System.Globalization;

namespace MeetingAudioAgent.Core.Assistant;

/// <summary>A meeting as the milestone rules see it. <paramref name="Start"/> is local time.</summary>
public sealed record MilestoneMeeting(Guid Id, string Title, DateTime Start, long DurationMs, bool HasMinutes);

/// <summary>The day something happened for the first time, kept as a small keepsake card.</summary>
public sealed record PipFirst(string Key, string Title, DateOnly Date, Guid MeetingId, string MeetingTitle);

/// <summary>"Firsts" and notebook-cover counts. Computed locally from the meeting library; nothing is scored or ranked.</summary>
public static class PipMilestones
{
    public static IReadOnlyList<PipFirst> Firsts(IEnumerable<MilestoneMeeting> meetings)
    {
        var ordered = meetings.OrderBy(meeting => meeting.Start).ToArray();
        var firsts = new List<PipFirst>();
        PipFirst Card(string key, string title, MilestoneMeeting meeting) =>
            new(key, title, DateOnly.FromDateTime(meeting.Start), meeting.Id, meeting.Title);

        if (ordered.FirstOrDefault(meeting => meeting.HasMinutes) is { } minutes)
            firsts.Add(Card("first-minutes", "第一份纪要", minutes));
        if (ordered.FirstOrDefault(meeting => meeting.DurationMs >= 3_600_000) is { } hour)
            firsts.Add(Card("first-hour", "第一次录满一小时", hour));
        var perWeek = new Dictionary<(int Year, int Week), int>();
        foreach (var meeting in ordered)
        {
            var week = (ISOWeek.GetYear(meeting.Start), ISOWeek.GetWeekOfYear(meeting.Start));
            perWeek[week] = perWeek.GetValueOrDefault(week) + 1;
            if (perWeek[week] != 10) continue;
            firsts.Add(Card("first-ten-week", "第一次一周开了 10 场会", meeting));
            break;
        }
        return firsts.OrderBy(first => first.Date).ToArray();
    }

    /// <summary>
    /// Seasonal accessories plus the birthday party hat. On the birthday the party hat replaces the knit hat;
    /// <paramref name="birthday"/> uses the year 2000 so 29 February is representable.
    /// </summary>
    public static PipAccessory AccessoriesOn(DateOnly date, DateOnly? birthday)
    {
        var accessories = PipCalendar.AccessoriesOn(date);
        if (birthday is { } day && day.Month == date.Month
            && (day.Day == date.Day || day is { Month: 2, Day: 29 } && date.Day == 28 && !DateTime.IsLeapYear(date.Year)))
            accessories = (accessories & ~PipAccessory.Hat) | PipAccessory.PartyHat;
        return accessories;
    }
}
