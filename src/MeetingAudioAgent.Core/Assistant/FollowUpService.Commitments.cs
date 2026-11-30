using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

public sealed partial class FollowUpService
{
    private static FollowUpTask RecordCommitmentActivity(FollowUpTask before, FollowUpTask after,
        DateTimeOffset now, FollowUpEvidence? evidence)
    {
        var kind = (before.State, after.State) switch
        {
            (FollowUpTaskState.Suggested, FollowUpTaskState.Open) => CommitmentEventKind.Accepted,
            (FollowUpTaskState.Open, FollowUpTaskState.Open) when before.DueUtc != after.DueUtc => CommitmentEventKind.Rescheduled,
            (FollowUpTaskState.Open, FollowUpTaskState.Completed) => CommitmentEventKind.Completed,
            (_, FollowUpTaskState.Archived) when before.State != after.State => CommitmentEventKind.Archived,
            (FollowUpTaskState.Completed or FollowUpTaskState.Archived, FollowUpTaskState.Open) => CommitmentEventKind.Reopened,
            _ => (CommitmentEventKind?)null
        };
        return kind is { } value
            ? after with { Activities = [.. before.Activities, new(value, now, after.DueUtc, after.Direction, evidence)] }
            : after;
    }

    public Task<CommitmentTimeline> ReadCommitmentTimelineAsync(string id, CancellationToken ct = default) =>
        Task.Run(() => ReadCommitmentTimelineCoreAsync(id, ct), ct);

    private async Task<CommitmentTimeline> ReadCommitmentTimelineCoreAsync(string id, CancellationToken ct)
    {
        var (settings, stored, reminders) = repository.Read(db =>
        {
            var profile = db.Settings() ?? defaults;
            var tasks = ReadCommitmentHistory(db, profile.SelfPersonId, DateTimeOffset.MinValue);
            return (profile, tasks, tasks.Any(item => item.Task.Id == id) ? db.ReminderHistory(id) : []);
        }, () => (defaults, Array.Empty<WeeklyTaskHistory>(), Array.Empty<(DateTimeOffset At, DateTimeOffset Due)>()));
        var item = stored.FirstOrDefault(candidate => candidate.Task.Id == id);
        if (item is null) return new([], null);

        var deleted = DeletedMeetingIds();
        var people = await voice.GetPersonsAsync(ct).ConfigureAwait(false);
        var zone = MeetingTime.GetTimeZone(settings.TimeZoneId);
        var origin = item.Task.Evidence.FirstOrDefault();
        var mentioned = Array.Empty<FollowUpEvidence>();
        if (origin is not null && OriginTime(item.Task).HasValue)
        {
            var candidates = (await getSummaries(ct).ConfigureAwait(false)).Where(summary =>
                IsMentionWindow(item.Task, summary, UtcNow) && !deleted.Contains(summary.Id)).ToArray();
            var sources = await LoadMeetingsAsync(candidates, ct).ConfigureAwait(false);
            var commitments = stored.Select(history => history.Task).ToArray();
            mentioned = sources.SelectMany(source => FindCommitmentMentions(source, commitments, people, UtcNow))
                .Where(match => match.Task.Id == id).Select(match => match.Evidence)
                .OrderBy(item => item.MeetingStartUtc).ToArray();
        }

        FollowUpEvidence? Visible(FollowUpEvidence? evidence) => evidence is not null && deleted.Contains(evidence.MeetingId)
            ? DeletedEvidence(evidence) : evidence;
        var actor = people.FirstOrDefault(person => person.Id == item.Task.SelfPersonId)?.Name ?? "我";
        var events = new List<CommitmentEvent>();
        if (origin is not null) events.Add(new(CommitmentEventKind.Origin, origin.SpokenAt ?? origin.MeetingStartUtc, origin.Speaker, null, Visible(origin)));
        events.AddRange(item.Activities.Select(change => new CommitmentEvent(change.Kind, change.AtUtc, actor,
            change.DueUtc, Visible(change.Evidence ?? origin))));
        events.AddRange(reminders.Select(reminder => new CommitmentEvent(CommitmentEventKind.Reminded,
            reminder.At, null, reminder.Due, Visible(origin))));
        events.AddRange(mentioned.Select(line => new CommitmentEvent(CommitmentEventKind.Mentioned,
            line.SpokenAt ?? line.MeetingStartUtc, line.Speaker, null, line)));
        var second = mentioned.FirstOrDefault();
        return new(events.OrderBy(entry => entry.Kind != CommitmentEventKind.Origin).ThenBy(entry => entry.AtUtc).ToArray(),
            second is not null && origin is not null && !deleted.Contains(origin.MeetingId)
                ? SecondMentionText(origin, second, zone, UtcNow) : null, item.Task.DisplayTitle);
    }

