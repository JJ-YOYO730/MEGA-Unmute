using System.Text.Json.Nodes;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Tests;

public sealed class MinutesSpeakerNamesTests
{
    [Fact]
    public void Stable_codes_read_as_names_without_touching_literals_quotes_or_unverified_codes()
    {
        var first = Line("L001", "person:lin", "林工", "建议评估。");
        var second = Line("L002", "chunk:0:speaker:2", "片段1说话人2", "S02 是接口信号。");
        var third = Line("L003", "chunk:0:speaker:3", "片段1说话人3", "另有补充。");
        var thirdLater = Line("L004", "chunk:0:speaker:3", "片段1说话人3", "稍后再议。");
        var frozen = MinutesTemplateTests.Source([first, second, third, thirdLater]);
        var current = frozen with
        {
            Lines = [first, second with { SpeakerIdentity = "person:wu", Speaker = "吴工", Identity = "Manual" },
                third with { SpeakerIdentity = "person:du", Speaker = "杜工", Identity = "Manual" }, thirdLater]
        };
        var names = new MinutesSpeakerNames(frozen, current);

        Assert.Equal("林工回复，林工继续；吴工确认 S02 为接口信号，保留 S03、XS01、S010、S01_B 和「S01」。",
            names.ResolveText("S01回复，林工（S01）继续；发言人 S02确认 S02 为接口信号，保留 S03、XS01、S010、S01_B 和「S01」。"));
        Assert.Equal("吴工", names.ResolveText("S02", attribution: true));
    }

    [Fact]
    public void Generated_legacy_attributions_only_drop_pending_identity_when_all_frozen_lines_are_manually_confirmed()
    {
        var first = Line("L001", "chunk:0:speaker:0", "片段1说话人0", "建议评估 S01。");
        var firstLater = Line("L002", "chunk:0:speaker:0", "片段1说话人0", "我负责发送。");
        var second = Line("L003", "person:du", "杜工", "我可以复核。") with { Identity = "Suggested" };
        var third = Line("L004", "chunk:0:speaker:2", "片段1说话人2", "请明天确认。");
        var frozen = MinutesTemplateTests.Source([first, firstLater, second, third]);
        var current = frozen with { Lines = [Confirm(first, "lin", "林工"), Confirm(firstLater, "lin", "林工"), second, third] };
        var names = new MinutesSpeakerNames(frozen, current);
        const string oldOwner = "S01（片段1说话人0，身份待确认）";
        Assert.Equal("林工", names.ResolveText(oldOwner, attribution: true));
        Assert.Equal("林工", names.ResolveText("林工（片段1说话人0，身份待确认）", attribution: true));
        Assert.Equal("林工", names.ResolveText("片段1说话人0", attribution: true));
        Assert.Equal("林工（片段1说话人2，身份待确认）", names.ResolveText("S01（片段1说话人2，身份待确认）", attribution: true));
        Assert.Equal("林工（代发，需复核）", names.ResolveText("S01（代发，需复核）", attribution: true));
        Assert.Equal("杜工（身份待确认）", names.ResolveText("S02（身份待确认）", attribution: true));
        Assert.Equal("S03（身份待确认）", names.ResolveText("S03（身份待确认）", attribution: true));
        Assert.Equal($"“{oldOwner}” 原话照录", names.ResolveText($"“{oldOwner}” 原话照录"));

        var incomplete = new MinutesSpeakerNames(frozen, current with { Lines = [current.Lines[0], second, third] });
        Assert.Equal(oldOwner, incomplete.ResolveText(oldOwner, attribution: true));
        var conflicting = new MinutesSpeakerNames(frozen,
            current with { Lines = [current.Lines[0], Confirm(firstLater, "du", "杜工"), second, third] });
        Assert.Equal(oldOwner, conflicting.ResolveText(oldOwner, attribution: true));
    }

    [Fact]
    public void Generated_legacy_view_drops_identity_only_notices_and_preserves_other_questions_and_verbatim_quote()
    {
        var first = Line("L001", "chunk:0:speaker:0", "片段1说话人0", "建议评估 S01。");
        var second = Line("L002", "person:du", "杜工", "暂未同意。") with { Identity = "Suggested" };
        var third = Line("L003", "chunk:0:speaker:2", "片段1说话人2", "我负责复核。");
        var frozen = MinutesTemplateTests.Source([first, second, third]);
        var current = frozen with { Lines = [Confirm(first, "lin", "林工"), second, Confirm(third, "wu", "吴工")] };
        var names = new MinutesSpeakerNames(frozen, current);
        const string oldNotice = "S01、S03 的姓名与身份均未确认，S02 仅由系统推测为杜工；任务责任人只能按发言身份键标注。";
        const string notice = "已人工确认发言人：林工、吴工，S02 仅由系统推测为杜工；未确认的责任人仍以发言人编号标注。";
        Assert.Equal(notice, names.ResolveText(oldNotice));
        Assert.Equal(notice, names.ResolveText(notice));
        Assert.Equal("已人工确认发言人：林工，S02的姓名与身份均未确认，交付日期仍待确认。",
            names.ResolveText("S01、S02的姓名与身份均未确认，交付日期仍待确认。"));

        var data = MinutesTemplateTests.EmptyData();
        data["actions"] = JsonNode.Parse("""[{"task":"复核文档","owner":"S03（片段1说话人2，身份待确认）","due":""}]""");
        data["quotes"] = JsonNode.Parse("""[{"text":"建议评估 S01。","speaker":"S01","why":""}]""");
        data["lead"] = "S01、S02的姓名与身份均未确认，交付日期仍待确认。";
        var sourceQuestion = new EvidencePoint("pending-identity", oldNotice, [first.Id, second.Id]);
        var realQuestion = new EvidencePoint("open-date", "发言人 S02 的姓名与身份均未确认，交付日期仍待确认。", [second.Id]);
        var original = new MinutesArtifact(data.ToJsonString(), "", "", new("接口评审", "", [], [sourceQuestion, realQuestion]));
        var projected = names.Apply(original);
        var question = Assert.Single(projected.Auxiliary.Questions);
        Assert.Equal(realQuestion.Id, question.Id);
        Assert.Equal(realQuestion.LineIds, question.LineIds);
        Assert.Equal("交付日期仍待确认。", question.Text);
        Assert.Equal(oldNotice, original.Auxiliary.Questions[0].Text);
        var projectedData = ApprovedMinutesTemplate.ParseData(projected.DataJson);
        Assert.Equal("交付日期仍待确认。", projectedData["lead"]!.GetValue<string>());
        Assert.Equal("吴工", projectedData["actions"]![0]!["owner"]!.GetValue<string>());
        Assert.Equal("林工", projectedData["quotes"]![0]!["speaker"]!.GetValue<string>());
        Assert.Equal(first.Text, projectedData["quotes"]![0]!["text"]!.GetValue<string>());
        Assert.Contains("吴工", projected.PlainText);
    }

