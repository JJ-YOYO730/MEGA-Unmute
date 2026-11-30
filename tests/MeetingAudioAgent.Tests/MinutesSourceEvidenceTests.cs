using System.Text.Json.Nodes;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Tests;

public sealed class MinutesSourceEvidenceTests
{
    [Fact]
    public void DecisionRequiresAnExactDisplayedRowAndReturnsTheCitedLineWithItsNeighbors()
    {
        const string outcome = "定稿采用第二个方案";
        var before = Line("第一项先说明一下");
        var cited = Line("那我们就按第二个方案定稿。");
        var after = Line("下一项继续。");
        var data = Decision(outcome);
        var detail = Detail(data, [before, cited, after],
            Auxiliary() with { DecisionEvidence = [new("d", outcome, [cited.Id])] });

        Assert.Equal(new MinutesSourceQuote(cited, before, after), Resolve(detail, data, "decision", 0, outcome));
        Assert.Equal([0], MinutesSourceEvidence.AvailableIndexes(detail, detail.CurrentVersion!, data)["decision"]);
        Assert.Null(Resolve(detail, data, "decision", 1, outcome));
        Assert.Null(Resolve(detail, data, "decision", 0, "定稿采用第一个方案"));
    }

    [Fact]
    public void LegacyAndAmbiguousRowsDoNotUseAnUnrelatedTextMatch()
    {
        const string outcome = "明确采用第二个方案";
        var first = Line(outcome);
        var second = Line(outcome);
        var data = Decision(outcome);
        var legacy = Detail(data, [first], Auxiliary() with { Highlights = [new("h", outcome, [first.Id])] });
        var ambiguous = Detail(data, [first, second], Auxiliary() with
        {
            DecisionEvidence = [new("d1", outcome, [first.Id]), new("d2", outcome, [second.Id])]
        });

        Assert.Null(Resolve(legacy, data, "decision", 0, outcome));
        Assert.Null(Resolve(ambiguous, data, "decision", 0, outcome));
        Assert.Empty(MinutesSourceEvidence.AvailableIndexes(legacy, legacy.CurrentVersion!, data)["decision"]);
        Assert.Empty(MinutesSourceEvidence.AvailableIndexes(ambiguous, ambiguous.CurrentVersion!, data)["decision"]);
    }

    [Fact]
    public void AStaleVersionOnlyUsesUnchangedCitedLinesInTheCurrentSpeakerScope()
    {
        const string outcome = "采用第二个方案";
        var changed = Line("采用第一版。");
        var cited = Line("更正，按第二版。");
        var data = Decision(outcome);
        var detail = Detail(data, [changed, cited],
            Auxiliary() with { DecisionEvidence = [new("d", outcome, [changed.Id, cited.Id])] });
        var visible = detail with
        {
            Source = detail.Source with
            {
                InputVersion = "revised",
                Lines = [changed with { Text = "字幕已修订。" }, cited with { Identity = "Manual", Speaker = "已确认的发言人" }]
            }
        };

        Assert.Null(Resolve(visible, data, "decision", 0, outcome));
        Assert.Equal(visible.Source.Lines[1], Resolve(visible, data, "decision", 0, outcome, detail.Source)?.Line);
        Assert.Null(Resolve(visible with { Source = visible.Source with { SpeakerExclusionVersion = "excluded" } },
            data, "decision", 0, outcome, detail.Source));
        Assert.Null(Resolve(visible with { Source = visible.Source with { Lines = [visible.Source.Lines[0]] } },
            data, "decision", 0, outcome, detail.Source));
    }

    [Theory]
    [InlineData("我会复测。", "person:01", true)]
    [InlineData("我会复测。", "person:02", false)]
    [InlineData("对方说：“我会复测。”", "person:01", false)]
    [InlineData("决定由李工负责复测。", "person:02", true)]
    public void OwnerProofRequiresTheAttributedSpeakerOrAnExplicitAssignment(string original, string identity, bool supportsOwner)
    {
        const string owner = "李工";
        const string task = "执行复测";
        const string due = "明天";
        var line = Line(original, identity, identity == "person:01" ? owner : "另一位发言人");
        var row = new JsonObject { ["task"] = task, ["owner"] = owner, ["due"] = due };
        var data = new JsonObject { ["actions"] = new JsonArray(row) };
        var evidence = new MeetingActionEvidence(task, owner, null, null, null, due, null, "firm", "assigned", [line.Id])
            { OwnerIdentity = "person:01" };
        var detail = Detail(data, [line], Auxiliary() with { ActionEvidence = [evidence] });

        Assert.Equal(line, Resolve(detail, data, "action", 0, task)?.Line);
        Assert.Equal(supportsOwner ? line : null, Resolve(detail, data, "owner", 0, owner)?.Line);
        var indexes = MinutesSourceEvidence.AvailableIndexes(detail, detail.CurrentVersion!, data);
        Assert.Equal([0], indexes["action"]);
        Assert.Equal(supportsOwner ? [0] : Array.Empty<int>(), indexes["owner"]);
        Assert.Null(Resolve(detail, data, "owner", 0, "王工"));
        var edited = new JsonObject { ["task"] = task, ["owner"] = owner, ["due"] = "下周" };
        Assert.Null(MinutesSourceEvidence.MatchAction(detail.CurrentVersion!, edited));
    }

