using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

internal static partial class CompanionRules
{
    internal static DateTimeOffset Local(DateTimeOffset utc, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(utc, zone);
    internal static DateOnly Day(DateTimeOffset utc, TimeZoneInfo zone) => DateOnly.FromDateTime(Local(utc, zone).DateTime);
    internal static bool IsWorkday(DateOnly day) => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    internal static DateTimeOffset At(DateOnly day, TimeOnly time, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(time);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    internal static DateTimeOffset? QuietUntil(CompanionSettings settings, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (settings.QuietStart is not { } start || settings.QuietEnd is not { } end) return null;
        var time = TimeOnly.FromDateTime(Local(now, zone).DateTime);
        var crossesMidnight = start > end;
        if (crossesMidnight ? time < start && time >= end : time < start || time >= end) return null;
        var date = Day(now, zone);
        return At(crossesMidnight && time >= start ? date.AddDays(1) : date, end, zone);
    }

    internal static DateTimeOffset NextWrapUp(CompanionSettings settings, DateTimeOffset now, TimeZoneInfo zone, bool weekdaysOnly = true)
    {
        var day = Day(now, zone);
        while (weekdaysOnly && !IsWorkday(day) || At(day, settings.WrapUpTime, zone) <= now) day = day.AddDays(1);
        return At(day, settings.WrapUpTime, zone);
    }

    internal static bool HasQuote(FollowUpEvidence item) => item.SourceAvailable && item.MeetingId != Guid.Empty
        && item.UtteranceId != Guid.Empty && !string.IsNullOrWhiteSpace(item.OriginalText)
        && (item.SpokenAt.HasValue || item.StartMs is >= 0 || item.MeetingStartUtc.HasValue);

    internal static FollowUpEvidence[] Quotes(IEnumerable<FollowUpEvidence> items) =>
        items.Where(HasQuote).DistinctBy(item => (item.MeetingId, item.UtteranceId)).ToArray();

    internal static string? Question(FollowUpTask task, FollowUpMeetingEvidence source, FollowUpSettings settings)
    {
        var evidence = Quotes(task.Evidence);
        if (evidence.Length == 0) return null;
        var reasons = new List<string>();
        if (task.Direction is null || FollowUpEvidenceAnalysis.IsUnresolvedOwner(task.Owner))
            reasons.Add("这条的负责人还没确定");
        var firstPerson = evidence.Where(item => FollowUpEvidenceAnalysis.IsCommitment(item.OriginalText))
            .SelectMany(item => source.Resolve([item.LineId])).ToArray();
        if (task.Direction != FollowUpDirection.Waiting && firstPerson.Length > 0
            && !firstPerson.Any(line => FollowUpEvidenceAnalysis.IsManual(line) && FollowUpEvidenceAnalysis.PersonOf(line) == task.SelfPersonId))
            reasons.Add("原话里的「我」还没认定为你");
        if (task.ProposedDeadline?.DueUtc is null && evidence.Any(item => HasUnresolvedRelativeDate(item.OriginalText, task, source, settings)))
            reasons.Add("原话里的时间还不能定到具体日期");
        return reasons.Count == 0 ? null : string.Join("。", reasons) + "。";
    }

    private static bool HasUnresolvedRelativeDate(string text, FollowUpTask task, FollowUpMeetingEvidence source, FollowUpSettings settings)
    {
        if (!RelativeDate().IsMatch(text)) return false;
        var parsed = task.ProposedDeadline ?? FollowUpDeadlineResolver.Resolve(FollowUpDeadlineResolver.ExtractRaw(text),
            source.Source.StartUtc, source.Source.TimeZoneId, settings.DefaultDueTime);
        return parsed?.DueUtc is null;
    }

    internal static DateTimeOffset? SuggestedDue(FollowUpTask task) =>
        task.ProposedDeadline is { IsTentative: false } deadline ? deadline.DueUtc : null;

    internal static bool Overdue(FollowUpTask task, DateTimeOffset now) => task.State == FollowUpTaskState.Open
        && !(task.SnoozedUntilUtc > now) && task.DueUtc is { } due && due <= now;

    internal static CompanionFact TaskFact(FollowUpTask task, DateTimeOffset? time = null) =>
        new("task:" + task.Id, task.Title, time ?? task.Evidence.FirstOrDefault()?.SpokenAt
            ?? task.Evidence.FirstOrDefault()?.MeetingStartUtc, task.Evidence.FirstOrDefault()?.MeetingId, Quotes(task.Evidence), task.State);

    internal static CompanionFact MeetingFact(MeetingSummary meeting, IReadOnlyList<FollowUpEvidence> evidence) =>
        new("meeting:" + meeting.Id.ToString("N"), meeting.Title, meeting.StartUtc, meeting.Id, evidence);

    internal static string CardId(CompanionKind kind, Guid? self, string source) =>
        ((int)kind).ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + (self ?? Guid.Empty).ToString("N") + ":" + source;

    internal static DateTimeOffset? MeetingEnd(MeetingSummary meeting)
    {
        if (meeting.EndUtc.HasValue) return meeting.EndUtc;
        if (meeting.StartUtc is not { } start || meeting.DurationMs is not > 0) return null;
        var remaining = (DateTimeOffset.MaxValue.UtcTicks - start.UtcTicks) / TimeSpan.TicksPerMillisecond;
        return meeting.DurationMs.Value <= remaining ? start.ToUniversalTime().AddMilliseconds(meeting.DurationMs.Value) : null;
    }

    [GeneratedRegex(@"下(?:个)?(?:周|星期|礼拜)|本周|这周|周末|大后天|后天|明天|今天|回头|改天|找个时间|稍后|晚些|过[几两二]天|过段时间|以后", RegexOptions.CultureInvariant)]
    private static partial Regex RelativeDate();
}
