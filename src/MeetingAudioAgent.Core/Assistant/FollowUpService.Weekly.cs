using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

public sealed partial class FollowUpService
{
    internal static DateOnly WeekStart(DateOnly day) => day.AddDays(-((int)day.DayOfWeek + 6) % 7);

    internal static DateOnly LastWorkday(DateOnly day, FollowUpSettings profile) =>
        WeekStart(day).AddDays(profile.WeekdaysOnly ? 4 : 6);

    internal static (DateTimeOffset First, DateTimeOffset Last) WeekWindow(DateOnly start, TimeZoneInfo zone, DateTimeOffset now)
    {
        var first = CompanionRules.At(start, TimeOnly.MinValue, zone);
        var end = CompanionRules.At(start.AddDays(7), TimeOnly.MinValue, zone).AddTicks(-1);
        return (first, end < now ? end : now);
    }

    internal string? WeeklyPraise(FollowUpSettings profile, CompanionSettings settings, DateOnly day, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (!settings.WeeklyPraiseEnabled || day != LastWorkday(day, profile)) return null;
        var (first, last) = WeekWindow(WeekStart(day), zone, now);
        var tasks = repository.Read(db => ReadCommitmentHistory(db, profile.SelfPersonId, first), () => []);
        var promises = tasks.Where(item => Added(item, first, last, FollowUpDirection.Promised)).ToArray();
        return promises.Length < 3 ? null : $"这周你答应的 {promises.Length} 件完成了 {promises.Count(item => Completed(item, first, last))} 件";
    }

    public Task<WeeklyReview> ReadWeeklyReviewAsync(DateOnly? week = null, CancellationToken ct = default) =>
        Task.Run(async () => await BuildWeeklyReviewAsync(week, await getSummaries(ct).ConfigureAwait(false), ct).ConfigureAwait(false), ct);

    internal async Task<WeeklyReview> BuildWeeklyReviewAsync(DateOnly? week, IReadOnlyList<MeetingSummary> meetings, CancellationToken ct)
    {
        var (profile, history) = repository.Read(db =>
        {
            var settings = db.Settings() ?? defaults;
            return (settings, ReadCommitmentHistory(db, settings.SelfPersonId, DateTimeOffset.MinValue));
        }, () => (defaults, Array.Empty<WeeklyTaskHistory>()));
        var now = UtcNow;
        var zone = MeetingTime.GetTimeZone(profile.TimeZoneId);
        var current = WeekStart(CompanionRules.Day(now, zone));
        var requested = week.GetValueOrDefault(current);
        var start = requested >= current ? current : WeekStart(requested < current.AddYears(-20) ? current.AddYears(-20) : requested);
        var (first, last) = WeekWindow(start, zone, now);
        var deleted = DeletedMeetingIds();
        var scoped = meetings.Where(meeting => !deleted.Contains(meeting.Id) && meeting.StartUtc is { } at && at >= first
            && at <= last && (CompanionRules.MeetingEnd(meeting) <= last ||
                CompanionRules.MeetingEnd(meeting) is null && meeting.IsComplete)).ToArray();
        var sources = await LoadMeetingsAsync(scoped, ct).ConfigureAwait(false);
        var people = await voice.GetPersonsAsync(ct).ConfigureAwait(false);
        var blocked = history.Select(item =>
        {
            var latest = item.Activities.LastOrDefault(activity => activity.AtUtc <= last);
            var open = latest is { Kind: CommitmentEventKind.Accepted or CommitmentEventKind.Rescheduled or CommitmentEventKind.Reopened }
                || latest is null && item.Task.UpdatedAtUtc <= last && item.Task.State == FollowUpTaskState.Open;
            var due = item.Task.UpdatedAtUtc <= last ? item.Task.DueUtc : latest?.DueUtc;
            var moves = item.Activities.Count(activity => activity.Kind == CommitmentEventKind.Rescheduled && activity.AtUtc <= last);
            var overdue = due < last && (due >= first || start == current);
            return (item.Task, Due: due, Moves: moves, Overdue: overdue, Open: open);
        }).Where(item => item.Open && (item.Overdue || item.Moves >= 2) &&
            (start == current || item.Task.Activities.Any(eventItem => eventItem.AtUtc >= first && eventItem.AtUtc <= last) || item.Overdue))
            .OrderByDescending(item => item.Overdue).ThenByDescending(item => item.Moves).ThenBy(item => item.Due)
            .Take(3).Select(item => new WeeklyReviewFact(item.Task.DisplayTitle + (item.Overdue ? " · 已逾期" : $" · 已改期 {item.Moves} 次"),
                item.Moves, item.Task.Evidence.Where(line => !deleted.Contains(line.MeetingId)).Take(1).ToArray())).ToArray();
        return new(start, start.AddDays(6), scoped.Length, history.Count(item => Added(item, first, last)),
            history.Count(item => Completed(item, first, last)), WeeklyTopics(sources), blocked,
            WeeklyPeople(sources, people, profile.SelfPersonId));
    }

