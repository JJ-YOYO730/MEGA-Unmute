using MeetingAudioAgent.Core.Assistant;

namespace MeetingAudioAgent.Tests;

/// <summary>Cases taken from real meeting fragments that previously surfaced as "my commitments".</summary>
public sealed class FollowUpSuggestionFilterTests
{
    [Theory]
    [InlineData("我我我给我给你看一下")]
    [InlineData("我给你看一下")]
    [InlineData("我给你看一下那个")]
    [InlineData("我给你标一下")]
    [InlineData("我那我我来开")]
    [InlineData("整个都发给我了")]
    [InlineData("他就直接给给我了一份文档")]
    [InlineData("不是给我们发了一个需求嘛")]
    [InlineData("是给到给我们开发的")]
    [InlineData("他也没给我")]
    public void ConversationalOrDeliveredFragmentsAreNotCommitments(string clause) =>
        Assert.False(FollowUpSuggestionFilter.IsSubstantive(clause));

    [Theory]
    [InlineData("我明天把测试报告发给你")]
    [InlineData("我下周一提交FMEA")]
    [InlineData("我来整理会议纪要")]
    [InlineData("我会把需求ID统一改成PRJ-A")]
    [InlineData("我可以直接把其他项目回复的再给你")]
    [InlineData("你把报告发我")]
    [InlineData("他应该会给我们一份文档")]
    public void ClausesNamingADeliverableRemain(string clause) =>
        Assert.True(FollowUpSuggestionFilter.IsSubstantive(clause));
}
