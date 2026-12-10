using System.Globalization;

namespace MeetingAudioAgent.Core.Assistant;

/// <summary>A meeting as Pip's habit notes see it. <paramref name="Start"/> is local time.</summary>
public sealed record RhythmMeeting(DateTime Start, long DurationMs);

/// <summary>A topic sticker: brighter the more meetings it has come up in.</summary>
public sealed record TopicSticker(string Label, int Meetings, int Level)
{
    public static int LevelFor(int meetings) => meetings >= 10 ? 3 : meetings >= 5 ? 2 : meetings >= 2 ? 1 : 0;
}

/// <summary>Small local observations and reminders Pip can show in its panel. Nothing here is sent anywhere.</summary>
public static class PipNotes
{
    /// <summary>How far ahead a promise starts showing in Pip's panel.</summary>
    public static readonly TimeSpan PromiseLeadTime = TimeSpan.FromHours(48);

    /// <summary>The user's own open promise that is overdue or due soonest within <see cref="PromiseLeadTime"/>.</summary>
    public static FollowUpTask? NextPromise(IEnumerable<FollowUpTask> tasks, DateTimeOffset now) => tasks
        .Where(task => task is { State: FollowUpTaskState.Open, Direction: FollowUpDirection.Promised, DueUtc: not null }
            && task.DueUtc <= now + PromiseLeadTime && !(task.SnoozedUntilUtc > now))
        .OrderBy(task => task.DueUtc).ThenBy(task => task.Id, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>"今天 18:00" / "明天" / "周五" / "已过期 2 天" for a due time.</summary>
    public static string DueLabel(DateTimeOffset due, DateTimeOffset now, TimeZoneInfo zone)
    {
        var localDue = TimeZoneInfo.ConvertTime(due, zone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var day = DateOnly.FromDateTime(localDue.DateTime);
        var days = day.DayNumber - today.DayNumber;
        if (due < now) return days >= 0 ? "已到期" : $"已过期 {-days} 天";
        var time = localDue.TimeOfDay == TimeSpan.Zero || localDue.TimeOfDay >= new TimeSpan(23, 59, 0) ? "" : localDue.ToString(" HH:mm", CultureInfo.InvariantCulture);
        return days switch
        {
            0 => "今天" + time,
            1 => "明天" + time,
            _ => "周" + "日一二三四五六"[(int)localDue.DayOfWeek] + time
        };
    }

    /// <summary>
    /// One rhythm observation, or null when nothing stands out: the weekday whose meetings run longest
    /// (three or more meetings on that weekday, at least 30% above the average), or a big change from last week.
    /// </summary>
    public static string? Rhythm(IReadOnlyList<RhythmMeeting> meetings, DateOnly today)
    {
        var valid = meetings.Where(meeting => meeting.DurationMs >= 60_000).ToArray();
        var weekStart = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        long Minutes(DateOnly from, DateOnly until) => valid
            .Where(meeting => DateOnly.FromDateTime(meeting.Start) >= from && DateOnly.FromDateTime(meeting.Start) < until)
            .Sum(meeting => meeting.DurationMs) / 60_000;
        // Compare the same number of days so a Tuesday is not measured against a whole week.
        var elapsed = today.DayNumber - weekStart.DayNumber + 1;
        var thisWeek = Minutes(weekStart, today.AddDays(1));
        var lastWeek = Minutes(weekStart.AddDays(-7), weekStart.AddDays(-7 + elapsed));
        if (elapsed >= 3 && lastWeek >= 60 && thisWeek >= 60)
        {
            var change = (thisWeek - lastWeek) / (double)lastWeek;
            if (change >= 0.4) return $"这周到目前开会 {Hours(thisWeek)}，比上周同期多了 {Math.Round(change * 100)}%。";
            if (change <= -0.4) return $"这周到目前开会 {Hours(thisWeek)}，比上周同期少了 {Math.Round(-change * 100)}%，难得清净。";
        }

        var recent = valid.Where(meeting => DateOnly.FromDateTime(meeting.Start) > today.AddDays(-90)).ToArray();
        if (recent.Length < 8) return null;
        var average = recent.Average(meeting => meeting.DurationMs);
        var longest = recent.GroupBy(meeting => meeting.Start.DayOfWeek).Where(group => group.Count() >= 3)
            .Select(group => (Day: group.Key, Average: group.Average(meeting => meeting.DurationMs)))
            .OrderByDescending(item => item.Average).FirstOrDefault();
        return longest.Average >= average * 1.3
            ? $"你周{"日一二三四五六"[(int)longest.Day]}的会通常最长，平均 {Math.Round(longest.Average / 60_000)} 分钟。"
            : null;
    }

    private static string Hours(long minutes) => minutes < 60 ? $"{minutes} 分钟"
        : minutes % 60 == 0 ? $"{minutes / 60} 小时" : $"{minutes / 60} 小时 {minutes % 60} 分";

    public static IReadOnlyList<TopicSticker> Stickers(IEnumerable<MeetingTopic> topics) => topics
        .Select(topic => new TopicSticker(topic.Label, topic.MeetingIds.Count, TopicSticker.LevelFor(topic.MeetingIds.Count)))
        .Where(sticker => sticker.Level > 0).OrderByDescending(sticker => sticker.Meetings).ToArray();
}
