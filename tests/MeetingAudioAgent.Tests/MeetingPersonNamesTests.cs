using System.Text.Json.Nodes;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Tests;

public sealed class MeetingPersonNamesTests
{
    private static readonly PersonProfile Self = new(Guid.NewGuid(), "顾明轩", 0, null) { AliasText = "顾明轩\n明轩\n明宣\n明选" };

    [Fact]
    public void Different_tone_does_not_replace_Wang_Jing()
    {
        var person = new PersonProfile(Guid.NewGuid(), "王静", 0, null);
        var names = new MeetingPersonNames(MeetingPersonNames.Roster([person], null));
        Assert.Equal("王晶负责测试", names.PresentText("王晶负责测试").Text);
    }

    [Theory]
    [InlineData("明宣下周提交清单。", "顾明轩下周提交清单。", "明宣")]
    [InlineData("已决定由铭轩负责复测。", "已决定由顾明轩负责复测。", "铭轩")]
    [InlineData("请明选下周整理接口。", "请顾明轩下周整理接口。", "明选")]
    public void Links_spoken_names_only_in_person_context(string text, string expected, string spoken)
    {
        var names = new MeetingPersonNames(MeetingPersonNames.Roster([Self], Self.Id));
        var displayed = names.PresentText(text);
        Assert.Equal(expected, displayed.Text);
        var link = Assert.Single(displayed.Links);
        Assert.Equal(Self.Id, link.PersonId);
        Assert.Equal(spoken, link.Original);
        Assert.Equal(Self.Name, displayed.Text.Substring(link.Start, link.Length));
    }

    [Fact]
    public void Rejects_one_tone_difference_with_context_but_rejects_an_unrelated_term_and_conflict()
    {
        var lin = new PersonProfile(Guid.NewGuid(), "林禹", 0, null);
        var names = new MeetingPersonNames(MeetingPersonNames.Roster([Self, lin], Self.Id));
        Assert.Equal("由林育负责提交清单。", names.PresentText("由林育负责提交清单。").Text);
        foreach (var statement in new[] { "明宣系统下周提交版本。", "还在讨论明轩设计。", "记录下原话：“明宣下周提交。”" })
            Assert.Empty(names.PresentText(statement).Links);
        var duplicate = new PersonProfile(Guid.NewGuid(), "吴清", 0, null) { AliasText = "明宣" };
        names = new(MeetingPersonNames.Roster([Self, duplicate], Self.Id));
        Assert.Empty(names.PresentText("明宣下周提交清单。").Links);
        Assert.Null(names.ResolveRole("明宣", ["明宣下周提交清单。"], NameRole.Owner));
        Assert.Null(names.ResolveRole("林禹", ["不是林育负责清单。"], NameRole.Owner));
    }

    [Theory]
    [InlineData("程序明天更新。")]
    [InlineData("由程序明天更新。")]
    public void A_homophonic_app_or_tool_is_not_a_person(string sentence)
    {
        var person = new PersonProfile(Guid.NewGuid(), "程旭", 0, null);
        var names = new MeetingPersonNames(MeetingPersonNames.Roster([person], null));
        Assert.Equal(sentence, names.PresentText(sentence).Text);
        Assert.Empty(names.PresentRole("程序").Links);
        Assert.Null(names.ResolveRole("程序", [sentence], NameRole.Owner));
    }

    [Fact]
    public void Legacy_display_links_names_and_ownership_while_the_quote_stays_verbatim()
    {
        var line = MinutesTemplateTests.Line("L1", "明宣下周提交合成清单。", 1000, true);
        var current = MinutesTemplateTests.Source([line]);
        var artifact = ApprovedMinutesTemplate.Rebuild(BuildData().ToJsonString(), current,
            new MeetingAuxiliary("", "", [], []) { ActionEvidence =
            [new("提交合成清单", "明宣", null, null, null, "下周", null, "firm", "assigned", [line.Id])] });
        var version = new MinutesVersion(Guid.NewGuid(), current.MeetingId, DateTimeOffset.UtcNow,
            current.InputVersion, "config", "historic", artifact);
        var linked = MinutesNamePresentation.Apply(version, current, null, new(MeetingPersonNames.Roster([Self], Self.Id)));
        var data = ApprovedMinutesTemplate.ParseData(linked.Artifact.DataJson);
        Assert.Equal("顾明轩下周提交合成清单。", data["lead"]!.GetValue<string>());
        var row = data["actions"]![0]!.AsObject();
        Assert.Equal("顾明轩", row["owner"]!.GetValue<string>());
        Assert.Equal("明宣", Assert.Single(linked.Artifact.NameLinks!["actions/0/owner"]).Original);
        var owner = MinutesSourceEvidence.MatchAction(linked, row)!;
        Assert.Equal("person:" + Self.Id.ToString("N"), owner.OwnerIdentity);
        Assert.True(MinutesFactEvidence.SupportsOwnerEvidence(owner, line, line, current, new([line])));
        Assert.Equal("明宣下周提交合成清单。", ApprovedMinutesTemplate.ParseData(artifact.DataJson)["lead"]!.GetValue<string>());
        Assert.Equal("明宣下周提交合成清单。", current.Lines[0].Text);

        JsonObject BuildData()
        {
            var data = MinutesTemplateTests.EmptyData();
            data["lead"] = line.Text;
            data["actions"] = new JsonArray(new JsonObject
                { ["task"] = "提交合成清单", ["owner"] = "明宣", ["due"] = "下周" });
            return data;
        }
    }
}