    [Fact]
    public void Generated_history_omits_unknown_narrators_and_identity_rows_and_keeps_signal_labels_and_actual_evidence()
    {
        var source = MinutesTemplateTests.Source([
            Line("L001", "chunk:0:speaker:0", "片段1说话人0", "S01 是接口信号。"),
            Line("L002", "chunk:0:speaker:1", "片段1说话人1", "我负责复核回归结果。")
        ]);
        var names = new MinutesSpeakerNames(source, confirmedOnly: true);
        var data = MinutesTemplateTests.EmptyData();
        data["lead"] = "发言人 S01指出 S01 是接口信号，发言人身份待确认。";
        data["topics"] = JsonNode.Parse("""[{"title":"说话人身份待确认","groups":[{"title":"","items":[{"label":"未决","text":"核对 S02 的真实姓名"},{"label":"报告","text":"继续复核回归结果"}]}]}]""");
        data["actions"] = JsonNode.Parse("""[{"task":"待落实 · 核对说话人身份","owner":"S02","due":""},{"task":"复核回归结果（身份待确认）","owner":"S02（身份待确认）","due":"周五"}]""");
        data["quotes"] = JsonNode.Parse("""[{"text":"S01 是接口信号。","speaker":"S01","why":"发言人姓名待核对"}]""");
        var original = new MinutesArtifact(data.ToJsonString(), "", "", new("接口评审", "", [], [])
        {
            ActionEvidence =
            [
                new("核对说话人身份", "S02", null, null, null, null, null, "unspecified", "requested", ["L002"]),
                new("复核回归结果（身份待确认）", "S02（身份待确认）", null, null, null, "周五", null, "firm", "assigned", ["L002"])
            ]
        });

        var displayed = names.Apply(original);

        Assert.Contains("S01 是接口信号", displayed.PlainText);
        Assert.Contains("复核回归结果", displayed.PlainText);
        Assert.DoesNotContain("发言人 S01", displayed.PlainText);
        Assert.DoesNotContain("核对说话人身份", displayed.PlainText);
        Assert.DoesNotContain("核对 S02", displayed.PlainText);
        Assert.DoesNotContain("说话人身份待确认", displayed.PlainText);
        var action = Assert.Single(displayed.Auxiliary.ActionEvidence!);
        Assert.Equal("复核回归结果", action.Action);
        Assert.Null(action.Owner);
        Assert.Equal("assigned", action.Assignment);
        Assert.Equal(["L002"], action.LineIds);
        Assert.Equal("S01 是接口信号。", ApprovedMinutesTemplate.ParseData(displayed.DataJson)["quotes"]![0]!["text"]!.GetValue<string>());
        Assert.Contains("核对说话人身份", ApprovedMinutesTemplate.ParseData(original.DataJson)["actions"]![0]!["task"]!.GetValue<string>());
    }

    [Fact]
    public void A_daily_point_only_resolves_a_code_when_each_cited_meeting_identifies_the_same_person()
    {
        var first = new MinutesSpeakerNames(MinutesTemplateTests.Source([Line("L001", "person:lin", "林工", "同意评估。")]));
        var same = new MinutesSpeakerNames(MinutesTemplateTests.Source([Line("L002", "person:lin", "林工", "同意复核。")]));
        var different = new MinutesSpeakerNames(MinutesTemplateTests.Source([Line("L003", "person:wu", "吴工", "补充要求。")]));
        Assert.Equal("林工同意", MinutesSpeakerNames.ForSharedSources([first, same]).ResolveText("S01同意"));
        Assert.Equal("S01同意", MinutesSpeakerNames.ForSharedSources([first, different]).ResolveText("S01同意"));
        Assert.Equal("S01同意", MinutesSpeakerNames.ForSharedSources([first, null]).ResolveText("S01同意"));
    }

    private static MeetingLine Line(string id, string identity, string name, string text) =>
        MinutesTemplateTests.Line(id, text, speaker: name) with { SpeakerIdentity = identity };

    private static MeetingLine Confirm(MeetingLine line, string person, string name) =>
        line with { SpeakerIdentity = "person:" + person, Speaker = name, Identity = "Manual" };
}