    internal static WeeklyTaskHistory[] ReadCommitmentHistory(FollowUpRepository.Session db, Guid? person, DateTimeOffset since)
    {
        if (person is not { } id) return [];
        var legacy = db.CompanionTablesExist() ? db.CompanionHistory(id, since).ToLookup(change => change.TaskId) : null;
        return db.Tasks(id).Select(task =>
        {
            var activities = task.Activities.Concat(legacy?[task.Id].Select(change => new CommitmentActivity(
                change.Kind switch
                {
                    CompanionChangeKind.Accepted => CommitmentEventKind.Accepted,
                    CompanionChangeKind.Rescheduled => CommitmentEventKind.Rescheduled,
                    CompanionChangeKind.Completed => CommitmentEventKind.Completed,
                    _ => CommitmentEventKind.Reopened
                }, change.AtUtc, change.AfterDueUtc, task.Direction)) ?? [])
                .DistinctBy(change => (change.Kind, change.AtUtc, change.DueUtc)).OrderBy(change => change.AtUtc).ToArray();
            return new WeeklyTaskHistory(task, activities);
        }).ToArray();
    }

    internal static DateTimeOffset? OriginTime(FollowUpTask task) =>
        task.Evidence.FirstOrDefault() is { } origin ? origin.MeetingStartUtc ?? origin.SpokenAt : null;

    internal static bool IsMentionWindow(FollowUpTask task, MeetingSummary meeting, DateTimeOffset now) =>
        task.State is FollowUpTaskState.Open or FollowUpTaskState.Completed or FollowUpTaskState.Archived
        && task.Evidence.FirstOrDefault() is { SourceMeetingDeleted: false } original && original.MeetingId != meeting.Id
        && OriginTime(task) is { } start && meeting.StartUtc is { } later && later > start && later <= now
        && later - start <= TimeSpan.FromDays(60) && meeting.IsComplete;

    internal static IReadOnlyList<(FollowUpTask Task, FollowUpEvidence Evidence)> FindCommitmentMentions(
        FollowUpMeetingEvidence source, IReadOnlyList<FollowUpTask> tasks, IReadOnlyList<PersonProfile> people, DateTimeOffset now)
    {
        if (!source.Source.IsComplete) return [];
        var candidates = tasks.Where(task => IsMentionWindow(task, source.Meeting, now))
            .Select(task => (Task: task, Anchor: FollowUpEvidenceAnalysis.ActionAnchor(task.SourceAction ?? task.Title),
                People: RelatedPeople(task, people))).Where(item => item.Anchor.Length >= 6 && item.People.Count > 0).ToArray();
        if (candidates.Length == 0) return [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var matches = new List<(FollowUpTask Task, FollowUpEvidence Evidence)>();
        foreach (var line in source.Source.Lines)
        {
            if (!FollowUpEvidenceAnalysis.IsManual(line) || line.RecognitionWarning is not null ||
                FollowUpEvidenceAnalysis.PersonOf(line) is not { } speaker) continue;
            var text = FollowUpEvidenceAnalysis.Normalize(source.Original(line));
            var matched = candidates.Where(candidate => candidate.People.Contains(speaker) &&
                SimilarCommitment(candidate.Anchor, text)).Take(2).ToArray();
            if (matched is [var match] && seen.Add(match.Task.Id))
                matches.Add((match.Task, source.Cite(line, context: true)));
        }
        return matches;
    }

    internal static bool SimilarCommitment(string anchor, string text)
    {
        if (anchor.Length < 6) return false;
        if (text.Contains(anchor, StringComparison.Ordinal)) return true;
        var terms = Enumerable.Range(0, anchor.Length - 2).Select(index => anchor.Substring(index, 3))
            .Distinct(StringComparer.Ordinal).ToArray();
        return terms.Length >= 5 && terms.Count(term => text.Contains(term, StringComparison.Ordinal)) * 100 >= terms.Length * 86;
    }

    private static HashSet<Guid> RelatedPeople(FollowUpTask task, IReadOnlyList<PersonProfile> people)
    {
        var ids = new HashSet<Guid>();
        if (task.Direction == FollowUpDirection.Promised) ids.Add(task.SelfPersonId);
        Add(task.OwnerIdentity, task.Owner);
        Add(task.RecipientIdentity, task.Recipient);
        return ids;

        void Add(string? identity, string? name)
        {
            if (FollowUpEvidenceAnalysis.ParsePerson(identity) is { } id) { ids.Add(id); return; }
            if (string.IsNullOrWhiteSpace(name)) return;
            var matching = people.Where(person => string.Equals(person.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matching is [var person]) ids.Add(person.Id);
        }
    }

    internal static string SecondMentionText(FollowUpEvidence origin, FollowUpEvidence next, TimeZoneInfo zone, DateTimeOffset now)
    {
        var start = TimeZoneInfo.ConvertTime((origin.MeetingStartUtc ?? origin.SpokenAt)!.Value, zone);
        var later = TimeZoneInfo.ConvertTime((next.MeetingStartUtc ?? next.SpokenAt)!.Value, zone);
        var day = later.Date == TimeZoneInfo.ConvertTime(now, zone).Date ? "今天" : $"{later:M月d日}";
        return $"这件事 {start:M月d日} 在「{origin.MeetingTitle}」答应，{day}第二次被提到";
    }
}
