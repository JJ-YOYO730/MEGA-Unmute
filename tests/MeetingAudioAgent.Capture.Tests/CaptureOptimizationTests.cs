using System.ComponentModel;
using System.Diagnostics;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.Core.Domain;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class CaptureOptimizationTests
{
    private const int Rate = CaptureTimeline.SampleRate;
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(5);
    private static readonly AudioMeeting BuiltIn = new(23, "Feishu", "模拟会议", "default");
    private static readonly AudioMeeting Headset = BuiltIn with { OutputDeviceId = "usb" };

    [Fact]
    public void NonDefaultOutputIsFoundEvenIfAnotherDeviceDisappearsDuringEnumeration()
    {
        var scan = WindowsMeetingAudio.ScanEndpoints(4, index => index switch
        {
            0 => new("default", [], true),
            1 => throw new InvalidOperationException("模拟热插拔"),
            2 => new("usb", [Headset], true),
            _ => new("usb", [Headset], true)
        });
        Assert.Equal(Headset, Assert.Single(scan.Meetings));
        Assert.False(scan.Reliable);
        Assert.True(scan.CanConfirmAbsence(BuiltIn));
        Assert.False(scan.CanConfirmAbsence(BuiltIn with { OutputDeviceId = "unreadable" }));
        Assert.False(WindowsMeetingAudio.ScanEndpoints(0, _ => throw new NotSupportedException()).Reliable);
    }

    [Fact]
    public void StickyLoopbackSwitchesOnlyOnEvidenceOrWhenThePreviousRouteEnds()
    {
        var clock = new ProbeClock();
        var detector = new MeetingAudioDetection(clock);
        detector.Observe(new([BuiltIn], true), Debounce);
        clock.Advance(4);
        detector.Observe(new([BuiltIn], true), Debounce);
        detector.Observe(new([Headset, BuiltIn], true), Debounce);
        Assert.Equal(BuiltIn, detector.Active);

        var playing = Headset with { HasSignal = true };
        var mixed = new AudioSessionScan([playing, BuiltIn], true);
        detector.Observe(mixed, Debounce);
        Assert.Equal(BuiltIn, detector.Active);
        clock.Advance(1);
        detector.Observe(mixed, Debounce);
        Assert.Equal(playing, detector.Active);
        detector.Observe(new([BuiltIn], true), Debounce);
        Assert.Equal(BuiltIn, detector.Active);
        Assert.Null(detector.LostTracking);
    }

    [Fact]
    public void UnreadableCurrentRouteDoesNotTransferToASilentSessionEvenWhenBothReturn()
    {
        var clock = new ProbeClock();
        var detector = ActiveOnBuiltIn(clock);
        var partial = new AudioSessionScan([Headset], false, new HashSet<string> { Headset.OutputDeviceId });
        Assert.Null(partial.Match(BuiltIn));
        detector.Observe(partial, Debounce);
        clock.Advance(3);
        detector.Observe(partial, Debounce);
        Assert.Equal(BuiltIn, detector.Active);
        detector.Observe(new([Headset, BuiltIn], true), Debounce);
        Assert.Equal(BuiltIn, detector.Active);
        detector.Observe(new([Headset], false, new HashSet<string> { BuiltIn.OutputDeviceId }), Debounce);
        Assert.Equal(Headset, detector.Active);
    }

    [Fact]
    public void IncompleteScanDoesNotTransferTheInitialActivationWindowToASilentFallback()
    {
        var clock = new ProbeClock();
        var detector = new MeetingAudioDetection(clock);
        detector.Observe(new([BuiltIn], true), Debounce);
        clock.Advance(4);
        var partial = new AudioSessionScan([Headset], false, new HashSet<string> { Headset.OutputDeviceId });
        detector.Observe(partial, Debounce);
        Assert.Null(detector.Active);
        clock.Advance(4);
        detector.Observe(partial, Debounce);
        Assert.Null(detector.Active);
        var recovered = new AudioSessionScan([Headset, BuiltIn], true);
        detector.Observe(recovered, Debounce);
        clock.Advance(4);
        detector.Observe(recovered, Debounce);
        Assert.Equal(BuiltIn, detector.Active);
    }

    [Fact]
    public void IncompleteRouteScanRequiresSustainedEvidenceOnTheReplacement()
    {
        var clock = new ProbeClock();
        var detector = ActiveOnBuiltIn(clock);
        var playing = Headset with { HasSignal = true };
        var partial = new AudioSessionScan([playing], false, new HashSet<string> { Headset.OutputDeviceId });
        detector.Observe(partial, Debounce);
        Assert.Equal(BuiltIn, detector.Active);
        clock.Advance(1);
        detector.Observe(new([Headset, BuiltIn], true), Debounce);
        detector.Observe(partial, Debounce);
        Assert.Equal(BuiltIn, detector.Active);
        clock.Advance(1);
        detector.Observe(partial, Debounce);
        Assert.Equal(playing, detector.Active);
        detector.Observe(new([BuiltIn, Headset], true), Debounce);
        Assert.Equal(Headset, detector.Active);
    }

    [Fact]
    public void UnverifiedSilentRouteTimesOutWithoutRestartingUntilRecovery()
    {
        var clock = new ProbeClock();
        var detector = ActiveOnBuiltIn(clock);
        var partial = new AudioSessionScan([Headset], false, new HashSet<string> { Headset.OutputDeviceId });
        detector.Observe(partial, Debounce);
        clock.Advance(30);
        detector.Observe(partial, Debounce);
        Assert.Equal(BuiltIn, detector.LostTracking);
        Assert.Null(detector.Active);
        clock.Advance(5);
        detector.Observe(partial, Debounce);
        Assert.Null(detector.Active);
        var restored = new AudioSessionScan([Headset, BuiltIn], true);
        detector.Observe(restored, Debounce);
        Assert.Null(detector.Active);
        clock.Advance(4);
        detector.Observe(restored, Debounce);
        Assert.Equal(BuiltIn, detector.Active);
    }

    private static MeetingAudioDetection ActiveOnBuiltIn(ProbeClock clock)
    {
        var detector = new MeetingAudioDetection(clock);
        detector.Observe(new([BuiltIn], true), Debounce);
        clock.Advance(4);
        detector.Observe(new([BuiltIn], true), Debounce);
        Assert.Equal(BuiltIn, detector.Active);
        return detector;
    }

    [Fact]
    public void PausedOrSuspendedDetectionCannotStartFromStaleEvidence()
    {
        var clock = new ProbeClock();
        var detector = new MeetingAudioDetection(clock);
        var active = new AudioSessionScan([Headset], true);
        detector.Observe(active, Debounce);
        clock.Advance(600);
        detector.Observe(active, Debounce);
        Assert.Null(detector.Active);
        clock.Advance(4);
        detector.Observe(active, Debounce);
        Assert.NotNull(detector.Active);
        detector.Reset();
        clock.Advance(4);
        detector.Observe(active, Debounce);
        Assert.Null(detector.Active);
    }

    [Fact]
    public void SessionIdentityDoesNotTransferToANewProcessWithTheSamePidAndName()
    {
        Assert.False((BuiltIn with { CreatedAt = 1 }).InSameSession(Headset with { CreatedAt = 2 }));
        Assert.True((BuiltIn with { CreatedAt = 1 }).InSameSession(Headset with { CreatedAt = 1 }));
    }

    [Theory]
    [InlineData("meetingrecorder.EXE", true)]
    [InlineData("MeetingRecorder.Trial.exe", true)]
    [InlineData("MeetingRecorder.Trial", true)]
    [InlineData("MeetingRecorderBackup.exe", false)]
    [InlineData("MeetingRecorder.trial.exe.tmp", false)]
    [InlineData("MeetingRecorder.exe.exe", false)]
    public void BothLegacyNamesMatchExactly(string image, bool expected) =>
        Assert.Equal(expected, LegacyMeetingRecorder.IsLegacyImage(image));

    [Fact]
    public void LimitedProcessQueryReadsTheTestHostsIdentityAndParent()
    {
        using var host = Process.GetCurrentProcess();
        var actual = WindowsMeetingAudio.ReadIdentity(host.Id);
        Assert.NotNull(actual);
        Assert.Equal(host.Id, actual.Id);
        Assert.Equal(Path.GetFileNameWithoutExtension(Environment.ProcessPath), actual.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(host.StartTime.ToFileTimeUtc(), actual.CreatedAt);
        Assert.Equal(WindowsMeetingAudio.GetParent(host), actual.ParentId);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(3, false)]
    public void ReusedParentIsNotATrustedRoute(int parentCreated, bool matches)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Feishu" };
        var lookup = WindowsMeetingAudio.FindAllowedProcess(23, allowed,
            pid => pid == 23 ? new(23, "helper", 2, 21) : new(21, "Feishu", parentCreated, 0));
        Assert.Equal(matches, lookup.Match is not null);
        Assert.True(lookup.Reliable);
        Assert.False(WindowsMeetingAudio.FindAllowedProcess(23, allowed, _ => throw new Win32Exception()).Reliable);
        Assert.Null(WindowsMeetingAudio.FindAllowedProcess(Environment.ProcessId, allowed, _ => throw new Exception()).Match);
    }

    [Fact]
    public void IntentionalMuteDoesNotCreateDropoutEventsEvenWithZeroFrames()
    {
        var events = new List<CaptureEvent>();
        var health = new CaptureSignalHealth((at, message) => events.Add(new(at, message)))
            { Muted = true, OutputAvailable = true };
        health.Observe(0, Rate * 60, 0, 0, 0, 0);
        Assert.Null(health.Warning);
        Assert.Empty(events);
        health.Muted = false;
        health.MicrophoneAvailable = true;
        health.Observe(Rate * 60, Rate * 3, 0, 0, 0, 0);
        Assert.Contains("麦克风没有收到声音数据", health.Warning);
        Assert.Equal(TimeSpan.FromMinutes(1), Assert.Single(events).At);
        health.Observe(Rate * 63, Rate, Rate, 0, 500, 0);
        Assert.Null(health.Warning);
        Assert.Equal(TimeSpan.FromSeconds(63), events.Last().At);
        Assert.Contains("已恢复", events.Last().Description);
    }

    [Fact]
    public void InitialAndMidMeetingNearSilenceUseSeparateWindowsAndClearOnSound()
    {
        var events = new List<CaptureEvent>();
        var health = new CaptureSignalHealth((at, message) => events.Add(new(at, message)))
            { MicrophoneAvailable = true, OutputAvailable = true, MeetingOutput = true };
        health.Observe(0, Rate * 8, Rate * 8, Rate * 8, 100, 400);
        Assert.Contains("麦克风持续接近静音", health.Warning);
        health.Observe(Rate * 8, Rate, Rate, Rate, 500, 400);
        Assert.Null(health.Warning);
        health.Observe(Rate * 9, Rate * 44, Rate * 44, 0, 0, 0);
        Assert.Null(health.Warning);
        health.Observe(Rate * 53, Rate, Rate, 0, 0, 0);
        Assert.Contains("麦克风持续接近静音", health.Warning);
        Assert.Contains("电脑声音持续接近静音", health.Warning);
        Assert.DoesNotContain("不可用", health.Warning);
        health.Observe(Rate * 54, Rate * 10, Rate * 10, 0, 800, 0);
        Assert.DoesNotContain("麦克风", health.Warning);
        Assert.Contains("电脑声音", health.Warning);
        health.Finish(Rate * 64);
        Assert.Null(health.Warning);
        Assert.Contains("到录音结束时仍未恢复", events.Last().Description);
        Assert.Contains("00:00:09", events.Last().Description);
        Assert.Contains("00:01:04", events.Last().Description);
    }

    [Fact]
    public void AudibleFallbackIsNotProofThatTheMeetingOutputWasCaptured()
    {
        var events = new List<CaptureEvent>();
        var health = new CaptureSignalHealth((at, message) => events.Add(new(at, message)))
            { MicrophoneAvailable = true, OutputAvailable = true, MeetingOutput = true, WrongOutput = true };
        health.Observe(0, Rate * 2, Rate * 2, Rate * 2, 500, 500);
        Assert.Contains("播放设备与会议输出不一致", health.Warning);
        health.WrongOutput = false;
        health.Observe(Rate * 2, Rate, Rate, 0, 500, 0);
        Assert.Contains("尚未检测到声音", health.Warning);
        health.Observe(Rate * 3, Rate, Rate, Rate, 500, 500);
        Assert.Null(health.Warning);
        Assert.Contains("电脑声音已恢复", events.Last().Description);
    }

    [Theory]
    [InlineData(MeetingPageProvider.DingTalk)]
    [InlineData(MeetingPageProvider.WeCom)]
    [InlineData(MeetingPageProvider.Feishu)]
    public void WrongOutputRetainsPcmButNeverVerifiesNamesEvenBeforeTheWarning(MeetingPageProvider provider)
    {
        var health = new CaptureSignalHealth((_, _) => { })
            { Muted = true, MicrophoneAvailable = true, OutputAvailable = true, MeetingOutput = true };
        var activity = new WeComSpeechActivity(trackLevels: provider == MeetingPageProvider.WeCom);
        var timeline = new CaptureTimeline { Health = health, SpeakerActivity = activity };
        var speech = Enumerable.Repeat(.5f, Rate).ToArray();
        using var pcm = new MemoryStream();
        void Write(long end) => timeline.WriteUntil(end, (buffer, count) => pcm.Write(buffer, 0, count));
        timeline.Put(CaptureChannel.Computer, 0, speech);
        timeline.ObserveOutputRoute(Rate);
        Write(Rate * 3 / 4);
        health.WrongOutput = true;
        timeline.ObserveOutputRoute(Rate);
        // Someone else is audible on the default device. Recovery happens before the
        // last quarter second of this packet has reached the delayed encoder.
        timeline.Put(CaptureChannel.Computer, Rate, speech);
        timeline.ObserveOutputRoute(2 * Rate);
        Write(Rate * 7 / 4);
        health.WrongOutput = false;
        timeline.ObserveOutputRoute(2 * Rate);
        timeline.Put(CaptureChannel.Computer, 2 * Rate, speech);
        Write(3 * Rate);
        Assert.Null(health.Warning);
        Assert.Equal(3 * Rate, timeline.ComputerFrames);
        Assert.Equal(16384, BitConverter.ToInt16(pcm.GetBuffer(), (Rate * 19 / 10) * 4 + 2));
        DingTalkSpeakerSample Named(long at, string name) => new(at, true, name)
        {
            Provider = provider, LaneHint = AudioChannel.Computer, ReliableName = true,
            NameEvidence = MeetingNameEvidence.OcrWithDirectName
        };
        var result = activity.Filter([
            Named(0, "进会"), Named(250, "切换前"), Named(680, "切换前"),
            Named(1000, "无关人声"), Named(1350, "无关人声"), Named(1910, "另一人"),
            Named(2000, "恢复基线"), Named(2220, "切换后"), Named(2700, "切换后")])!;
        Assert.Contains(result, s => s.AtMs == 250 && s.Available && s.Name == "切换前");
        Assert.Contains(result, s => s.AtMs == 2220 && s.Available && s.Name == "切换后");
        var gap = result.Where(s => s.AtMs >= 1000 && s.AtMs < 2000).ToArray();
        Assert.Contains(gap, sample => sample.AtMs == 1910);
        Assert.All(gap, sample =>
        {
            Assert.False(sample.Available);
            Assert.Null(sample.Name);
            Assert.Null(sample.LaneHint);
            Assert.False(sample.ReliableName);
            Assert.Equal(MeetingNameEvidence.None, sample.NameEvidence);
        });
        var interval = Assert.Single(activity.Filter([Named(1050, "无关人声"), Named(1910, "另一人")])!);
        Assert.Equal(new DingTalkSpeakerSample(1000, false, null) { WrongOutputUntilMs = 2000 }, interval);
    }

    [Fact]
    public void WrongRouteShorterThanAHeartbeatBreaksContinuousCandidateEvidence()
    {
        var activity = new WeComSpeechActivity();
        activity.ExcludeOutput(Rate / 2, Rate / 2 + 441);
        DingTalkSpeakerSample Sample(int ms) => new(ms, true, "同名")
        {
            Provider = MeetingPageProvider.WeCom, ReliableName = true, LaneHint = AudioChannel.Computer
        };
        var result = activity.Filter([Sample(0), Sample(400), Sample(800), Sample(1200)])!;
        Assert.Equal([500L, 519L], result.Where(s => !s.Available).Select(s => s.AtMs).ToArray());
        Assert.True(result.Zip(result.Skip(1)).All(pair => pair.First.AtMs < pair.Second.AtMs));
    }

    [Fact]
    public void RepeatedDropoutsProduceSeparateIntervalsAndDoNotRepeatWarningsDuringAnOutage()
    {
        var events = new List<CaptureEvent>();
        var health = new CaptureSignalHealth((at, message) => events.Add(new(at, message)))
            { MicrophoneAvailable = true, MeetingOutput = true };
        for (var second = 0; second < 5; second++)
            health.Observe(Rate * second, Rate, Rate, 0, 500, 0);
        Assert.Contains("电脑声音设备不可用", health.Warning);
        Assert.Single(events);
        health.OutputAvailable = true;
        health.Observe(Rate * 5, Rate, Rate, Rate, 500, 500);
        Assert.Null(health.Warning);
        Assert.Equal(2, events.Count);
        health.OutputAvailable = false;
        health.Observe(Rate * 6, Rate * 2, Rate * 2, 0, 500, 0);
        Assert.Contains("电脑声音设备不可用", health.Warning);
        Assert.Equal(3, events.Count);
        Assert.Equal(TimeSpan.FromSeconds(6), events.Last().At);
    }

    private sealed class ProbeClock : TimeProvider
    {
        private long _elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _elapsed;
        internal void Advance(int seconds) => _elapsed += TimeSpan.FromSeconds(seconds).Ticks;
    }
}
