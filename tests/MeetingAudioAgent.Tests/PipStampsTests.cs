using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Tests;

public sealed class PipStampsTests
{
    private static StampLine Line(string text, string speaker, long start, long end = -1) => new(text, speaker, start, end < 0 ? start + 3000 : end);

    [Fact]
    public void Question_is_stamped_only_when_nobody_answers()
    {
        var stamps = TranscriptStamps.For([
            Line("这个预算谁来批？", "A", 0),
            Line("我来批。", "B", 4000),
            Line("还有别的问题吗", "A", 10_000),
            Line("那我继续讲。", "A", 14_000),
            Line("下周能上线吗？", "A", 20_000),
            Line("能。", "B", 40_000),
        ]);
        Assert.False(stamps[0].HasFlag(TranscriptStamp.Question));
        Assert.True(stamps[2].HasFlag(TranscriptStamp.Question));
        Assert.True(stamps[4].HasFlag(TranscriptStamp.Question));
    }

    [Theory]
    [InlineData("预算控制在 30 万以内。", TranscriptStamp.Number)]
    [InlineData("转化率提升了百分之五。", TranscriptStamp.Number)]
    [InlineData("哈哈，这个好。", TranscriptStamp.Laugh)]
    [InlineData("周三前整理 20 件道具清单，哈哈。", TranscriptStamp.Number | TranscriptStamp.Laugh)]
    [InlineData("（笑）那就这么定。", TranscriptStamp.Decision | TranscriptStamp.Laugh)]
    [InlineData("大家好。", TranscriptStamp.None)]
    public void Kinds_are_detected(string text, TranscriptStamp expected) =>
        Assert.Equal(expected, TranscriptStamps.For([Line(text, "A", 0)])[0]);

    [Fact]
    public void Primary_respects_enabled_kinds_and_order()
    {
        var both = TranscriptStamp.Decision | TranscriptStamp.Laugh;
        Assert.Equal(TranscriptStamp.Decision, TranscriptStamps.Primary(both, (TranscriptStamp)15));
        Assert.Equal(TranscriptStamp.Laugh, TranscriptStamps.Primary(both, TranscriptStamp.Laugh | TranscriptStamp.Number));
        Assert.Equal(TranscriptStamp.None, TranscriptStamps.Primary(both, TranscriptStamp.Question));
    }

    [Fact]
    public void Heat_counts_overlapping_speech_once_per_minute()
    {
        var heat = MeetingHeat.PerMinute([(0, 30_000), (10_000, 40_000), (90_000, 120_000)], totalMs: 180_000);
        Assert.Equal(3, heat.Length);
        Assert.Equal(40 / 60d, heat[0], 6);
        Assert.Equal(30 / 60d, heat[1], 6);
        Assert.Equal(0, heat[2]);
        Assert.Empty(MeetingHeat.PerMinute([]));
    }

    [Fact]
    public void Firsts_record_the_day_and_meeting()
    {
        var monday = new DateTime(2026, 11, 30, 9, 0, 0);
        var meetings = Enumerable.Range(0, 10)
            .Select(i => new MilestoneMeeting(Guid.NewGuid(), "会 " + i, monday.AddHours(i * 6), i == 3 ? 3_700_000 : 1_800_000, i >= 1))
            .ToList();
        var firsts = PipMilestones.Firsts(meetings);
        Assert.Equal(["first-minutes", "first-hour", "first-ten-week"], firsts.Select(first => first.Key));
        Assert.Equal("会 1", firsts[0].MeetingTitle);
        Assert.Equal("会 3", firsts[1].MeetingTitle);
        Assert.Equal(meetings[9].Id, firsts[2].MeetingId);
        Assert.Equal(DateOnly.FromDateTime(meetings[9].Start), firsts[2].Date);
    }

    [Fact]
    public void Birthday_party_hat_replaces_the_knit_hat()
    {
        var birthday = new DateOnly(2000, 12, 24);
        Assert.Equal(PipAccessory.Scarf | PipAccessory.PartyHat, PipMilestones.AccessoriesOn(new DateOnly(2026, 12, 24), birthday));
        Assert.Equal(PipAccessory.Scarf | PipAccessory.Hat, PipMilestones.AccessoriesOn(new DateOnly(2026, 12, 25), birthday));
        // A 29 February birthday is celebrated on the 28th in common years.
        Assert.True(PipMilestones.AccessoriesOn(new DateOnly(2027, 2, 28), new DateOnly(2000, 2, 29)).HasFlag(PipAccessory.PartyHat));
        Assert.Equal(PipAccessory.None, PipMilestones.AccessoriesOn(new DateOnly(2026, 6, 1), null));
    }
}
