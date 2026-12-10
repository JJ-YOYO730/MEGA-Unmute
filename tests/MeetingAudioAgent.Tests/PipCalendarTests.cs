using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Tests;

public sealed class PipCalendarTests
{
    [Theory]
    [InlineData(2026, 11, 30, PipAccessory.None)]
    [InlineData(2026, 12, 1, PipAccessory.Scarf)]
    [InlineData(2026, 12, 19, PipAccessory.Scarf)]
    [InlineData(2026, 12, 20, PipAccessory.Scarf | PipAccessory.Hat)]
    [InlineData(2027, 1, 3, PipAccessory.Scarf | PipAccessory.Hat)]
    [InlineData(2027, 1, 4, PipAccessory.Scarf)]
    [InlineData(2027, 2, 28, PipAccessory.Scarf)]
    [InlineData(2027, 3, 1, PipAccessory.None)]
    [InlineData(2026, 7, 15, PipAccessory.None)]
    public void Accessories_follow_the_season(int year, int month, int day, PipAccessory expected) =>
        Assert.Equal(expected, PipCalendar.AccessoriesOn(new DateOnly(year, month, day)));

    [Theory]
    [InlineData(20, 59, false)]
    [InlineData(21, 0, true)]
    [InlineData(2, 30, true)]
    [InlineData(5, 59, true)]
    [InlineData(6, 0, false)]
    public void Late_hours_run_from_nine_at_night_to_six(int hour, int minute, bool expected) =>
        Assert.Equal(expected, PipCalendar.IsLateHour(new TimeOnly(hour, minute)));

    [Fact]
    public void Weekend_does_not_break_a_workday_streak()
    {
        // Wed 2026-12-02 … Tue 2026-12-08, skipping the weekend: five working days in a row.
        var days = new[] { "2026-12-02", "2026-12-03", "2026-12-04", "2026-12-07", "2026-12-08" }.Select(DateOnly.Parse);
        Assert.Equal(5, PipCalendar.LongestWorkdayStreak(days));
    }

    [Fact]
    public void A_missed_workday_restarts_the_streak()
    {
        var days = new[] { "2026-12-01", "2026-12-02", "2026-12-04", "2026-12-04", "2026-12-05", "2026-12-07" }.Select(DateOnly.Parse);
        // 12-03 is missing; 12-05 is a Saturday and neither counts nor breaks: 12-04 → 12-07 is a run of two.
        Assert.Equal(2, PipCalendar.LongestWorkdayStreak(days));
        Assert.Equal(0, PipCalendar.LongestWorkdayStreak([]));
    }

    [Theory]
    [InlineData("那就这么定，周四上线。", true)]
    [InlineData("这个方案我们今天拍板。", true)]
    [InlineData("预算已经敲定了。", true)]
    [InlineData("那就定了，按刚才说的来。", true)]
    [InlineData("不错，就这么办。", true)]
    [InlineData("这个还没定下来。", false)]
    [InlineData("先别拍板，再看看数据。", false)]
    [InlineData("还没有确定下来。", false)]
    [InlineData("我们下周再讨论。", false)]
    [InlineData("", false)]
    public void Decision_cues_skip_negated_phrases(string text, bool expected) =>
        Assert.Equal(expected, DecisionCue.IsMatch(text));
}
