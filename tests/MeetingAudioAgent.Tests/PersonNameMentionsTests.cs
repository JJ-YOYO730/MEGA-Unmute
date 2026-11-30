using MeetingAudioAgent.Core;

namespace MeetingAudioAgent.Tests;

public sealed class PersonNameMentionsTests
{
    [Fact]
    public void MentionsAreDistinguishedFromDirectSelfIntroduction()
    {
        var id = Guid.NewGuid();
        var people = new Dictionary<Guid, string> { [id] = "陈高远" };
        var called = Assert.Single(PersonNameMentions.Find("请陈高远负责会议记录。", people));
        var introduced = Assert.Single(PersonNameMentions.Find("大家好，我是陈高远。", people));
        Assert.Equal(id, called.PersonId);
        Assert.True(called.IsExact);
        Assert.False(called.IsSelfIntroduction);
        Assert.True(introduced.IsSelfIntroduction);
    }

    [Theory]
    [InlineData("请陈高源确认一下。", "陈高源")]
    [InlineData("陈工，请看下材料。", "陈工")]
    public void AUniqueNearMatchIsPresentedAsACandidate(string text, string spoken)
    {
        var id = Guid.NewGuid();
        var result = Assert.Single(PersonNameMentions.Find(text, new Dictionary<Guid, string> { [id] = "陈高远" }));
        Assert.Equal(id, result.PersonId);
        Assert.Equal(spoken, result.SpokenName);
        Assert.False(result.IsExact);
        Assert.False(result.IsSelfIntroduction);
    }

    [Fact]
    public void AmbiguousAliasesAndPartialRosterNamesDoNotAddWrongPeople()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var people = new Dictionary<Guid, string> { [first] = "王军", [second] = "王军宏" };
        Assert.Empty(PersonNameMentions.Find("王工，请回答。", people));
        Assert.Equal(second, Assert.Single(PersonNameMentions.Find("请王军宏记录。", people)).PersonId);
    }
}