    [Fact]
    public void SpeakerCodeInAnOlderVersionUsesItsOriginalNumbering()
    {
        const string owner = "发言人 S02";
        const string task = "提交数据";
        var first = Line("旁边的发言。", "chunk:0:speaker:1");
        var cited = Line("我会提交数据。", "chunk:0:speaker:2");
        var data = new JsonObject
        {
            ["actions"] = new JsonArray(new JsonObject { ["task"] = task, ["owner"] = owner, ["due"] = "" })
        };
        var detail = Detail(data, [first, cited], Auxiliary() with
        {
            ActionEvidence = [new(task, owner, null, null, null, null, null, "unspecified", "assigned", [cited.Id])]
        });
        var visible = detail with { Source = detail.Source with { InputVersion = "revised", Lines = [cited] } };

        Assert.Equal(cited, Resolve(visible, data, "owner", 0, owner, detail.Source)?.Line);
    }

    [Fact]
    public void CommitmentUsesTheExplicitDiscussionReferenceAndTheCurrentTranscriptOrder()
    {
        const string text = "承诺周二发送报告";
        var before = Line("请确认周二安排。");
        var cited = Line("好的，报告周二发。");
        var item = new JsonObject { ["label"] = "承诺", ["text"] = text };
        var group = new JsonObject { ["items"] = new JsonArray(new JsonObject { ["label"] = "风险", ["text"] = "期限紧张" }, item) };
        var data = new JsonObject { ["topics"] = new JsonArray(new JsonObject { ["groups"] = new JsonArray(group) }) };
        var detail = Detail(data, [before, cited], Auxiliary() with { Highlights = [new("h", text, [cited.Id])] });

        Assert.Equal(new MinutesSourceQuote(cited, before, null), Resolve(detail, data, "commitment", 0, text));
        Assert.Equal([0], MinutesSourceEvidence.AvailableIndexes(detail, detail.CurrentVersion!, data)["commitment"]);
        Assert.Null(Resolve(detail, data, "commitment", 1, text));
        Assert.Null(MinutesSourceEvidence.Resolve(detail, detail.CurrentVersion! with { IsManualEdit = true },
            data, "commitment", 0, text));
    }

    private static MeetingDetail Detail(JsonObject data, IReadOnlyList<MeetingLine> lines, MeetingAuxiliary auxiliary)
    {
        var id = Guid.NewGuid();
        var source = new MeetingTranscript(id, "会议", null, null, null, "UTC", true, "", "original", lines);
        var version = new MinutesVersion(Guid.NewGuid(), id, DateTimeOffset.UnixEpoch, source.InputVersion,
            "configuration", "template", new MinutesArtifact(data.ToJsonString(), "", "", auxiliary));
        var meeting = new MeetingSummary(id, "会议", "会议", null, null, null, true, "",
            MinutesJobState.Completed, false, true, false, null, version.Id, null, null);
        return new MeetingDetail(meeting, source, version, [version], []);
    }

    private static MinutesSourceQuote? Resolve(MeetingDetail detail, JsonObject data, string kind, int index, string text,
        MeetingTranscript? frozen = null) => MinutesSourceEvidence.Resolve(detail, detail.CurrentVersion!, data, kind, index, text, frozen);

    private static JsonObject Decision(string outcome) => new()
    {
        ["decisions"] = new JsonArray(new JsonObject { ["outcome"] = outcome })
    };

    private static MeetingAuxiliary Auxiliary() => new("会议", "", [], []);

    private static MeetingLine Line(string text, string? speakerIdentity = null, string speaker = "未知说话人")
    {
        var id = Guid.NewGuid();
        return new MeetingLine(id.ToString("N"), id, 0, 0, 1000, 2000, speaker, "Manual", text, true, speakerIdentity);
    }
}
