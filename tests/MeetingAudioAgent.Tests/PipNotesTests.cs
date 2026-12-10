using MeetingAudioAgent.Core.Assistant;

namespace MeetingAudioAgent.Tests;

public sealed class PipNotesTests
{
    private static (Guid, string) M(string title) => (Guid.NewGuid(), title);

    [Fact]
    public void Topics_come_from_codes_and_recurring_phrases()
    {
        var topics = MeetingTopics.Find([
            M("1234/5678 平台数据迁移范围"), M("5678 系统架构与监控"), M("CRM 数据迁移方案与 API/SDK"),
            M("数据迁移用例覆盖"), M("SDK 可支持接口数量"), M("培训日期与时长"), M("数据迁移排期计划")
        ]);
        var labels = topics.Select(topic => topic.Label).ToArray();
        Assert.Contains("数据迁移", labels);
        Assert.Contains("5678", labels);
        Assert.Contains("SDK", labels);
        Assert.DoesNotContain("据迁移范", labels);
        Assert.DoesNotContain("培训日期", labels);
    }

    [Fact]
    public void A_title_imported_twice_does_not_make_a_topic()
    {
        Assert.Empty(MeetingTopics.Find([M("公司业务与价值观"), M("公司业务与价值观"), M("公司业务与价值观")]));
    }

    [Fact]
    public void Hand_set_projects_come_first()
    {
        var first = Guid.NewGuid();
        var topics = MeetingTopics.Find([(first, "周会"), M("周会")], new Dictionary<Guid, string> { [first] = "示例项目 A1" });
        Assert.Equal("示例项目 A1", topics[0].Label);
    }

    private static FollowUpTask Task(string title, DateTimeOffset? due, FollowUpDirection direction = FollowUpDirection.Promised,
        FollowUpTaskState state = FollowUpTaskState.Open) =>
        new(Guid.NewGuid().ToString("N"), Guid.Empty, title, null, null, direction, state, null, due, null, null, []);

    [Fact]
    public void Next_promise_is_my_open_one_due_soonest_within_two_days()
    {
        var now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
        var tasks = new[]
        {
            Task("下周的事", now.AddDays(5)),
            Task("等别人", now.AddHours(1), FollowUpDirection.Waiting),
            Task("已完成", now.AddHours(1), state: FollowUpTaskState.Completed),
            Task("明天交报价", now.AddHours(20)),
            Task("昨天就该回", now.AddHours(-20)),
        };
        Assert.Equal("昨天就该回", PipNotes.NextPromise(tasks, now)!.Title);
        Assert.Null(PipNotes.NextPromise([tasks[0]], now));
    }

    [Fact]
    public void Due_labels_read_naturally()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("cn", TimeSpan.FromHours(8), "cn", "cn");
        var now = new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.FromHours(8)); // Wednesday
        Assert.Equal("今天 18:00", PipNotes.DueLabel(now.AddHours(9), now, zone));
        Assert.Equal("明天", PipNotes.DueLabel(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.FromHours(8)), now, zone));
        Assert.Equal("周五 10:00", PipNotes.DueLabel(new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.FromHours(8)), now, zone));
        Assert.Equal("已过期 2 天", PipNotes.DueLabel(now.AddDays(-2), now, zone));
    }

    [Fact]
    public void Rhythm_notices_the_weekday_with_the_longest_meetings()
    {
        var today = new DateOnly(2026, 12, 7); // Monday: no week-over-week comparison yet
        var meetings = new List<RhythmMeeting>();
        for (var week = 1; week <= 4; week++)
        {
            var monday = today.AddDays(-7 * week).ToDateTime(new TimeOnly(10, 0));
            meetings.Add(new(monday, 30 * 60_000));
            meetings.Add(new(monday.AddDays(2), 80 * 60_000)); // Wednesday
            meetings.Add(new(monday.AddDays(4), 25 * 60_000));
        }
        Assert.Equal("你周三的会通常最长，平均 80 分钟。", PipNotes.Rhythm(meetings, today));
        Assert.Null(PipNotes.Rhythm(meetings.Take(3).ToArray(), today));
    }

    [Fact]
    public void Sticker_levels_brighten_at_two_five_and_ten_meetings()
    {
        Assert.Equal([0, 1, 1, 2, 3], new[] { 1, 2, 4, 5, 12 }.Select(TopicSticker.LevelFor));
    }
}
