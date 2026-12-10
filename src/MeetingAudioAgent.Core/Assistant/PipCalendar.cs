namespace MeetingAudioAgent.Core.Assistant;

/// <summary>Seasonal accessories Pip wears for a few weeks a year.</summary>
[Flags]
public enum PipAccessory { None = 0, Scarf = 1, Hat = 2, PartyHat = 4 }

/// <summary>Calendar rules behind Pip's quiet moods, accessories and usage milestones. Local dates only.</summary>
public static class PipCalendar
{
    /// <summary>A scarf from December through February; a knit hat over the year-end weeks (Dec 20 – Jan 3).</summary>
    public static PipAccessory AccessoriesOn(DateOnly date)
    {
        var accessories = PipAccessory.None;
        if (date.Month is 12 or 1 or 2) accessories |= PipAccessory.Scarf;
        if (date is { Month: 12, Day: >= 20 } or { Month: 1, Day: <= 3 }) accessories |= PipAccessory.Hat;
        return accessories;
    }

    /// <summary>Late evening and early morning, when an idle Pip looks a little drowsy.</summary>
    public static bool IsLateHour(TimeOnly time) => time.Hour >= 21 || time.Hour < 6;

    /// <summary>
    /// The longest run of consecutive working days (Monday to Friday) that each have at least one
    /// meeting date in <paramref name="meetingDays"/>. Weekends neither count nor break a run.
    /// </summary>
    public static int LongestWorkdayStreak(IEnumerable<DateOnly> meetingDays)
    {
        var days = meetingDays.Where(IsWorkday).Distinct().Order().ToArray();
        int best = 0, run = 0;
        DateOnly? previous = null;
        foreach (var day in days)
        {
            run = previous is { } last && NextWorkday(last) == day ? run + 1 : 1;
            best = Math.Max(best, run);
            previous = day;
        }
        return best;
    }

    private static bool IsWorkday(DateOnly day) => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    private static DateOnly NextWorkday(DateOnly day)
    {
        var next = day.AddDays(1);
        while (!IsWorkday(next)) next = next.AddDays(1);
        return next;
    }
}
