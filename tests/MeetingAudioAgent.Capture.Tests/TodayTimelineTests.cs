using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class TodayTimelineTests
{
    [Fact]
    public void Same_day_parent_folds_only_its_visible_segments_in_recording_order()
    {
        var parent = Meeting("合并录音");
        var first = Meeting("一");
        var second = Meeting("二");
        var parallel = Meeting("同时进行的独立会议");
        var nextDay = Meeting("次日分段");
        var recordings = new Dictionary<Guid, RecordingSummary>
        {
            [parent.Id] = RecordingFor(parent, [first.Id, second.Id, nextDay.Id])
        };

        var rows = TodayTimelineRow.Collapse([second, parallel, parent, first], recordings);

        Assert.Equal(new[] { parallel.Id, parent.Id }, rows.Select(row => row.Meeting.Id));
        Assert.Empty(rows[0].Children);
        Assert.Equal(3, rows[1].SegmentCount);
        Assert.Equal(new[] { first.Id, second.Id }, rows[1].Children.Select(child => child.Id));
    }

    [Fact]
    public void Segments_remain_visible_on_a_day_without_the_parent()
    {
        var parent = Meeting("昨日的合并会议");
        var child = Meeting("今天的分段");
        var rows = TodayTimelineRow.Collapse([child], new Dictionary<Guid, RecordingSummary>
        {
            [parent.Id] = RecordingFor(parent, [child.Id])
        });
        Assert.Equal(child, Assert.Single(rows).Meeting);
        Assert.Empty(rows[0].Children);
    }

    [Fact]
    public void Following_today_advances_across_midnight_and_a_multi_day_resume()
    {
        var day = new DateOnly(2026, 12, 31);
        var selection = new TodayDaySelection(day);
        Assert.False(selection.Observe(day));
        Assert.True(selection.Observe(day.AddDays(1)));
        Assert.Equal(day.AddDays(1), selection.Day);
        Assert.True(selection.Observe(day.AddDays(5)));
        Assert.Equal(day.AddDays(5), selection.Day);
    }

    [Fact]
    public void Browsing_history_refreshes_the_current_date_without_moving_until_today_is_selected()
    {
        var today = new DateOnly(2026, 11, 26);
        var selection = new TodayDaySelection(today);
        selection.Select(today.AddDays(-3), today);
        Assert.True(selection.Observe(today.AddDays(1)));
        Assert.Equal(today.AddDays(1), selection.Today);
        Assert.Equal(today.AddDays(-3), selection.Day);
        selection.Select(selection.Today, selection.Today);
        Assert.True(selection.Observe(today.AddDays(2)));
        Assert.Equal(today.AddDays(2), selection.Day);
    }

    private static MeetingSummary Meeting(string title)
    {
        var start = new DateTimeOffset(2026, 11, 26, 9, 0, 0, TimeSpan.FromHours(8));
        return new(Guid.NewGuid(), title, title, start, start.AddMinutes(10), 600_000, true,
            "", MinutesJobState.Completed, false, true, false, null, null, null, null);
    }

    private static RecordingSummary RecordingFor(MeetingSummary meeting, Guid[] segments) =>
        new(meeting.Id, meeting.Title, RecordingState.Completed, null, null, null, 1, 1, null)
        { SegmentRecordingIds = segments };
}
