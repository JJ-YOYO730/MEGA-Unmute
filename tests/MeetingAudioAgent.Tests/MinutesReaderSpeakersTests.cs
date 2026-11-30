using System.Text.Json.Nodes;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Tests;

public sealed class MinutesReaderSpeakersTests
{
    [Fact]
    public void ExcerptsAndDrawerUseTheSameNumbersAndKeepConfirmedNames()
    {
        var first = Line("先确认要求。", "片段6说话人1", "chunk:5:speaker:1", chunk: 5);
        var same = Line("按第二版执行。", first.Speaker, first.SpeakerIdentity, chunk: 5);
        var next = Line("按第二版执行。", "片段7说话人1", "chunk:6:speaker:1", chunk: 6);
        var named = Line("我发送报告。", "李工", "person:confirmed", "Manual");
        var suggested = Line("稍后补上时间。", "陈工", "person:suggested", "Suggested");
        var current = Transcript(first, same, next, named, suggested);
        const string conclusion = "只按第二版执行";
        var version = Version(current, [new("d", conclusion, [next.Id])]);
        var data = new JsonObject
        {
            ["quotes"] = new JsonArray(Quote(same.Text, first.Speaker), Quote(next.Text, "", conclusion), Quote(named.Text, "李工"),
                Quote(suggested.Text, "陈工"))
        };

        var speakers = new MinutesReaderSpeakers(current);

        Assert.Equal("说话人 1", speakers.Display(first));
        Assert.Equal("说话人 1", speakers.Display(same));
        Assert.Equal("说话人 2", speakers.Display(next));
        Assert.Equal("李工", speakers.Display(named));
        Assert.Equal("说话人 3", speakers.Display(suggested));
        Assert.Equal(["说话人 1", "说话人 2", "李工", "说话人 3"], speakers.ExcerptNames(version, data, null));
        Assert.Equal(first.Speaker, data["quotes"]![0]!["speaker"]!.GetValue<string>());
    }

    [Fact]
    public void AnOlderExcerptUsesItsSavedSpeakerCodeAndCurrentAssignment()
    {
        var previous = Line("会议继续。", "片段1说话人2", "chunk:0:speaker:2");
        var original = Line("在周三复测。", "片段1说话人1", "chunk:0:speaker:1");
        var continuation = Line("结果会同步。", original.Speaker, original.SpeakerIdentity);
        var frozen = Transcript(previous, original, continuation);
        var named = original with { Speaker = "李工", Identity = "Manual", SpeakerIdentity = "person:confirmed" };
        var namedContinuation = continuation with { Speaker = named.Speaker, Identity = named.Identity, SpeakerIdentity = named.SpeakerIdentity };
        var current = frozen with { InputVersion = "new", Lines = [previous, named, namedContinuation] };
        var data = new JsonObject { ["quotes"] = new JsonArray(Quote("在周三复测。结果会同步。", "发言人 S02")) };

        var speakers = new MinutesReaderSpeakers(current);

        Assert.Equal(["李工"], speakers.ExcerptNames(Version(frozen), data, frozen));
        Assert.Equal("说话人 1", speakers.Display(previous));
    }

    [Fact]
    public void AChangedLegacyQuoteSpanCannotBorrowANameFromAnUnrelatedLine()
    {
        var first = Line("在周三复测。", "片段1说话人1", "chunk:0:speaker:1");
        var second = Line("结果会同步。", first.Speaker, first.SpeakerIdentity);
        var unrelated = Line("请结束会议。", first.Speaker, first.SpeakerIdentity);
        var frozen = Transcript(first, second, unrelated);
        var current = frozen with
        {
            InputVersion = "edited",
            Lines = [first with { Text = "在周四复测。" }, second with { RecognitionWarning = "低置信度" },
                unrelated with { Speaker = "李工", Identity = "Manual", SpeakerIdentity = "person:confirmed" }]
        };
        var data = new JsonObject { ["quotes"] = new JsonArray(Quote(first.Text + second.Text, "发言人 S01")) };

        Assert.Equal(["说话人 2"], new MinutesReaderSpeakers(current).ExcerptNames(Version(frozen), data, frozen));
    }

    [Fact]
    public void ConflictingSpeakerAndReferenceForRepeatedWordsUseANeutralLabel()
    {
        const string words = "只按第二版执行。";
        const string conclusion = "采用第二版";
        var first = Line(words, "李工", "person:first", "Manual");
        var cited = Line(words, "王工", "person:second", "Manual");
        var current = Transcript(first, cited);
        var data = new JsonObject { ["quotes"] = new JsonArray(Quote(words, first.Speaker, conclusion)) };

        Assert.Equal(["说话人 1"], new MinutesReaderSpeakers(current).ExcerptNames(
            Version(current, [new("d", conclusion, [cited.Id])]), data, null));
    }

    [Fact]
    public void AStaleExcerptWithoutTheOriginalSourceDoesNotAttributeCoincidentalCurrentText()
    {
        var original = Line("我周三复测。", "李工", "person:first", "Manual");
        var repeated = Line(original.Text, "王工", "person:second", "Manual");
        var frozen = Transcript(original);
        var current = frozen with { InputVersion = "edited", Lines = [original with { Text = "我周四复测。" }, repeated] };
        var data = new JsonObject { ["quotes"] = new JsonArray(Quote(original.Text, "")) };

        Assert.Equal(["说话人 1"], new MinutesReaderSpeakers(current).ExcerptNames(Version(frozen), data, null));
    }

    private static JsonObject Quote(string text, string speaker, string why = "") => new()
    {
        ["text"] = text,
        ["speaker"] = speaker,
        ["why"] = why
    };

    private static MeetingLine Line(string text, string speaker, string? key, string identity = "Unknown", int chunk = 0)
    {
        var id = Guid.NewGuid();
        return new(id.ToString("N"), id, chunk, 0, 0, 1000, speaker, identity, text, true, key);
    }

    private static MeetingTranscript Transcript(params MeetingLine[] lines) =>
        new(Guid.NewGuid(), "测试会议", null, null, null, "UTC", true, "", "original", lines);

    private static MinutesVersion Version(MeetingTranscript source, IReadOnlyList<EvidencePoint>? decisions = null) =>
        new(Guid.NewGuid(), source.MeetingId, DateTimeOffset.UnixEpoch, source.InputVersion, "config", "template",
            new("", "", "", new("测试会议", "", [], []) { DecisionEvidence = decisions }));
}
