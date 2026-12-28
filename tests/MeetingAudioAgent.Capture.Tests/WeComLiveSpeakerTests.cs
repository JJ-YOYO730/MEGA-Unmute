using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.Core.Domain;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class WeComLiveSpeakerTests
{
    private static readonly DingTalkWindowView Host = new(7, 0, 35, new(0, 0, 900, 610), "Qt515QWindowIcon", "企业微信会议");
    private static DingTalkSpeakerSample Frame(int time, string? name, bool available = true, AudioChannel? lane = null)
        => new(time, available, name) { Provider = MeetingPageProvider.WeCom, ReliableName = name != null, LaneHint = lane };

    [Theory]
    [InlineData("张雪的屏幕共享")]
    [InlineData("张雪的屏幕共享（我）")]
    [InlineData("正在发言：张雪的屏幕共享; ")]
    [InlineData("王明正在共享屏幕")]
    [InlineData("Alex's screen")]
    public void ShareTextNeverBecomesAName(string title)
    {
        Assert.False(MeetingPageSpeakerObserver.WeComField(Host, title, 1).Available);
        Assert.False(MeetingPageSpeakerObserver.WeComSpeakingStatus(Host, title, 1).Available);
        var fake = new MeetingSpeakerLabel(title);
        Assert.False(MeetingPageSpeakerObserver.WeComCaption(Host, fake, fake, [], 1).Available);
    }

    [Fact]
    public void SharingMayStayWithOneMemberWhileAnotherTalks()
    {
        var frame = new WeComObservation();
        frame.Add("甲的屏幕共享", true, true);
        frame.Add("甲", true, true);
        Assert.False(frame.Resolve(Host, 100, true).Available);
        frame.AddRow(["乙"], true, false);
        var actual = frame.Resolve(Host, 200, true);
        Assert.Equal("乙", actual.Name);
        Assert.False(actual.ReliableName);
        frame.Add("正在发言：丙;", verified: true);
        Assert.False(frame.Resolve(Host, 300, true).Available);
    }

    [Fact]
    public void OcclusionAllowsAnExplicitStatusOnly()
    {
        var frame = new WeComObservation();
        frame.Add("甲", true, true);
        Assert.False(frame.Resolve(Host, 100, false).Available);
        frame.Add("正在发言：乙;", verified: true);
        var reading = frame.Resolve(Host, 300, false);
        Assert.Equal("乙", reading.Name);
        Assert.False(reading.ReliableName);
        Assert.Equal(Host.Handle, reading.ViewHandle);
        Assert.False(frame.Resolve(Host, 400, true).Available);
    }

    [Fact]
    public void SameRowOnlyAndNoRosterOrMuteInference()
    {
        var frame = new WeComObservation();
        frame.AddRow(["甲"], false, false);
        Assert.False(frame.Resolve(Host, 1, true).Available);
        frame.AddRow(["乙"], true, true);
        Assert.False(frame.Resolve(Host, 2, true).Available);
        frame = new();
        frame.AddRow(["甲", "乙"], true, false);
        Assert.False(frame.Resolve(Host, 3, true).Available);
    }

    [Theory]
    [InlineData("会议甲（我）")]
    [InlineData("正在讲话：会议甲（我）")]
    [InlineData("会议甲（我）正在讲话")]
    public void PreservesTheLocalMarker(string text)
    {
        var result = MeetingPageSpeakerObserver.WeComField(Host, text, 3);
        Assert.Equal("会议甲", result.Name);
        Assert.Equal(AudioChannel.Microphone, result.LaneHint);
    }

    [Theory]
    [InlineData("WeWorkMeetingWindow","main")]
    [InlineData("FloatSpeakingWnd","float")]
    [InlineData("ShareToolbar","share")]
    [InlineData("MemberListWindow","members")]
    [InlineData("ChatShareView",null)]
    [InlineData("BrowserShareToolbar",null)]
    [InlineData("MainWindow",null)]
    public void NarrowSurfaceSelection(string id, string? expected) =>
        Assert.Equal(expected, WeComSpeakerSignals.Surface(id, ""));

    [Fact]
    public void TwoDistinctAudioPeriodsAreRequiredAfterTheNameChange()
    {
        var voice = new WeComSpeechActivity();
        var frames = new[] { Frame(0,"甲"), Frame(400,"甲"), Frame(600,"乙"), Frame(1000,"乙") };
        void Add(int ms) => voice.Record(ms * 441 / 10, 882, 0, 200);
        Add(480);
        Add(620);
        Add(680);
        Assert.False(voice.Filter(frames)![2].Available);
        Add(740);
        var result = voice.Filter(frames)!;
        Assert.Equal("乙", result[2].Name);
        Assert.Equal(600, result[2].AtMs);
        Assert.Equal(AudioChannel.Computer, result[2].LaneHint);
        Assert.Equal("甲", result[0].Name);
    }

    [Fact]
    public void SilenceAndGapsDoNotRearmAStaleName()
    {
        var voice = new WeComSpeechActivity();
        for (int t = 0; t < 3000; t += 20)
            voice.Record(t * 441 / 10, 882, 0, t is >= 600 and < 1400 ? 0 : 200);
        var result = voice.Filter([Frame(0,"甲"), Frame(400,"甲"), Frame(600,"乙"), Frame(1000,"乙"),
            Frame(1400,"甲"), Frame(1800,"甲"), Frame(2000,null,false),Frame(2100,"丁的屏幕共享"),Frame(2500,"丁的屏幕共享")])!;
        Assert.All(result.Skip(2), f => Assert.False(f.Available));
    }

    [Fact]
    public void LocalTagNeverBecomesRemoteAndNoAudioIsRewritten()
    {
        var activity = new WeComSpeechActivity();
        var a = new CaptureTimeline { SpeakerActivity = activity };
        var b = new CaptureTimeline();
        var input = Enumerable.Repeat(0.6f, CaptureTimeline.SampleRate).ToArray();
        static byte[] Record(CaptureTimeline t, float[] input)
        {
            using var output = new MemoryStream();
            t.Put(CaptureChannel.Microphone, 0, input);
            t.WriteUntil(5237, (buffer, size) => output.Write(buffer,0,size));
            t.WriteUntil(input.Length, (buffer, size) => output.Write(buffer,0,size));
            return output.ToArray();
        }
        Assert.Equal(Record(b, input), Record(a, input));
        var result = activity.Filter([Frame(0,null),Frame(100,"我方",true,AudioChannel.Microphone),
            Frame(350,"我方",true,AudioChannel.Microphone),Frame(470,null),Frame(500,"我方"),Frame(780,"我方")])!;
        Assert.Equal("我方",result[1].Name);
        Assert.False(result[4].Available);
        Assert.Equal(AudioChannel.Microphone, result[2].LaneHint);
    }

    [Fact]
    public void NameInTileCannotBePromotedToFloatingSpeaker()
    {
        Assert.True(WeComSpeakerSignals.IsStandaloneField("float", "user_name_", false));
        Assert.False(WeComSpeakerSignals.IsStandaloneField("float", "user_name_", true));
        Assert.False(WeComSpeakerSignals.IsStandaloneField("float", "Card.user_name_", false));
        Assert.False(WeComSpeakerSignals.IsStandaloneField("main", "user_name_", false));
        var frame = new WeComObservation();
        frame.Add("甲", true, true);
        frame.Add("甲的屏幕共享");
        Assert.False(frame.Resolve(Host, 150, true).Available);
    }

    [Fact]
    public void ConflictingLaneHintsCannotBeReassigned()
    {
        var activity = new WeComSpeechActivity();
        var result = activity.Filter([Frame(0,"甲"),Frame(300,"乙",true,AudioChannel.Computer),
            Frame(600,"乙",true,AudioChannel.Microphone)])!;
        Assert.False(result[1].Available);
        Assert.False(result[2].Available);
    }

    [Theory]
    [InlineData("林晓", "正在发言", "", "林晓")]
    [InlineData("林晓", "正在发言", "林晓的屏幕共享", null)]
    [InlineData("林晓", "已静音", "正在发言", null)]
    [InlineData("张雪", "正在讲话", "正在发言：王宁", null)]
    public void SameControlMetadataCannotOverrideShareOrConflicts(string raw, string state, string help, string? expected)
    {
        var frame = new WeComObservation { Sharing = true };
        frame.AddNameWithStatus(raw, state, help);
        var result = frame.Resolve(Host, 99, false);
        Assert.Equal(expected, result.Name);
        Assert.False(result.ReliableName);
    }

    [Fact]
    public void FallbackSurfaceCannotCertifyVoiceEvenWithExactLabel()
    {
        var frame = new WeComObservation();
        frame.Add("正在发言：甲;", verified: true);
        Assert.False(frame.Resolve(Host, 1, true, false).ReliableName);
        Assert.True(frame.Resolve(Host, 1, true, true).ReliableName);
        Assert.False(frame.Resolve(Host, 1, false, true).ReliableName);
        frame.Sharing = true;
        Assert.False(frame.Resolve(Host, 1, true, true).ReliableName);
    }
}
