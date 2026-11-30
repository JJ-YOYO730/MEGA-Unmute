using MeetingAudioAgent.Core.Assistant;

namespace MeetingAudioAgent.Tests;

public sealed class TodayFollowUpsTests
{
    private static readonly Guid Self = Guid.NewGuid();
    private static readonly Guid Meeting = Guid.NewGuid();
    // 2026-11-19 10:00 Beijing time.
    private static readonly DateTimeOffset Now = new(2026, 11, 19, 2, 0, 0, TimeSpan.Zero);

    private static FollowUpTask Task(string title, FollowUpTaskState state, DateTimeOffset? due = null, FollowUpDeadline? proposed = null,
        FollowUpDirection? direction = FollowUpDirection.Promised, DateTimeOffset? snoozed = null) =>
        new(Guid.NewGuid().ToString("N"), Self, title, null, null, direction, state, proposed, due, snoozed, null,
            [new FollowUpEvidence(Meeting, "周会", "L1", Guid.NewGuid(), title, "我", 0, Now)]);

    private static FollowUpCenter Center(params FollowUpTask[] tasks) => new(new FollowUpSettings { SelfPersonId = Self },
        [], tasks, [], [], new Dictionary<Guid, string>());

    private static DateTimeOffset Beijing(int day, int hour) => new(2026, 11, day, hour, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void ListsOverdueTodayTomorrowAndDueSuggestionsInOrder()
    {
        var center = Center(
            Task("下周的事", FollowUpTaskState.Open, Beijing(25, 17)),
            Task("明天交报告", FollowUpTaskState.Open, Beijing(20, 17)),
            Task("今天发邮件", FollowUpTaskState.Open, Beijing(19, 17)),
            Task("昨天没做完", FollowUpTaskState.Open, Beijing(18, 17)),
            Task("建议今天", FollowUpTaskState.Suggested, proposed: new FollowUpDeadline("今天", new DateOnly(2026, 11, 19), Beijing(19, 17), true, true)),
            Task("建议无期限", FollowUpTaskState.Suggested),
            Task("已完成", FollowUpTaskState.Completed, Beijing(19, 9)));

        var result = TodayFollowUps.From(center, Now);

        Assert.Equal(["昨天没做完", "今天发邮件", "明天交报告", "建议今天"], result.Items.Select(item => item.Task.Title));
        Assert.Equal("逾期 1 天", result.Items[0].WhenLabel);
        Assert.Equal("今天 17:00", result.Items[1].WhenLabel);
        Assert.Equal("待确认 · 今天 17:00（暂定）", result.Items[3].WhenLabel);
        Assert.Equal(Meeting, result.Items[0].MeetingId);
        Assert.Equal("逾期 1 · 今天 1 · 明天 1 · 待确认 2", result.Summary());
    }

    [Fact]
    public void SnoozeMovesAnItemOutOfToday()
    {
        var result = TodayFollowUps.From(Center(Task("稍后再说", FollowUpTaskState.Open, Beijing(19, 9), snoozed: Beijing(22, 9))), Now);
        Assert.Empty(result.Items);
        Assert.Equal("今天和明天没有到期事项", result.Summary());
    }

    [Fact]
    public void WithoutSelfProfileAsksToChooseOne()
    {
        var center = new FollowUpCenter(new FollowUpSettings(), [], [], [], [], new Dictionary<Guid, string>());
        Assert.False(TodayFollowUps.From(center, Now).HasSelf);
        Assert.Equal("尚未选择本人档案", TodayFollowUps.From(center, Now).Summary());
    }
}
