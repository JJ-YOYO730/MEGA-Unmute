using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

/// <summary>One meeting on a project timeline, with what was decided there (from the minutes).</summary>
public sealed record TimelineMeeting(Guid MeetingId, string Title, DateTimeOffset? StartUtc, IReadOnlyList<string> Decisions);

/// <summary>Meetings that share a project or recurring topic, oldest first.</summary>
public sealed record ProjectTimeline(string Label, IReadOnlyList<TimelineMeeting> Meetings)
{
    public DateTimeOffset? LatestUtc => Meetings.LastOrDefault()?.StartUtc;
}

/// <summary>A light-hearted line from the week, picked from sentences where people laughed.</summary>
public sealed record WeeklyQuote(Guid MeetingId, string MeetingTitle, string Speaker, string Text, long? StartMs);

public sealed partial class FollowUpService
{
    private const int TimelineDecisionLimit = 3;

    /// <summary>Topics and hand-set projects that span two or more meetings, newest activity first.</summary>
    public Task<IReadOnlyList<ProjectTimeline>> ReadProjectTimelinesAsync(CancellationToken ct = default) => Task.Run(async () =>
    {
        var deleted = DeletedMeetingIds();
        var meetings = (await getSummaries(ct).ConfigureAwait(false))
            .Where(meeting => !deleted.Contains(meeting.Id) && meeting.StartUtc is not null && meeting.HasMinutes).ToArray();
        var projects = repository.Read(db => db.Projects(), EmptyProjects);
        var topics = MeetingTopics.Find(meetings.Select(meeting => (meeting.Id, meeting.Title)), projects);
        var needed = meetings.Where(meeting => meeting.MayHaveDecisionEvidence
            && topics.Any(topic => topic.MeetingIds.Contains(meeting.Id))).ToArray();
        var decisions = new Dictionary<Guid, IReadOnlyList<string>>();
        foreach (var source in await LoadMeetingsAsync(needed, ct).ConfigureAwait(false))
            decisions[source.Meeting.Id] = source.Provisional ? []
                : (source.Version?.Artifact.Auxiliary.DecisionEvidence ?? []).Select(point => point.Text.Trim())
                    .Where(text => text.Length > 0).Take(TimelineDecisionLimit).ToArray();
        var byId = meetings.ToDictionary(meeting => meeting.Id);
        return (IReadOnlyList<ProjectTimeline>)topics
            .Select(topic => new ProjectTimeline(topic.Label, topic.MeetingIds.Where(byId.ContainsKey).Select(id => byId[id])
                .DistinctBy(meeting => meeting.Id).OrderBy(meeting => meeting.StartUtc)
                .Select(meeting => new TimelineMeeting(meeting.Id, meeting.Title, meeting.StartUtc, decisions.GetValueOrDefault(meeting.Id, [])))
                .ToArray()))
            .Where(timeline => timeline.Meetings.Count >= 2)
            .OrderByDescending(timeline => timeline.LatestUtc).ToArray();
    }, ct);

    /// <summary>Up to three sentences from the week where someone laughed, each from a different meeting where possible.</summary>
    public Task<IReadOnlyList<WeeklyQuote>> ReadWeeklyQuotesAsync(DateOnly week, CancellationToken ct = default) => Task.Run(async () =>
    {
        var profile = repository.Read(db => db.Settings() ?? defaults, () => defaults);
        var zone = MeetingTime.GetTimeZone(profile.TimeZoneId);
        var (first, last) = WeekWindow(WeekStart(week), zone, UtcNow);
        var deleted = DeletedMeetingIds();
        var meetings = (await getSummaries(ct).ConfigureAwait(false))
            .Where(meeting => !deleted.Contains(meeting.Id) && meeting.StartUtc >= first && meeting.StartUtc <= last).ToArray();
        var quotes = new List<WeeklyQuote>();
        foreach (var source in await LoadMeetingsAsync(meetings, ct).ConfigureAwait(false))
        {
            var lines = source.Source.Lines.Where(line => line.ReliableTiming && line.StartMs is not null && line.EndMs is not null).ToArray();
            var stamps = TranscriptStamps.For(lines.Select(line =>
                new StampLine(line.Text, line.Speaker, line.StartMs!.Value, line.EndMs!.Value)).ToArray());
            for (var i = 0; i < lines.Length; i++)
            {
                if (!stamps[i].HasFlag(TranscriptStamp.Laugh)) continue;
                // The joke is usually the sentence before the laugh.
                var line = i > 0 && LaughOnly(lines[i].Text) ? lines[i - 1] : lines[i];
                var text = line.Text.Trim();
                if (text.Length is < 6 or > 70) continue;
                quotes.Add(new(source.Meeting.Id, source.Meeting.Title, line.Speaker, text, line.StartMs));
            }
        }
        return (IReadOnlyList<WeeklyQuote>)quotes.GroupBy(quote => quote.MeetingId)
            .SelectMany(group => group.Select((quote, rank) => (quote, rank)))
            .OrderBy(item => item.rank).ThenBy(item => Math.Abs(item.quote.Text.Length - 24)).Select(item => item.quote)
            .DistinctBy(quote => quote.Text).Take(3).ToArray();
    }, ct);

    /// <summary>What was decided in one meeting, for the "上次聊到" line on a person's card.</summary>
    public async Task<IReadOnlyList<string>> ReadMeetingDecisionsAsync(Guid meetingId, CancellationToken ct = default)
    {
        var meeting = (await getSummaries(ct).ConfigureAwait(false)).FirstOrDefault(item => item.Id == meetingId);
        if (meeting is null || DeletedMeetingIds().Contains(meetingId)) return [];
        var source = (await LoadMeetingsAsync([meeting], ct).ConfigureAwait(false)).FirstOrDefault();
        return source is null || source.Provisional ? []
            : (source.Version?.Artifact.Auxiliary.DecisionEvidence ?? []).Select(point => point.Text.Trim())
                .Where(text => text.Length > 0).Take(2).ToArray();
    }

    private static bool LaughOnly(string text) =>
        text.Trim(' ', '，', '。', '！', '!', '、', '（', '）', '(', ')').Replace("哈", "").Replace("笑", "").Replace("呵", "").Length <= 1;
}
