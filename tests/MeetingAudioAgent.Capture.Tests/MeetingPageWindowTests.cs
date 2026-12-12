using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Domain;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class MeetingPageWindowTests
{
    private static readonly DingTalkWindowView Mini = new(7, 0, 10, new(0, 0, 340, 120), "Chrome_WidgetWin_0", "飞书会议");
    private static readonly DingTalkWindowView WeComMain = new(9, 0, 10, new(0, 0, 962, 642), "Qt51511QWindowIcon", "企业微信会议");

    [Fact]
    public void WeComMainFieldRequiresTheDedicatedStatusLabelWithinTheMeetingWindow()
    {
        const string suffix = ".SpeakingTipsContainer.PureAudioWidget.SpeakingMembersStatic";
        const string observed = "WeWorkMeetingWindow.DialogWidget.MainWidget.LeftStackedWidget.MediaRoomWidget.MeetingStageWidget" + suffix;
        Assert.True(MeetingPageSpeakerObserver.IsWeComSpeakingField("QFLabel", observed));
        Assert.True(MeetingPageSpeakerObserver.IsWeComSpeakingField("QFLabel", "WeWorkMeetingWindow.NewLayout" + suffix));
        Assert.False(MeetingPageSpeakerObserver.IsWeComSpeakingField("QFLabel", "OtherWindow" + suffix));
        Assert.False(MeetingPageSpeakerObserver.IsWeComSpeakingField("QLabel", observed));
        Assert.False(MeetingPageSpeakerObserver.IsWeComSpeakingField("QFLabel", observed + ".UserName"));
    }

    [Theory]
    [InlineData("正在讲话: 王宁; ", "王宁")]
    [InlineData("正在讲话: 王小宁; ", "王小宁")]
    [InlineData("正在讲话：张雪；", "张雪")]
    [InlineData("正在发言: Jean Lee; ", "Jean Lee")]
    [InlineData("林晓正在发言", "林晓")]
    [InlineData("正在讲话: ", null)]
    public void WeComMainOnlyDropsOneTerminalListSeparator(string caption, string? name)
    {
        var reading = MeetingPageSpeakerObserver.WeComSpeakingStatus(WeComMain, caption, 220);
        Assert.True(reading.Available);
        Assert.Equal(name, reading.Name);
        Assert.Equal(name is not null, reading.ReliableName);
        Assert.Equal(220, reading.FrameTimestamp);
        Assert.Equal(WeComMain.Handle, reading.ViewHandle);
        Assert.Null(reading.LaneHint);
        if (caption.Contains(';')) Assert.Null(MeetingSpeakerLabel.FromControl(caption).Name);
    }

    [Theory]
    [InlineData("正在讲话: 林晓; 张雪; ")]
    [InlineData("正在讲话：张雪；王宁")]
    [InlineData("正在讲话：林晓、王宁; ")]
    [InlineData("正在讲话: 张雪;; ")]
    [InlineData("正在讲话: ; ")]
    [InlineData("正在讲话: 王宁…; ")]
    [InlineData("正在讲话: 张雪等2人; ")]
    [InlineData("张雪; ")]
    [InlineData("主持人")]
    [InlineData("正在共享屏幕")]
    public void WeComNeverLearnsFromListsOrUnclearControls(string caption)
    {
        var reading = MeetingPageSpeakerObserver.WeComSpeakingStatus(WeComMain, caption, 220);
        Assert.False(reading.Available);
        Assert.False(reading.ReliableName);
        Assert.Null(reading.Name);
    }

    [Fact]
    public void WeComMainTracksSpeakerChangesAndSilenceWithoutOcr()
    {
        var readings = new[] { "正在讲话: ", "正在讲话: 王宁; ", "正在讲话: ", "正在讲话: 陈小晓（我）; ", "正在讲话: " }
            .Select((raw, i) => MeetingPageSpeakerObserver.WeComSpeakingStatus(WeComMain, raw, i * 400)).ToArray();
        Assert.Equal(new string?[] { null, "王宁", null, "陈小晓", null }, readings.Select(r => r.Name));
        Assert.Equal(AudioChannel.Microphone, readings[3].LaneHint);
        Assert.All(readings, reading => Assert.Equal(MeetingNameEvidence.None, reading.NameEvidence));
    }

    [Theory]
    [InlineData("正在讲话：", null, false)]
    [InlineData("正在讲话：陈晓 (我)", "陈晓", true)]
    [InlineData("正在讲话：演示代号甲", "演示代号甲", false)]
    [InlineData("正 在 讲 话 : 张雪", "张雪", false)]
    [InlineData("陈晓（我）正在讲话", "陈晓", true)]
    [InlineData("陈晓 (本人) 正在发言", "陈晓", true)]
    [InlineData("正在发言：周 宁", "周 宁", false)]
    [InlineData("张雪　正在说话", "张雪", false)]
    [InlineData("张雪（发言中）", "张雪", false)]
    [InlineData("正在发言 :", null, false)]
    public void ParsesOnlyTheMeetingSpeakingStatus(string text, string? name, bool self)
    {
        Assert.True(MeetingPageSpeakerObserver.TrySpeakingName(text, out var displayName, out var isSelf));
        Assert.Equal(name, displayName);
        Assert.Equal(self, isSelf);
    }

    [Theory]
    [InlineData("会议名称：部门例会")]
    [InlineData("正在讲话：陈晓、王宁")]
    [InlineData("正在讲话：陈晓等...")]
    [InlineData("陈晓等2人正在发言")]
    [InlineData("陈晓正在发言 王宁")]
    [InlineData("静音正在讲话")]
    [InlineData("张雪正在讲活")]
    [InlineData("正在共享屏幕")]
    [InlineData("正在讲话：其他人")]
    [InlineData("张雪")]
    public void DoesNotTreatUnknownOrMultipleNamesAsOneSpeaker(string text) =>
        Assert.False(MeetingPageSpeakerObserver.TrySpeakingName(text, out _, out _));

    [Theory]
    [InlineData("正在讲话：陈晓 (我)", AudioChannel.Microphone)]
    [InlineData("陈晓（我）正在发言", AudioChannel.Microphone)]
    [InlineData("陈晓正在讲话（我）", AudioChannel.Microphone)]
    [InlineData("陈晓正在讲话", AudioChannel.Computer)]
    public void FeishuPreservesDirectLaneAndReliabilityOnlyOnVerifiedField(string caption, AudioChannel lane)
    {
        var direct = MeetingPageSpeakerObserver.FloatingStatus(Mini, [caption], 300, trustedFeishuField: true);
        Assert.Equal("陈晓", direct.Name);
        Assert.Equal(lane, direct.LaneHint);
        Assert.True(direct.ReliableName);
        var fallback = MeetingPageSpeakerObserver.FloatingStatus(Mini, [caption], 300, trustedFeishuField: false);
        Assert.Equal("陈晓", fallback.Name);
        Assert.Null(fallback.LaneHint);
        Assert.False(fallback.ReliableName);
    }

    [Fact]
    public void FeishuReadsAdjacentSiblingLabelsInTheObservedTextMiniAndTracksTheLane()
    {
        var view = Mini with { Bounds = new(0, 0, 272, 96) };
        MeetingLabelLine marker = new("正在讲话：", new(16, 12, 60, 20));
        MeetingLabelLine self = new("王宁 (我)", new(76, 12, 48, 20));
        MeetingLabelLine remote = new("张小雪", new(76, 12, 36, 20));
        var quiet = MeetingPageSpeakerObserver.FeishuLabelRow(view, [marker], 20);
        Assert.True(quiet.Available);
        Assert.Null(quiet.Name);
        Assert.False(quiet.ReliableName);
        var local = MeetingPageSpeakerObserver.FeishuLabelRow(view, [marker, self], 120);
        Assert.True(local.ReliableName);
        Assert.Equal("王宁", local.Name);
        Assert.Equal(AudioChannel.Microphone, local.LaneHint);
        var other = MeetingPageSpeakerObserver.FeishuLabelRow(view, [remote, marker], 321);
        Assert.Equal("张小雪", other.Name);
        Assert.True(other.ReliableName);
        Assert.Equal(AudioChannel.Computer, other.LaneHint);
        Assert.Equal(321, other.FrameTimestamp);
        Assert.Equal(view.Handle, other.ViewHandle);
        Assert.False(MeetingPageSpeakerObserver.FeishuLabelRow(view, [marker, self, remote], 410).Available);
        Assert.False(MeetingPageSpeakerObserver.FeishuLabelRow(view, [remote], 420).Available);
    }

    [Theory]
    [InlineData("正在讲话：", "张小雪", 76, 38)]
    [InlineData("正在讲话：", "张小雪", 190, 12)]
    [InlineData("正在讲话：", "张小雪", 48, 12)]
    [InlineData("正在讲话：", "张小雪、王宁", 76, 12)]
    [InlineData("正在讲话：", "张小雪等2人", 76, 12)]
    [InlineData("正在讲话：", "张小雪…", 76, 12)]
    [InlineData("正在讲话：", "张小雪; 王宁; ", 76, 12)]
    [InlineData("正在讲话：", "正在发言：张小雪", 76, 12)]
    [InlineData("正在讲话：", "我", 76, 12)]
    [InlineData("参会人：", "张小雪", 76, 12)]
    [InlineData("正在讲话：王宁", "张小雪", 76, 12)]
    public void FeishuRejectsDetachedClippedOrConflictingFields(string status, string name, int x, int y)
    {
        var reading = MeetingPageSpeakerObserver.FeishuLabelRow(Mini,
            [new(status, new(16, 12, 60, 20)), new(name, new(x, y, 48, 20))], 5);
        Assert.False(reading.Available);
        Assert.False(reading.ReliableName);
        Assert.Null(reading.Name);
    }

    [Fact]
    public void MiniTextFallbackMustHaveOneExplicitStatus()
    {
        Assert.False(MeetingSpeakerLabel.HasSpeakingMarker("正在共享屏幕"));
        Assert.True(MeetingSpeakerLabel.HasSpeakingMarker("周 宁 正 在 讲 话"));
        Assert.False(MeetingPageSpeakerObserver.FloatingStatus(Mini, ["陈晓"], 300, false).Available);
        Assert.False(MeetingPageSpeakerObserver.FloatingStatus(Mini, ["陈晓正在讲话", "王宁正在发言"], 300, false).Available);
        Assert.False(MeetingPageSpeakerObserver.FloatingStatus(Mini, ["正在发"], 300, true).Available);
        var empty = MeetingPageSpeakerObserver.FloatingStatus(Mini, ["正在讲话："], 300, true);
        Assert.True(empty.Available);
        Assert.Null(empty.Name);
        Assert.Equal(Mini.Handle, empty.ViewHandle);
    }

    [Theory]
    [InlineData("张雪")]
    [InlineData("张雪 正在讲话")]
    [InlineData("正在发言：张雪")]
    public void WeComRecognizesNamesAndStatusesInTheVerifiedNameField(string raw)
    {
        var field = MeetingPageSpeakerObserver.WeComField(Mini, raw, 5);
        Assert.True(field.ReliableName);
        Assert.Equal("张雪", field.Name);
        Assert.Null(field.LaneHint);
    }

    [Theory]
    [InlineData("王宁、陈晓")]
    [InlineData("张雪…")]
    [InlineData("正在讲话：王宁等3人")]
    [InlineData("解除静音")]
    [InlineData("正在共享屏幕")]
    public void WeComDoesNotLearnAnUnclearName(string text)
    {
        var reading = MeetingPageSpeakerObserver.WeComField(Mini, text, 1);
        Assert.Null(reading.Name);
        Assert.False(reading.ReliableName);
    }

    [Fact]
    public void WeComConfirmsOnlyOneMisreadStatusWithAnIntactReadingAndIdenticalName()
    {
        var good = MeetingSpeakerLabel.Parse([new("正在讲话：张雪")]);
        var typo = MeetingSpeakerLabel.Parse([new("正 在 讲 活 : 张 雪")]);
        var other = MeetingSpeakerLabel.Parse([new("正在讲话：张雨")]);
        var confirmed = MeetingPageSpeakerObserver.WeComCaption(Mini, good, typo, [], 30);
        Assert.Equal("张雪", confirmed.Name);
        Assert.False(confirmed.ReliableName);
        Assert.Equal(MeetingNameEvidence.None, confirmed.NameEvidence);
        Assert.Equal(MeetingNameEvidence.CaptionOcr, MeetingPageSpeakerObserver.WeComCaption(Mini, good, good, [], 30).NameEvidence);
        Assert.Equal(MeetingNameEvidence.OcrWithDirectName,
            MeetingPageSpeakerObserver.WeComCaption(Mini, good, good, ["张雪"], 30).NameEvidence);
        Assert.Equal(Mini.Handle, confirmed.ViewHandle);
        Assert.Equal(30, confirmed.FrameTimestamp);
        Assert.Null(MeetingPageSpeakerObserver.WeComCaption(Mini, typo, typo, [], 30).Name);
        Assert.Null(MeetingPageSpeakerObserver.WeComCaption(Mini, typo, other, [], 30).Name);
        Assert.Null(MeetingPageSpeakerObserver.WeComCaption(Mini, typo, default, [], 30).Name);
    }

    [Fact]
    public void TranscriptDistinguishesNameConfidenceFromVoiceEnrollment()
    {
        var line = new Utterance(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0, "原话", null, "1", 0, 3000, 0, 3000)
        {
            MeetingPageSpeakerName = "张雪", MeetingPageSpeakerSource = "飞书会议",
            MeetingPageConfidence = MeetingNameConfidence.High
        };
        var row = new UtteranceRow(line, "张雪");
        Assert.Equal("飞书会议", row.Identity);
        Assert.Equal("飞书会议\n置信度高", row.IdentityDisplay);
        Assert.Contains("两段声音", row.SpeakerEvidenceTip);
        Assert.Contains("会议控件", (row with { Model = line with { MeetingPageSpeakerReliable = true } }).SpeakerEvidenceTip);
        Assert.Contains("仅标注本场", (row with { Model = line with { MeetingPageConfidence = MeetingNameConfidence.Medium } }).SpeakerEvidenceTip);
        Assert.Contains("置信度低", (row with { Model = line with { MeetingPageConfidence = MeetingNameConfidence.Low } }).IdentityDisplay);
        var manual = row with { Model = line with { MeetingPageSpeakerSource = null, IdentitySource = IdentitySource.Manual } };
        Assert.Equal("已确认", manual.IdentityDisplay);
    }

    [Fact]
    public void WeComDistinguishesAnEmptySpeakingBarFromMissingOrClippedText()
    {
        var empty = MeetingSpeakerLabel.Parse([new("正在讲话：")]);
        var cut = MeetingSpeakerLabel.Parse([new("正在讲话：李", new(10, 3, 86, 14))], 100);
        Assert.True(MeetingPageSpeakerObserver.WeComCaption(Mini, empty, empty, [], 9).Available);
        Assert.False(MeetingPageSpeakerObserver.WeComCaption(Mini, default, default, [], 9).Available);
        Assert.False(MeetingPageSpeakerObserver.WeComCaption(Mini, cut, cut, [], 9).Available);
        Assert.False(MeetingPageSpeakerObserver.WeComCaption(Mini, empty, default, [], 9).Available);
    }

    [Theory]
    [InlineData(480, 300)]
    [InlineData(960, 646)]
    [InlineData(1920, 1080)]
    [InlineData(3840, 2160)]
    public void WeComExpandedReadingStaysWithinTheSameMeetingWindow(int width, int height)
    {
        var bounds = new Rectangle(-width, -40, width, height);
        var usual = MeetingPageSpeakerObserver.WeComStatusArea(bounds);
        var expanded = MeetingPageSpeakerObserver.WeComStatusArea(bounds, expanded: true);
        Assert.True(bounds.Contains(expanded));
        Assert.True(expanded.Contains(usual));
        Assert.True(expanded.Top < usual.Top && expanded.Right > usual.Right);
        Assert.True(usual.Contains(bounds.Left + width / 2, bounds.Top + height * 14 / 100));
    }

    [Fact]
    public void ConsistentWeComOcrDoesNotSilentlyChangeANewPersonToAKnownName()
    {
        string[] seen = ["演示代号甲"];
        Assert.Equal("演示代号由", MeetingPageSpeakerObserver.ConfirmOcr("演示代号由", "演示代号由", seen, false));
        Assert.Null(MeetingPageSpeakerObserver.ConfirmOcr("演示代号由", "演示代号由", seen, true));
    }

    [Fact]
    public void FeishuCanUseAKnownNameWhenTheOtherScaleIsBlankButNotAmbiguous()
    {
        string[] seen = ["张雪", "演示代号甲"];
        Assert.Equal("张雪", MeetingPageSpeakerObserver.ConfirmFeishuOcr(default, new("张雪"), seen));
        Assert.Equal("张雪", MeetingPageSpeakerObserver.ConfirmFeishuOcr(new("张雪"), default, seen));
        Assert.Null(MeetingPageSpeakerObserver.ConfirmFeishuOcr(new("张雪"), new(null, Ambiguous: true), seen));
        Assert.Null(MeetingPageSpeakerObserver.ConfirmFeishuOcr(new(null, Incomplete: true), new("张雪"), seen));
        Assert.Null(MeetingPageSpeakerObserver.ConfirmFeishuOcr(new("演示代号申"), default, seen));
        Assert.Null(MeetingPageSpeakerObserver.ConfirmFeishuOcr(new("张雪"), new("演示代号甲"), seen));
    }

    [Fact]
    public void FeishuOcrRequiresAnExactKnownReadingAndUniqueConfirmation()
    {
        string[] seen = ["演示代号甲", "张雪"];
        Assert.Equal("张雪", MeetingPageSpeakerObserver.ConfirmOcr("张雪", "张雪", seen, true));
        Assert.Equal("演示代号甲", MeetingPageSpeakerObserver.ConfirmOcr("演示代号申", "演示代号甲", seen, true));
        Assert.Null(MeetingPageSpeakerObserver.ConfirmOcr("张雪", "张雪", [], true));
        Assert.Null(MeetingPageSpeakerObserver.ConfirmOcr("张雨", "张雪", seen, true));
        Assert.Null(MeetingPageSpeakerObserver.ConfirmOcr("张雪", null, seen, true));
        Assert.Null(MeetingPageSpeakerObserver.ConfirmOcr("演示代号由", "演示代号申", seen, true));
        Assert.Null(MeetingPageSpeakerObserver.ConfirmOcr("演示代号甲", "演示代号申", [.. seen, "演示代号由"], true));
    }

    [Theory]
    [InlineData("企业微信 - 会议")]
    [InlineData("企业微信会议")]
    [InlineData("企业微信—会议")]
    public void WeComTitleSeparatorsCanVaryButTheClientClassMustMatch(string title)
    {
        var view = Mini with { Title = title, ClassName = "Qt5158QWindowToolSaveBits", Bounds = new(0, 0, 303, 171) };
        Assert.True(DingTalkWindowSnapshot.IsFloating(view, MeetingPageProvider.WeCom));
        Assert.False(DingTalkWindowSnapshot.IsFloating(view with { ClassName = "Other" }, MeetingPageProvider.WeCom));
        Assert.False(DingTalkWindowSnapshot.IsFloating(view with { Title = "企业微信会议助手" }, MeetingPageProvider.WeCom));
    }

    [Theory]
    [InlineData("飞书会议", "Chrome_WidgetWin_1", true)]
    [InlineData("周会 — 飞书会议", "Chrome_WidgetWin_0", true)]
    [InlineData("飞书会议｜周会", "Chrome_WidgetWin_1", true)]
    [InlineData("飞书会议助手", "Chrome_WidgetWin_0", false)]
    [InlineData("飞书会议", "Other", false)]
    [InlineData("飞书", "Chrome_WidgetWin_1", false)]
    public void FeishuAcceptsMeetingTitlesOnly(string title, string windowClass, bool expected)
    {
        var view = Mini with { Title = title, ClassName = windowClass };
        Assert.Equal(expected, DingTalkWindowSnapshot.IsFloating(view, MeetingPageProvider.Feishu));
        Assert.Equal(expected, DingTalkWindowSnapshot.IsMain(view with { Bounds = new(0, 0, 900, 600) }, MeetingPageProvider.Feishu));
    }

    [Fact]
    public void AcceptsTheVerifiedMiniWindowShapes()
    {
        var weCom = new DingTalkWindowView(1, 0, 10, new(0, 0, 303, 171), "Qt5158QWindowToolSaveBits", "企业微信-会议");
        var feishu = new DingTalkWindowView(2, 0, 20, new(0, 0, 340, 120), "Chrome_WidgetWin_0", "飞书会议");
        var main = feishu with { Bounds = new(0, 0, 930, 717) };

        Assert.True(DingTalkWindowSnapshot.IsFloating(weCom, MeetingPageProvider.WeCom));
        Assert.True(DingTalkWindowSnapshot.IsFloating(feishu, MeetingPageProvider.Feishu));
        Assert.False(DingTalkWindowSnapshot.IsFloating(feishu, MeetingPageProvider.WeCom));
        Assert.False(DingTalkWindowSnapshot.IsMain(feishu, MeetingPageProvider.Feishu));
        Assert.True(DingTalkWindowSnapshot.IsMain(main, MeetingPageProvider.Feishu));
        Assert.False(DingTalkWindowSnapshot.IsMain(main with { Title = "飞书" }, MeetingPageProvider.Feishu));
    }

    [Fact]
    public void ResolvesOnlyAnUnambiguousKnownNameForAnImageReading()
    {
        Assert.Equal("演示代号甲", MeetingPageSpeakerObserver.ResolveSeenName("演示代号申", ["演示代号甲", "张雪"]));
        Assert.Null(MeetingPageSpeakerObserver.ResolveSeenName("演示代号申", ["演示代号甲", "演示代号由"]));
        Assert.Null(MeetingPageSpeakerObserver.ResolveSeenName("张雨", ["张雪"]));
        Assert.Null(MeetingPageSpeakerObserver.ResolveSeenName("演示代号申", ["张雪"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GreenProfilePicturesNeverCompeteWithAnActualActiveCard(bool withInitials)
    {
        using var image = new Bitmap(1110, 811, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(image);
        g.Clear(Color.FromArgb(38, 40, 42));
        using var green = new SolidBrush(Color.FromArgb(45, 168, 68));
        g.FillEllipse(green, 192, 487, 178, 178);
        g.FillEllipse(green, 740, 487, 178, 178);
        if (withInitials)
        {
            using var penWhite = new Pen(Color.White, 7);
            foreach (var x in new[] { 222, 770 })
            {
                g.DrawRectangle(penWhite, x, 546, 52, 52);
                g.DrawRectangle(penWhite, x + 62, 546, 52, 52);
                g.DrawLine(penWhite, x, 572, x + 114, 572);
            }
        }
        var idle = DingTalkWindowGreenBorder.Find(image, roundedCorners: true);
        Assert.Null(idle.Bounds);
        Assert.False(idle.Ambiguous);
        using var pen = new Pen(green, 2);
        g.DrawRectangle(pen, 10, 395, 540, 360);
        var active = DingTalkWindowGreenBorder.Find(image, roundedCorners: true);
        Assert.False(active.Ambiguous);
        Assert.InRange(active.Bounds!.Value.Width, 538, 544);
        g.DrawRectangle(pen, 558, 395, 540, 360);
        var both = DingTalkWindowGreenBorder.Find(image, roundedCorners: true);
        Assert.True(both.Ambiguous);
        Assert.Null(both.Bounds);
    }

    [Fact]
    public void FindsTheRoundedCardOutlineWithoutCuttingIntoItsLabel()
    {
        using var image = new Bitmap(960, 646, PixelFormat.Format32bppRgb);
        using var graphics = Graphics.FromImage(image);
        using var path = new GraphicsPath();
        var expected = new Rectangle(492, 294, 422, 281);
        path.AddRoundedRectangle(expected, new Size(9, 9));
        using var pen = new Pen(Color.FromArgb(45, 168, 68), 2);
        graphics.DrawPath(pen, path);

        var result = DingTalkWindowGreenBorder.Find(image, roundedCorners: true);
        Assert.False(result.Ambiguous);
        var found = Assert.IsType<Rectangle>(result.Bounds);
        Assert.InRange(found.Left, expected.Left - 2, expected.Left + 2);
        Assert.InRange(found.Right, expected.Right - 2, expected.Right + 2);
        Assert.InRange(found.Bottom, expected.Bottom - 2, expected.Bottom + 2);
    }
}
