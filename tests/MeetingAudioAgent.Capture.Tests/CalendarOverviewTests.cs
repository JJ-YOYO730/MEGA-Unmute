using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Calendar;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class CalendarOverviewTests
{
    private static readonly TimeSpan ShanghaiOffset = TimeSpan.FromHours(8);
    private static readonly TimeZoneInfo Shanghai = TimeZoneInfo.CreateCustomTimeZone("Shanghai fixture", ShanghaiOffset, "Shanghai fixture", "Shanghai fixture");
    private static readonly TimeZoneInfo Western = TimeZoneInfo.CreateCustomTimeZone("Western fixture", TimeSpan.FromHours(-8), "Western fixture", "Western fixture");

    [Fact]
    public void MarksFloatingAllDayDatesAndExcludesMidnightEndForTimedEvents()
    {
        var snapshot = new CalendarSnapshot([
            new(CalendarProvider.Feishu, "two-days", "全日安排", At(25, 0), At(27, 0), AllDay: true),
            new(CalendarProvider.DingTalk, "through-midnight", "晚间会议", At(27, 22), At(28, 0))], [], []);
        var recorded = new DateOnly[] { new(2026, 11, 24) };

        Assert.Equal(new[] { new DateOnly(2026, 11, 24), new(2026, 11, 25), new(2026, 11, 26), new(2026, 11, 27) },
            CalendarOverview.MergeMarkedDates(recorded, snapshot, new(2026, 11, 1), Shanghai, CancellationToken.None));
        var agenda = CalendarOverview.Build(snapshot, new(2026, 11, 25), Western, _ => false, At(25, 8));
        Assert.Equal("全天", Assert.Single(agenda.Rows).Start);
    }

    [Fact]
    public void ProjectsOngoingTimedEventsInsideTheSelectedDay()
    {
        var snapshot = new CalendarSnapshot([
            new(CalendarProvider.WeCom, "overnight", "交接", At(24, 23), At(25, 2))], [], []);

        var first = Assert.Single(CalendarOverview.Build(snapshot, new(2026, 11, 24), Shanghai, _ => false, At(23, 0)).Rows);
        Assert.Equal(("23:00", "24:00"), (first.Start, first.End));
        var second = Assert.Single(CalendarOverview.Build(snapshot, new(2026, 11, 25), Shanghai, _ => false, At(23, 0)).Rows);
        Assert.Equal(("00:00", "02:00"), (second.Start, second.End));
        Assert.Equal("企业微信", second.Provider);
    }

    [Fact]
    public void SeparatesPausedCopiesFromFailedTargetsAndHidesRawErrors()
    {
        var source = new CalendarEvent(CalendarProvider.Feishu, "series", "项目评审", At(25, 14), At(25, 15), RecurrenceId: "instance");
        var copy = new CalendarBusyCopy(source.Provider, CalendarSyncEngine.GetSourceId(source), CalendarProvider.DingTalk,
            "sample-copy", "https://example.invalid/item.ics", source.Start, source.End, false, "忙碌 · 飞书");
        var snapshot = new CalendarSnapshot([source], [new(CalendarProvider.WeCom, At(24, 14), "detail", "write detail")], [copy]);

        var agenda = CalendarOverview.Build(snapshot, new(2026, 11, 25), Shanghai, target => target == CalendarProvider.WeCom, At(25, 10));
        Assert.Equal("部分平台读取失败，日程可能未更新。", agenda.Notice);
        Assert.Collection(Assert.Single(agenda.Rows).Targets,
            target => Assert.Equal(new CalendarAgendaCopyRow("钉钉", "已暂停，保留占位"), target),
            target => Assert.Equal(new CalendarAgendaCopyRow("企业微信", "暂未同步"), target));
    }

    private static DateTimeOffset At(int day, int hour) => new(2026, 11, day, hour, 0, 0, ShanghaiOffset);
}
