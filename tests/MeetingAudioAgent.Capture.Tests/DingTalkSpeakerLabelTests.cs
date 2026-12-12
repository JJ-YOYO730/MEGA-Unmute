using System.Drawing;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.Core.Domain;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class DingTalkSpeakerLabelTests
{
    private static MeetingSpeakerLabel Parse(string text) => MeetingSpeakerLabel.Parse([new(text)]);
    private static readonly DingTalkWindowView Mini = new(7, 0, 10, new(0, 0, 240, 135), "Qt51511QWindowToolSaveBits", "tblive");

    [Theory]
    [InlineData("李明正在发言", "李明", false)]
    [InlineData("正在发言：陈晓", "陈晓", false)]
    [InlineData("小李（我）正在发言", "小李", true)]
    [InlineData("正在讲话：Alice Lee", "Alice Lee", false)]
    public void DedicatedMiniFieldAcceptsOnlyExplicitSpeech(string caption, string name, bool self)
    {
        var reading = DingTalkSpeakerControls.ParseMini(Mini, caption, 543);
        Assert.True(reading.Available);
        Assert.True(reading.ReliableName);
        Assert.Equal(name, reading.Name);
        Assert.Equal(543, reading.FrameTimestamp);
        Assert.Equal(Mini.Handle, reading.ViewHandle);
        Assert.Equal(self ? AudioChannel.Microphone : (AudioChannel?)null, reading.LaneHint);
        Assert.Equal(MeetingNameEvidence.None, reading.NameEvidence);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("正在发言：", true)]
    [InlineData("李明", false)]
    [InlineData("李明正在共享屏幕", false)]
    [InlineData("李明、陈晓正在发言", false)]
    [InlineData("李明等2人正在发言", false)]
    [InlineData("李明正在发言 陈晓正在讲话", false)]
    [InlineData("正在讲活：李明", false)]
    public void DedicatedMiniFieldDistinguishesSilenceFromUnusableNames(string caption, bool available)
    {
        var reading = DingTalkSpeakerControls.ParseMini(Mini, caption, 543);
        Assert.Equal(available, reading.Available);
        Assert.False(reading.ReliableName);
        Assert.Null(reading.Name);
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.25f)]
    [InlineData(1.5f)]
    [InlineData(2f)]
    public void ActiveOutlineSelectsOnlyOneMatchingOverlayEvenWhenTheMainCardRepeatsAName(float scale)
    {
        RectangleF R(int x, int y, int w, int h) => new(-1080 + x * scale, 30 + y * scale, w * scale, h * scale);
        var large = R(1, 151, 948, 427);
        var right = R(483, 34, 164, 97);
        var left = R(303, 34, 164, 97);
        RectangleF[] cards = [large, right, left];
        var active = R(303, 34, 163, 97);
        Assert.Equal((2, false), DingTalkSpeakerControls.MatchCard(active, cards));
        Assert.Equal((1, false), DingTalkSpeakerControls.MatchCard(R(483, 34, 163, 97), cards));
        Assert.Equal((0, false), DingTalkSpeakerControls.MatchCard(R(5, 153, 944, 425), cards));
        Assert.Equal((-1, true), DingTalkSpeakerControls.MatchCard(active, [large, left, right, left]));
        Assert.Equal((-1, false), DingTalkSpeakerControls.MatchCard(active, [large, right, RectangleF.Empty]));
        Assert.Equal((-1, false), DingTalkSpeakerControls.MatchCard(R(393, 34, 163, 97), cards));
        Assert.Equal((-1, false), DingTalkSpeakerControls.MatchCard(R(1, 151, 164, 97), cards));
        Assert.Equal((-1, false), DingTalkSpeakerControls.MatchCard(RectangleF.Empty, cards));
    }

    [Theory]
    [InlineData("正在发言：测试", "测试")]
    [InlineData("测试正在发言", "测试")]
    [InlineData(" 正 在 发 言 : 陈 晓 （ 我 ） ", "陈晓")]
    [InlineData("陈 晓 （ 我 ） 正 在 发 言", "陈晓")]
    [InlineData("林\u200b晓　正 在 讲 话", "林晓")]
    [InlineData("正在讲话 — Jean-Luc Li", "Jean-Luc Li")]
    [InlineData("陈晓（发言中）", "陈晓")]
    [InlineData("【正在发言】 林晓", "林晓")]
    [InlineData("林晓正在发言…", "林晓")]
    [InlineData("正在发言．林晓", "林晓")]
    [InlineData("林晓正在说话", "林晓")]
    public void ReadsOneExplicitSpeakerRegardlessOfStatusOrder(string text, string name)
    {
        var label = Parse(text);
        var reading = MeetingSpeakerLabel.Resolve(label, label, 123);
        Assert.True(reading.Available);
        Assert.Equal(name, reading.Name);
        Assert.Equal(123, reading.FrameTimestamp);
        Assert.False(reading.ReliableName);
        Assert.Equal(MeetingNameEvidence.CaptionOcr, reading.NameEvidence);
    }

    [Fact]
    public void SelfMarkerRequiresConsistentReadingsAndMicrophoneAudio()
    {
        var local = Parse("正在发言：林晓（我）");
        var remote = Parse("林晓正在发言");
        Assert.Equal(AudioChannel.Microphone, MeetingSpeakerLabel.Resolve(local, local, 1).LaneHint);
        Assert.False(MeetingSpeakerLabel.Resolve(local, remote, 1).Available);
        Assert.Null(MeetingSpeakerLabel.Resolve(remote, remote, 1).LaneHint);
    }

    [Fact]
    public void GreenCardNeedsAgreementAndNeverOverridesAContradiction()
    {
        var only = DingTalkSpeakerObserver.ResolveTile(null, ["李明"], [], 1);
        Assert.Equal("李明", only.Name);
        Assert.Equal(MeetingNameEvidence.None, only.NameEvidence);
        Assert.Equal(MeetingNameEvidence.CardOcr,
            DingTalkSpeakerObserver.ResolveTile(null, ["李明"], ["李明"], 1).NameEvidence);
        Assert.Equal(MeetingNameEvidence.OcrWithDirectName,
            DingTalkSpeakerObserver.ResolveTile("李明", ["李明"], ["李明"], 1).NameEvidence);
        Assert.False(DingTalkSpeakerObserver.ResolveTile("王明", ["李明"], ["李明"], 1).Available);
        Assert.False(DingTalkSpeakerObserver.ResolveTile(null, ["李明"], ["王明"], 1).Available);
        Assert.False(DingTalkSpeakerObserver.ResolveTile(null, ["李明", "王明"], ["李明"], 1).Available);
    }

    [Theory]
    [InlineData("测试")]
    [InlineData("正在发言")]
    [InlineData("正在发言：")]
    [InlineData("正在发言中")]
    [InlineData("测试正在发")]
    [InlineData("张三正在共享屏幕")]
    [InlineData("成员 正在发言")]
    [InlineData("正在发言：我")]
    [InlineData("钉钉会议正在发言")]
    [InlineData("正在发言：张三、李四")]
    [InlineData("张三，李四正在发言")]
    [InlineData("张三等 2 人正在发言")]
    [InlineData("2人正在发言")]
    [InlineData("张三…正在发言")]
    [InlineData("正在发言：张三...")]
    [InlineData("张三正在发言 李四")]
    [InlineData("张三正在发言 李四正在讲话")]
    [InlineData("发言人：张三正在发言")]
    public void NeverInfersANameFromStaticOrUncertainText(string text) => Assert.Null(Parse(text).Name);

    [Theory]
    [InlineData("张三正在发言")]
    [InlineData("正在发言：张三")]
    [InlineData("张三等2人")]
    [InlineData("张三、李四")]
    [InlineData("静音")]
    public void RejectsStatusAndControlsAsBareTileNames(string text) =>
        Assert.Null(MeetingSpeakerLabel.CleanTileName(text));

    [Theory]
    [InlineData("张三", "正在发言", 12, 19)]
    [InlineData("正在发言：", "张三", 10, 20)]
    [InlineData("正在发言", "张三", 70, 4)]
    public void JoinsAdjacentOcrBoxesWithinOneCaption(string first, string second, int left, int top)
    {
        var label = MeetingSpeakerLabel.Parse([
            new(first, new(10, 4, 48, 12)), new(second, new(left, top, 24, 12))]);
        Assert.Equal("张三", label.Name);
    }

    [Theory]
    [InlineData(12, 40, 12)]
    [InlineData(100, 4, 12)]
    [InlineData(80, 20, 12)]
    [InlineData(12, 18, 30)]
    public void DoesNotAttachDetachedNamesToPartialStatus(int left, int top, int height)
    {
        var label = MeetingSpeakerLabel.Parse([
            new("正在发言", new(10, 4, 48, 12)), new("张三", new(left, top, 24, height))]);
        Assert.Null(label.Name);
        Assert.True(label.Incomplete);
    }

    [Fact]
    public void RejectsAClippedNameUntilThereIsRoomToReadTheWholeLabel()
    {
        MeetingLabelLine[] lines = [new("正在发言：陈晓", new(12, 20, 175, 12))];
        var cut = MeetingSpeakerLabel.Parse(lines, 188);
        Assert.True(cut.Incomplete);
        Assert.Null(cut.Name);
        Assert.Equal("陈晓", MeetingSpeakerLabel.Parse(lines, 228).Name);
    }

    [Fact]
    public void KeepsAConsistentNameAcrossSpacingAndOrderChanges()
    {
        var first = Parse("正 在 发 言 ： 林 晓");
        var second = Parse("林晓正在发言");
        var confirmed = MeetingSpeakerLabel.Resolve(first, second, 456);
        Assert.Equal("林晓", confirmed.Name);
        Assert.False(confirmed.ReliableName);
        Assert.Equal(456, confirmed.FrameTimestamp);
    }

    [Fact]
    public void RejectsContradictoryNamesWithinOrAcrossReadings()
    {
        var first = Parse("林晓正在发言");
        var second = Parse("正在发言：林筱");
        var conflict = MeetingSpeakerLabel.Parse([new("林晓正在发言"), new("正在发言：林筱")]);
        Assert.True(conflict.Ambiguous);
        Assert.False(MeetingSpeakerLabel.Resolve(first, second, 10).Available);
        Assert.False(MeetingSpeakerLabel.Resolve(conflict, first, 10).Available);
        Assert.False(MeetingSpeakerLabel.Resolve(default, second, 10).Available);
        Assert.False(MeetingSpeakerLabel.Resolve(Parse("正在发"), default, 10).Available);
        Assert.True(MeetingSpeakerLabel.Resolve(default, default, 10).Available);
    }
}
