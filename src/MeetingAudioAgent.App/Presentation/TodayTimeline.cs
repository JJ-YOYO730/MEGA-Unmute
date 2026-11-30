using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App.Presentation;

internal sealed record TodayTimelineRow(MeetingSummary Meeting, int SegmentCount, IReadOnlyList<MeetingSummary> Children)
{
    internal static IReadOnlyList<TodayTimelineRow> Collapse(IReadOnlyList<MeetingSummary> dayMeetings,
        IReadOnlyDictionary<Guid, RecordingSummary> recordings)
    {
        var visible = dayMeetings.ToDictionary(m => m.Id);
        var parents = new Dictionary<Guid, TodayTimelineRow>();
        var folded = new HashSet<Guid>();
        foreach (var meeting in dayMeetings)
        {
            if (recordings.GetValueOrDefault(meeting.Id)?.SegmentRecordingIds is not { Count: > 0 } segments) continue;
            var children = segments.Distinct().Where(id => id != meeting.Id && visible.ContainsKey(id))
                .Select(id => visible[id]).ToArray();
            if (children.Length == 0) continue;
            parents.Add(meeting.Id, new(meeting, segments.Count, children));
            folded.UnionWith(children.Select(child => child.Id));
        }
        return dayMeetings.Where(m => !folded.Contains(m.Id) || parents.ContainsKey(m.Id))
            .Select(m => parents.GetValueOrDefault(m.Id) ?? new TodayTimelineRow(m, 0, [])).ToArray();
    }
}

internal sealed class TodayDaySelection(DateOnly today)
{
    internal DateOnly Day { get; private set; } = today;
    internal DateOnly Today { get; private set; } = today;
    private bool _followingToday = true;

    internal void Select(DateOnly day, DateOnly currentToday)
    {
        Today = currentToday;
        Day = day;
        _followingToday = day == currentToday;
    }

    internal bool Observe(DateOnly currentToday)
    {
        if (Today == currentToday) return false;
        Today = currentToday;
        if (_followingToday) Day = currentToday;
        return true;
    }
}
