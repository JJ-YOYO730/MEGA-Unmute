using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

public enum TodayFollowUpKind { Open, Suggested }

/// <summary>One line of the home page "需要我跟进" block.</summary>
public sealed record TodayFollowUpItem(FollowUpTask Task, TodayFollowUpKind Kind, DateTimeOffset? AtUtc, int DayOffset, string WhenLabel)
{
    public Guid? MeetingId => Task.Evidence.Count > 0 ? Task.Evidence[0].MeetingId : null;
    public string? MeetingTitle => Task.Evidence.Count > 0 ? Task.Evidence[0].MeetingTitle : null;
}

public sealed record TodayFollowUps(IReadOnlyList<TodayFollowUpItem> Items, int OverdueCount, int TodayCount, int TomorrowCount,
    int SuggestedDueCount, int SuggestedTotal, bool HasSelf)
{
    public static readonly TodayFollowUps Empty = new([], 0, 0, 0, 0, 0, false);

    /// <summary>
    /// Pick what needs the user's attention today: confirmed items that are overdue, due today or tomorrow,
    /// and unconfirmed suggestions whose proposed deadline is today or already passed.
    /// </summary>
    public static TodayFollowUps From(FollowUpCenter center, DateTimeOffset nowUtc, int limit = 6)
    {
        var zone = MeetingTime.GetTimeZone(center.Settings.TimeZoneId);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime);
        int Offset(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime).DayNumber - today.DayNumber;
        string Label(DateTimeOffset at, int offset)
        {
            var local = TimeZoneInfo.ConvertTime(at, zone);
            return offset switch
            {
                < 0 => $"逾期 {-offset} 天",
                0 => at <= nowUtc ? $"今天 {local:HH:mm} 已到期" : $"今天 {local:HH:mm}",
                1 => $"明天 {local:HH:mm}",
                _ => $"{local:M月d日}"
            };
        }

        var open = center.Tasks.Where(task => task.State == FollowUpTaskState.Open)
            .Select(task => (Task: task, At: Effective(task)))
            .Where(item => item.At is not null)
            .Select(item => (item.Task, At: item.At!.Value, Offset: Offset(item.At.Value)))
            .Where(item => item.Offset <= 1)
            .OrderBy(item => item.At)
            .Select(item => new TodayFollowUpItem(item.Task, TodayFollowUpKind.Open, item.At, item.Offset, Label(item.At, item.Offset)))
            .ToArray();
        var suggestions = center.Tasks.Where(task => task.State == FollowUpTaskState.Suggested).ToArray();
        var suggestedDue = suggestions
            .Where(task => task.ProposedDeadline?.DueUtc is not null)
            .Select(task => (Task: task, At: task.ProposedDeadline!.DueUtc!.Value))
            .Select(item => (item.Task, item.At, Offset: Offset(item.At)))
            .Where(item => item.Offset <= 0)
            .OrderBy(item => item.At)
            .Select(item => new TodayFollowUpItem(item.Task, TodayFollowUpKind.Suggested, item.At, item.Offset,
                "待确认 · " + Label(item.At, item.Offset) + (item.Task.ProposedDeadline!.IsTentative ? "（暂定）" : "")))
            .ToArray();
        var items = open.Concat(suggestedDue).Take(Math.Max(0, limit)).ToArray();
        return new(items, open.Count(item => item.DayOffset < 0), open.Count(item => item.DayOffset == 0),
            open.Count(item => item.DayOffset == 1), suggestedDue.Length, suggestions.Length, center.Settings.SelfPersonId is not null);
    }

    private static DateTimeOffset? Effective(FollowUpTask task) =>
        task.SnoozedUntilUtc is { } snoozed && (task.DueUtc is null || snoozed > task.DueUtc) ? snoozed : task.DueUtc;

    public string Summary()
    {
        if (!HasSelf) return "尚未选择本人档案";
        var parts = new List<string>();
        if (OverdueCount > 0) parts.Add($"逾期 {OverdueCount}");
        if (TodayCount > 0) parts.Add($"今天 {TodayCount}");
        if (TomorrowCount > 0) parts.Add($"明天 {TomorrowCount}");
        if (SuggestedTotal > 0) parts.Add($"待确认 {SuggestedTotal}");
        return parts.Count == 0 ? "今天和明天没有到期事项" : string.Join(" · ", parts);
    }
}