    internal static bool Added(WeeklyTaskHistory item, DateTimeOffset first, DateTimeOffset last, FollowUpDirection? direction = null) =>
        item.Activities.Any(change => change.Kind == CommitmentEventKind.Accepted && change.AtUtc >= first && change.AtUtc <= last &&
            (direction is null || direction == change.Direction));

    internal static bool Completed(WeeklyTaskHistory item, DateTimeOffset first, DateTimeOffset last) =>
        item.Activities.LastOrDefault(change => change.AtUtc <= last &&
            change.Kind is CommitmentEventKind.Completed or CommitmentEventKind.Reopened or CommitmentEventKind.Accepted)
        is { Kind: CommitmentEventKind.Completed } complete && complete.AtUtc >= first;

    private static WeeklyReviewFact[] WeeklyTopics(IReadOnlyList<FollowUpMeetingEvidence> sources)
    {
        var clusters = new List<(string Text, string Key, List<FollowUpEvidence> Evidence)>();
        foreach (var source in sources.Where(item => item.Version is not null).OrderByDescending(item => item.Meeting.StartUtc))
        {
            var title = source.Meeting.Title.Trim();
            var points = source.Version!.Artifact.Auxiliary.Highlights.Take(4)
                .Select(point => (point.Text, Line: source.Resolve(point.LineIds).FirstOrDefault())).ToList();
            var line = points.FirstOrDefault(point => point.Line is not null).Line ?? source.Source.Lines.FirstOrDefault();
            if (line is not null) points.Insert(0, (title, line));
            foreach (var (text, reference) in points)
            {
                var key = FollowUpEvidenceAnalysis.Normalize(text);
                if (key.Length < 4) continue;
                var evidence = reference is null ? MeetingLink(source.Meeting) : source.Cite(reference);
                var matching = clusters.FindIndex(cluster => cluster.Key == key
                    || SimilarCommitment(cluster.Key, key) && SimilarCommitment(key, cluster.Key));
                if (matching < 0) clusters.Add((text.Length > 65 ? text[..64] + "…" : text, key, [evidence]));
                else if (!clusters[matching].Evidence.Any(item => item.MeetingId == evidence.MeetingId))
                    clusters[matching].Evidence.Add(evidence);
            }
        }
        return clusters.OrderByDescending(cluster => cluster.Evidence.Count).Take(3)
            .Select(cluster => new WeeklyReviewFact(cluster.Text, cluster.Evidence.Count, cluster.Evidence.Take(3).ToArray())).ToArray();
    }

    private static WeeklyReviewFact[] WeeklyPeople(IReadOnlyList<FollowUpMeetingEvidence> sources,
        IReadOnlyList<PersonProfile> people, Guid? self)
    {
        var names = people.ToDictionary(person => person.Id, person => person.Name);
        return sources.SelectMany(source => source.Source.Lines.Where(FollowUpEvidenceAnalysis.IsManual)
            .Select(line => (Id: FollowUpEvidenceAnalysis.PersonOf(line), Line: line))
            .Where(item => item.Id.HasValue && item.Id != self && names.ContainsKey(item.Id.Value))
            .DistinctBy(item => item.Id).Select(item => (Name: names[item.Id!.Value], Id: item.Id.Value, Evidence: source.Cite(item.Line))))
            .GroupBy(item => item.Id).OrderByDescending(group => group.Count()).ThenBy(group => group.First().Name, StringComparer.Ordinal)
            .Take(3).Select(group => new WeeklyReviewFact(group.First().Name, group.Count(),
                group.Select(item => item.Evidence).Take(3).ToArray())).ToArray();
    }

    private static FollowUpEvidence MeetingLink(MeetingSummary meeting) =>
        new(meeting.Id, meeting.Title, "", Guid.Empty, "", "", null, null) { MeetingStartUtc = meeting.StartUtc, SourceAvailable = false };
}
