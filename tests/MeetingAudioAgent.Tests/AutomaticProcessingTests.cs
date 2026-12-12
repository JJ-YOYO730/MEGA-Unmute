using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Tests;

public sealed class AutomaticProcessingTests
{
    [Theory]
    [InlineData(true, true, false, false, false, "等待配置", true, true)]
    [InlineData(true, true, true, false, false, "仅自动转写", true, true)]
    [InlineData(true, true, false, true, false, "仅自动整理纪要", true, true)]
    [InlineData(true, false, true, false, false, "仅自动转写", null, false)]
    [InlineData(false, true, false, true, false, "仅自动整理纪要", null, false)]
    [InlineData(true, true, true, true, false, "全自动运行", true, false)]
    [InlineData(true, true, true, true, true, "转写已暂停", true, false)]
    [InlineData(false, false, true, true, false, "自动运行已关闭", false, false)]
    public void Status_distinguishes_switches_from_credentials_and_queue_pause(
        bool speech, bool minutes, bool speechReady, bool textReady, bool paused, string label, bool? enabled, bool setup)
    {
        var settings = new AppSettings { AutoProcessNewRecordings = speech, AutoGenerateMinutes = minutes };
        var state = AutomaticProcessing.Describe(settings, speechReady, textReady, paused);
        Assert.Equal(label, state.Label);
        Assert.Equal(enabled, state.Enabled);
        Assert.Equal(setup, state.NeedsSetup);
        Assert.Contains("会议自动录音", state.Details);
        Assert.Equal("离线预览", AutomaticProcessing.Describe(settings, speechReady, textReady, paused, readOnly: true).Label);
    }
}
