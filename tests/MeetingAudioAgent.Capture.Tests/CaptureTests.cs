using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MeetingAudioAgent.App;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;
using NAudio.Wave;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class CaptureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "MeetingAudioAgent.Capture.Tests", Guid.NewGuid().ToString("N"));
    private string ArchiveRoot => Path.Combine(_root, "测试归档");
    private string StateRoot => Path.Combine(_root, "state");

    [Fact]
    public async Task DingTalkCaptureUsesFrameTimeAndStopsReadingWhenDisabled()
    {
        var clock = new TestClock();
        var options = new RecordingCaptureOptions { ArchiveRoot = ArchiveRoot };
        var registered = new TaskCompletionSource<CapturedRecording>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        async Task<DingTalkWindowReading> Read(int processId, CancellationToken ct)
        {
            Assert.Equal(725, processId);
            if (Interlocked.Increment(ref reads) == 1)
            {
                firstRead.TrySetResult();
                await releaseFrame.Task.WaitAsync(ct);
                var frameTime = clock.GetTimestamp();
                clock.Advance(TimeSpan.FromMilliseconds(750));
                return new(true, "测试发言人", frameTime);
            }
            nextRead.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return default;
        }

        var platform = TestPlatform(clock, new FakeEndpoints(clock)) with
        {
            Scan = _ => new([new(725, "DingTalk", "测试会议", "test-out")], true),
            CreateDingTalkSpeakerReader = () => Read
        };
        await using var controller = new RecordingCaptureController(() => options, value => options = value,
            (capture, _) => { registered.TrySetResult(capture); return Task.CompletedTask; }, StateRoot, false, platform);
        var timeout = TimeSpan.FromSeconds(6);
        await controller.InitializeAsync();
        await controller.StartManualAsync();
        Assert.Equal(0, Volatile.Read(ref reads));

        clock.Advance(1);
        await controller.UpdateOptionsAsync(value => value with { MeetingPageSpeakerLabelsEnabled = true });
        await firstRead.Task.WaitAsync(timeout);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        releaseFrame.SetResult();
        await nextRead.Task.WaitAsync(timeout);
        await controller.UpdateOptionsAsync(value => value with { MeetingPageSpeakerLabelsEnabled = false });
        clock.Advance(TimeSpan.FromMilliseconds(200));
        await controller.StopAsync().WaitAsync(timeout);

        var recording = await registered.Task.WaitAsync(timeout);
        var observations = Assert.IsAssignableFrom<IReadOnlyList<MeetingAudioAgent.Core.Domain.DingTalkSpeakerSample>>(recording.DingTalkSpeakerSamples);
        var named = Assert.Single(observations, sample => sample.Name is not null);
        Assert.Equal(1250, named.AtMs);
        Assert.Equal("测试发言人", named.Name);
        Assert.Contains(observations, sample => sample.AtMs == 2000 && !sample.Available);
    }

    [Theory]
    [InlineData("wwmapp", MeetingPageProvider.WeCom, null)]
    [InlineData("Feishu", MeetingPageProvider.Feishu, AudioChannel.Computer)]
    public async Task SupportedMeetingCapturePersistsPageProvenance(string process, MeetingPageProvider expectedSource, AudioChannel? lane)
    {
        var clock = new TestClock();
        var options = new RecordingCaptureOptions { ArchiveRoot = ArchiveRoot, MeetingPageSpeakerLabelsEnabled = true };
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = new TaskCompletionSource<CapturedRecording>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        async Task<DingTalkWindowReading> Read(int processId, CancellationToken ct)
        {
            Assert.Equal(725, processId);
            if (Interlocked.Increment(ref reads) == 1)
            {
                firstRead.TrySetResult();
                await releaseFrame.Task.WaitAsync(ct);
                clock.Advance(TimeSpan.FromMilliseconds(300));
                return new(true, "测试发言人", clock.GetTimestamp()) { ViewHandle = 43, ReliableName = true, LaneHint = lane };
            }
            nextRead.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return default;
        }
        var platform = TestPlatform(clock, new FakeEndpoints(clock)) with
        {
            Scan = _ => new([new(725, process, "测试会议", "test-out")], true),
            CreateMeetingPageSpeakerReader = provider =>
            {
                Assert.Equal(expectedSource, provider);
                return Read;
            }
        };
        await using var controller = new RecordingCaptureController(() => options, value => options = value,
            (capture, _) => { registered.TrySetResult(capture); return Task.CompletedTask; }, StateRoot, false, platform);
        var timeout = TimeSpan.FromSeconds(6);
        await controller.InitializeAsync();
        await controller.StartManualAsync();
        await firstRead.Task.WaitAsync(timeout);
        clock.Advance(1);
        releaseFrame.TrySetResult();
        await nextRead.Task.WaitAsync(timeout);
        clock.Advance(TimeSpan.FromMilliseconds(200));
        await controller.StopAsync().WaitAsync(timeout);

        var recording = await registered.Task.WaitAsync(timeout);
        var observation = Assert.Single(recording.DingTalkSpeakerSamples!, sample => sample.Name is not null);
        Assert.Equal(expectedSource, observation.Provider);
        Assert.Equal(lane, observation.LaneHint);
        Assert.True(observation.ReliableName);
        Assert.Equal(1300, observation.AtMs);
        Assert.Contains(recording.DingTalkSpeakerSamples!, sample => !sample.Available && sample.Provider == expectedSource);
    }

    [Fact]
    public void TimelinePreservesGapsAndOnlyErasesMicrophoneAtTheMuteBoundary()
    {
        var timeline = new CaptureTimeline();
        timeline.Put(CaptureChannel.Microphone, 0, [0.5f, 0.5f, 0.5f, 0.5f]);
        timeline.Put(CaptureChannel.Computer, 1, [-0.5f, -0.5f, -0.5f, -0.5f]);
        timeline.EraseMicrophoneFrom(2);
        timeline.Put(CaptureChannel.Microphone, 5, [0.25f]);
        using var pcm = new MemoryStream();

        timeline.WriteUntil(7, (buffer, length) => pcm.Write(buffer, 0, length));

        var bytes = pcm.ToArray();
        short[] left = [16384, 16384, 0, 0, 0, 8192, 0];
        short[] right = [0, -16384, -16384, -16384, -16384, 0, 0];
        for (var i = 0; i < left.Length; i++)
        {
            Assert.Equal(left[i], BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i * 4)));
            Assert.Equal(right[i], BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i * 4 + 2)));
        }
        Assert.Equal(3, timeline.MicrophoneFrames);
        Assert.Equal(4, timeline.ComputerFrames);
    }

    [Fact]
    public void NativePacketTimestampsPreserveTheOffsetAcrossDifferentSampleRates()
    {
        var timeline = new CaptureTimeline();
        var mic = new CapturePacketConverter(new WaveFormat(16_000, 16, 1));
        var output = new CapturePacketConverter(new WaveFormat(48_000, 16, 2));
        var micData = PcmPacket(160, 1, 12000);
        var outputData = PcmPacket(480, 2, -7000);
        mic.Append(timeline, CaptureChannel.Microphone, new(micData, 160, 0, false, false, false),
            TimeSpan.FromMilliseconds(5).Ticks, TimeSpan.FromMilliseconds(20).Ticks, 0);
        output.Append(timeline, CaptureChannel.Computer, new(outputData, 480, 0, false, false, false),
            0, TimeSpan.FromMilliseconds(20).Ticks, 0);
        using var pcm = new MemoryStream();
        timeline.WriteUntil(1000, (buffer, length) => pcm.Write(buffer, 0, length));
        var bytes = pcm.ToArray();

        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(100 * 4)));
        Assert.Equal(-7000, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(100 * 4 + 2)));
        Assert.Equal(12000, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(300 * 4)));
        Assert.Equal(-7000, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(300 * 4 + 2)));
        Assert.Equal(12000, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(600 * 4)));
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(600 * 4 + 2)));
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(730 * 4)));
    }

    [Fact]
    public void EncoderProducesStereoAt44100AndRightChannelCannotLeakIntoMutedLeft()
    {
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "stereo.mp3");
        WriteSynthesizedMp3(file);
        using (var source = File.OpenRead(file))
        {
            var frame = Assert.IsType<Mp3Frame>(Mp3Frame.LoadFromStream(source));
            Assert.Equal(44100, frame.SampleRate);
            Assert.Equal(ChannelMode.Stereo, frame.ChannelMode);
        }

        using var decoder = new Mp3FileReader(file);
        Assert.Equal(2, decoder.WaveFormat.Channels);
        Assert.Equal(44100, decoder.WaveFormat.SampleRate);
        using var pcm = new MemoryStream();
        decoder.CopyTo(pcm);
        var audio = pcm.ToArray();
        Assert.True(Rms(audio, 0, 0.25, 0.75) > 0.1);
        Assert.True(Rms(audio, 1, 1.25, 1.75) > 0.1);
        Assert.True(Rms(audio, 0, 1.25, 1.75) < 0.002);
    }

    [Fact]
    public async Task InterruptedMp3IsRecoveredToCompleteFramesWithPersistentReceipt()
    {
        var archive = new CaptureArchive(StateRoot);
        var entry = archive.Prepare(ArchiveRoot, "模拟会议", null, DateTimeOffset.Now, automatic: false);
        WriteSynthesizedMp3(entry.PartialPath);
        using (var partial = new FileStream(entry.PartialPath, FileMode.Open, FileAccess.Write)) partial.SetLength(partial.Length - 125);
        var truncatedBytes = new FileInfo(entry.PartialPath).Length;

        var restored = Assert.Single(new CaptureArchive(StateRoot).Load());
        Assert.Equal(CaptureFileState.Recording, restored.State);
        Assert.True(CaptureArchive.Pending(restored).CanRecover);
        var sealedEntry = archive.Recover(restored);
        Assert.False(File.Exists(entry.FinalPath));
        Assert.Equal(truncatedBytes, new FileInfo(entry.PartialPath).Length);
        var result = await archive.PublishAsync(sealedEntry);

        Assert.True(result.Interrupted);
        Assert.True(File.Exists(archive.ReceiptPath(entry)));
        Assert.True(new FileInfo(result.FilePath).Length < truncatedBytes);
        using (var receipt = JsonDocument.Parse(File.ReadAllText(archive.ReceiptPath(entry))))
        {
            Assert.Equal(2, receipt.RootElement.GetProperty("schemaVersion").GetInt32());
            var audio = File.ReadAllBytes(result.FilePath);
            Assert.Equal(audio.LongLength, receipt.RootElement.GetProperty("fileLength").GetInt64());
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(audio)), receipt.RootElement.GetProperty("sha256").GetString());
        }
        using (var recovered = new Mp3FileReader(result.FilePath))
            Assert.InRange((recovered.TotalTime - result.Duration).Duration(), TimeSpan.Zero, TimeSpan.FromMilliseconds(30));
        Assert.Equal(result, await archive.PublishAsync(Assert.Single(archive.Load())));
        var beforeMutation = File.ReadAllBytes(result.FilePath);
        var changedAudio = beforeMutation.ToArray();
        changedAudio[^1] ^= 1;
        File.WriteAllBytes(result.FilePath, changedAudio);
        await Assert.ThrowsAsync<InvalidDataException>(() => archive.PublishAsync(sealedEntry));
        File.WriteAllBytes(result.FilePath, beforeMutation);
        archive.Acknowledge(sealedEntry);
        Assert.Empty(archive.Load());
        Assert.False(File.Exists(entry.PartialPath));
        Assert.True(File.Exists(result.FilePath));
        Assert.True(File.Exists(archive.ReceiptPath(entry)));
    }

    [Fact]
    public void DetectionRequiresContinuousActivationAndDoesNotEndOnAnUnreadableScan()
    {
        var clock = new TestClock();
        var detector = new MeetingAudioDetection(clock);
        var testMeeting = new AudioMeeting(22, "Feishu", "模拟会议", "test-out");
        var active = new AudioSessionScan([testMeeting], true);
        var absent = new AudioSessionScan([], true);
        var debounce = TimeSpan.FromSeconds(5);
        detector.Observe(active, debounce);
        clock.Advance(3);
        detector.Observe(absent, debounce);
        clock.Advance(3);
        detector.Observe(active, debounce);
        Assert.Null(detector.Active);
        clock.Advance(4);
        detector.Observe(active, debounce);
        Assert.Equal(testMeeting, detector.Active);

        detector.Observe(absent, debounce);
        clock.Advance(6);
        detector.Observe(AudioSessionScan.Unavailable, debounce);
        Assert.Equal(testMeeting, detector.Active);
        detector.Observe(absent, debounce);
        clock.Advance(5);
        detector.Observe(absent, debounce);
        Assert.Null(detector.Active);
    }

    [Fact]
    public void CompleteRecordedEndpointCanConfirmTheEndDespiteAnUnrelatedScanFailure()
    {
        var clock = new TestClock();
        var detector = new MeetingAudioDetection(clock);
        var meeting = new AudioMeeting(29, "Teams", "模拟会议", "meeting-out");
        var debounce = TimeSpan.FromSeconds(5);
        var positiveScan = new AudioSessionScan([meeting], true);
        detector.Observe(positiveScan, debounce);
        clock.Advance(4);
        detector.Observe(positiveScan, debounce);
        var scopedAbsence = new AudioSessionScan([], false, new HashSet<string> { "meeting-out" });
        detector.Observe(scopedAbsence, debounce);
        clock.Advance(5);
        detector.Observe(scopedAbsence, debounce);

        Assert.Null(detector.Active);
        Assert.Null(detector.LostTracking);
    }

    [Fact]
    public void LegacyMigrationCopiesOnlyRecordingPreferencesAndHonorsRememberChoice()
    {
        Directory.CreateDirectory(_root);
        var legacy = Path.Combine(_root, "settings.json");
        File.WriteAllText(legacy, """
            { "OutputDirectory": "C:\\old-audio", "AutoRecordMeetings": true,
              "WhitelistedProcesses":["Feishu","Zoom"], "DebounceSeconds":9,
              "RememberMicrophoneDevice":false, "MicrophoneDeviceId":"forgotten-id", "FollowMeetingMicrophoneMute":false }
            """);
        var preferences = LegacyMeetingRecorder.ReadPreferences(new() { ArchiveRoot = ArchiveRoot }, legacy);

        Assert.Equal(ArchiveRoot, preferences.ArchiveRoot);
        Assert.False(preferences.AutoRecordMeetings);
        Assert.Equal(new[] { "Feishu", "Zoom" }, preferences.AllowedProcesses);
        Assert.Equal(9, preferences.EndDebounceSeconds);
        Assert.False(preferences.FollowMeetingMicrophoneMute);
        Assert.Equal("", preferences.MicrophoneDeviceId);
        Assert.Same(preferences, LegacyMeetingRecorder.ReadPreferences(preferences, legacy));
    }

    [Fact]
    public async Task TrueExitSealsManualRecordingForReplayWithOriginalRootSnapshot()
    {
        var endpoints = new FakeEndpoints(TimeProvider.System);
        var options = new RecordingCaptureOptions { ArchiveRoot = ArchiveRoot };
        var captures = new List<CapturedRecording>();
        Task Register(CapturedRecording capture, CancellationToken _)
        {
            Assert.True(File.Exists(capture.FilePath));
            var receiptPath = Path.Combine(StateRoot, "capture-metadata", capture.Id.ToString("N") + ".capture.json");
            using var sidecar = JsonDocument.Parse(File.ReadAllText(receiptPath));
            Assert.Equal(capture.Id, sidecar.RootElement.GetProperty("id").GetGuid());
            captures.Add(capture);
            return Task.CompletedTask;
        }
        var controller = new RecordingCaptureController(() => options, value => options = value,
            Register, StateRoot, false, TestPlatform(TimeProvider.System, endpoints));

        await using (controller)
        {
            await controller.InitializeAsync();
            await controller.StartManualAsync();
            Assert.True(controller.Current.IsRecording);
            await controller.UpdateOptionsAsync(value => value with { MicrophoneDeviceId = "bad" });
            Assert.Equal("", controller.Options.MicrophoneDeviceId);
            await controller.UpdateOptionsAsync(value => value with { MicrophoneDeviceId = "new-mic", ArchiveRoot = Path.Combine(_root, "next") });
            Assert.Equal("new-mic", controller.Options.MicrophoneDeviceId);
            await Task.Delay(300);
        }

        var entry = Assert.Single(new CaptureArchive(StateRoot).Load());
        Assert.Equal(CaptureFileState.ReadyToRegister, entry.State);
        Assert.True(File.Exists(entry.PartialPath));
        Assert.Empty(captures);
        await using var replay = new RecordingCaptureController(() => options, _ => { }, Register,
            StateRoot, false, TestPlatform(TimeProvider.System, endpoints));
        await replay.InitializeAsync();
        await WaitForAsync(() => !replay.Current.IsRegistering && replay.Current.Pending.Count == 0);

        var capture = Assert.Single(captures);
        Assert.Equal(ArchiveRoot, capture.ArchiveRoot);
        Assert.StartsWith(ArchiveRoot, capture.FilePath);
        Assert.Equal("原始录音.mp3", Path.GetFileName(capture.FilePath));
        Assert.Equal(4, Path.GetRelativePath(ArchiveRoot, capture.FilePath).Split(Path.DirectorySeparatorChar).Length);
        Assert.False(capture.Interrupted);
        Assert.True(capture.Duration < TimeSpan.FromSeconds(10));
        Assert.All(endpoints.Opened, device => Assert.True(device.Stopped));
        Assert.Equal("new-mic", controller.Current.Report?.Microphone);
    }

    [Fact]
    public async Task CompanionChecksMeetingAudioOnDemandWithoutStartingTheRecorder()
    {
        var clock = new TestClock();
        var endpoints = new FakeEndpoints(clock);
        var meetingPresent = true;
        var scans = 0;
        var meeting = new AudioMeeting(22, "Zoom", "模拟会议", "test-out");
        var platform = TestPlatform(clock, endpoints) with
        {
            Scan = _ =>
            {
                Interlocked.Increment(ref scans);
                return new(meetingPresent ? [meeting] : [], true);
            }
        };
        await using var controller = new RecordingCaptureController(
            () => new RecordingCaptureOptions { ArchiveRoot = ArchiveRoot, AutoRecordMeetings = false },
            _ => { }, (_, _) => Task.CompletedTask, StateRoot, false, platform);

        await controller.InitializeAsync();
        Assert.Equal(0, Volatile.Read(ref scans));
        Assert.True(controller.DetectMeetingAudioForCompanion());
        meetingPresent = false;
        Assert.False(controller.DetectMeetingAudioForCompanion());
        Assert.Equal(2, Volatile.Read(ref scans));
        Assert.False(controller.Current.IsRecording);
        Assert.Empty(endpoints.Opened);
    }

    [Fact]
    public async Task ShortAutomaticCaptureStaysLocalAndManualStopSuppressesTheSameMeeting()
    {
        var clock = new TestClock();
        var endpoints = new FakeEndpoints(clock);
        var options = new RecordingCaptureOptions { ArchiveRoot = ArchiveRoot, AutoRecordMeetings = true, EndDebounceSeconds = 1 };
        var meeting = new AudioMeeting(22, "Zoom", "模拟会议", "test-out");
        var captures = new List<CapturedRecording>();
        var scanCount = 0;
        var currentMeeting = meeting;
        AudioSessionScan Scan(IReadOnlyList<string> _)
        {
            Interlocked.Increment(ref scanCount);
            var active = Volatile.Read(ref currentMeeting);
            return active is not null ? new([active], true) : new([], true);
        }
        var platform = TestPlatform(clock, endpoints) with { Scan = Scan };
        await using var controller = new RecordingCaptureController(() => options, value => options = value,
            (capture, _) => { captures.Add(capture); return Task.CompletedTask; }, StateRoot, false, platform);

        await controller.InitializeAsync();
        await StartAutomaticAsync(controller, clock, () => Volatile.Read(ref scanCount));
        clock.Advance(2);
        await controller.StopAsync();
        Assert.True(controller.Current.AutoRecordSuppressed);
        Assert.Empty(captures);
        var partial = Assert.Single(controller.Current.Pending);
        Assert.True(partial.CanRecover);
        Assert.False(partial.ReadyToRegister);

        var before = Volatile.Read(ref scanCount);
        clock.Advance(5);
        await WaitForAsync(() => Volatile.Read(ref scanCount) > before);
        Assert.False(controller.Current.IsRecording);
        Assert.True(controller.Current.AutoRecordSuppressed);

        Volatile.Write(ref currentMeeting, null!);
        clock.Advance(2);
        before = Volatile.Read(ref scanCount);
        await WaitForAsync(() => Volatile.Read(ref scanCount) > before);
        clock.Advance(2);
        await WaitForAsync(() => !controller.Current.AutoRecordSuppressed);
        await controller.RecoverAsync(partial.Id);
        await WaitForAsync(() => !controller.Current.IsRegistering && controller.Current.Pending.Count == 0);
        Assert.True(Assert.Single(captures).Interrupted);
    }

    [Fact]
    public async Task ManualMuteKeepsPlaybackRunningAndMatchingLegacyProcessBlocksCapture()
    {
        var clock = new TestClock();
        var endpoints = new FakeEndpoints(clock);
        var options = new RecordingCaptureOptions { ArchiveRoot = ArchiveRoot };
        var holdingLegacyLease = true;
        var platform = TestPlatform(clock, endpoints) with
        {
            IsLegacyRunning = () => Volatile.Read(ref holdingLegacyLease),
            TryReserve = () => Volatile.Read(ref holdingLegacyLease) ? null : new NoOpReservation()
        };
        await using var controller = new RecordingCaptureController(() => options, _ => { }, (_, _) => Task.CompletedTask,
            StateRoot, false, platform);
        await controller.InitializeAsync();
        await controller.StartManualAsync();
        Assert.False(controller.Current.CanStart);
        Assert.Empty(endpoints.Opened);

        Volatile.Write(ref holdingLegacyLease, false);
        await controller.StartManualAsync();
        Assert.True(controller.Current.IsRecording);
        clock.Advance(1);
        await WaitForAsync(() => controller.Current.Report?.MicrophoneFrames > 0);
        await controller.SetManualMicrophoneMutedAsync(true);
        clock.Advance(1);
        await WaitForAsync(() => controller.Current.Report?.MicrophoneMuteReason == "手动关闭麦克风");
        await controller.StopAsync();

        var report = Assert.IsType<CaptureReport>(controller.Current.Report);
        Assert.InRange(report.MicrophoneFrames, CaptureTimeline.SampleRate - 441, CaptureTimeline.SampleRate);
        Assert.Equal(2 * CaptureTimeline.SampleRate, report.ComputerFrames);
        Assert.True(report.MicrophoneSilentFrames >= CaptureTimeline.SampleRate);
        Assert.False(controller.Current.ManualMicrophoneMute);
    }

    [Theory]
    [InlineData("devices", "设备均已中断")]
    [InlineData("competing", "其他 MeetingRecorder")]
    [InlineData("detection", "持续无法确认会议音频活动")]
    public async Task InterruptedAutomaticCaptureOnlyRegistersAfterRecovery(string disturbance, string expected)
    {
        var clock = new TestClock();
        var endpoints = new FakeEndpoints(clock);
        var options = new RecordingCaptureOptions { ArchiveRoot = ArchiveRoot, AutoRecordMeetings = true };
        var meeting = new AudioMeeting(23, "Zoom", "模拟中断", "test-out");
        var captures = new List<CapturedRecording>();
        var scanCount = 0;
        var competing = false;
        var readable = true;
        var platform = TestPlatform(clock, endpoints) with
        {
            Scan = _ =>
            {
                Interlocked.Increment(ref scanCount);
                return Volatile.Read(ref readable) ? new([meeting], true) : AudioSessionScan.Unavailable;
            },
            IsLegacyProcessRunning = () => Volatile.Read(ref competing)
        };
        await using var controller = new RecordingCaptureController(() => options, _ => { },
            (capture, _) => { captures.Add(capture); return Task.CompletedTask; }, StateRoot, false, platform);
        await controller.InitializeAsync();
        await StartAutomaticAsync(controller, clock, () => Volatile.Read(ref scanCount));
        clock.Advance(11);
        await WaitForAsync(() => controller.Current.Report?.Duration >= TimeSpan.FromSeconds(11));

        if (disturbance == "devices") endpoints.Connected = false;
        if (disturbance == "competing") Volatile.Write(ref competing, true);
        if (disturbance == "detection") Volatile.Write(ref readable, false);
        var observed = Volatile.Read(ref scanCount);
        clock.Advance(1);
        if (disturbance == "devices")
        {
            await WaitForAsync(() => controller.Current.Report?.Events.Any(item => item.Description.Contains("正在尝试重新连接")) == true);
            Assert.True(controller.Current.IsRecording);
            Assert.Empty(controller.Current.Pending);
            clock.Advance(6);
        }
        if (disturbance == "detection")
        {
            await WaitForAsync(() => Volatile.Read(ref scanCount) > observed);
            await controller.RefreshOptionsAsync();
            Assert.True(controller.Current.IsRecording);
            clock.Advance(30);
        }
        await WaitForAsync(() => controller.Current.Pending.Count == 1);

        var pending = Assert.Single(controller.Current.Pending);
        Assert.Contains(expected, pending.Message);
        Assert.False(pending.ReadyToRegister);
        Assert.True(pending.CanRecover);
        Assert.EndsWith(".mp3.partial", pending.LocalPath);
        Assert.True(controller.Current.Report?.Duration >= TimeSpan.FromSeconds(11));
        Assert.Empty(captures);
        await controller.RecoverAsync(pending.Id);
        await WaitForAsync(() => !controller.Current.IsRegistering && controller.Current.Pending.Count == 0);

        var recovered = Assert.Single(captures);
        Assert.True(recovered.Interrupted);
        Assert.Empty(controller.Current.Pending);
    }

    [Fact]
    public async Task DualEndpointDropoutRetriesAndContinuesTheSameRecording()
    {
        var clock = new TestClock();
        var endpoints = new FakeEndpoints(clock);
        var options = new RecordingCaptureOptions { ArchiveRoot = ArchiveRoot };
        var archive = new CaptureArchive(StateRoot);
        var entry = archive.Prepare(ArchiveRoot, "短时断开重连", null, clock.GetLocalNow(), automatic: false);
        var worker = new WasapiCaptureRecording(entry, options, null, endpoints, clock, clock.GetTimestamp());
        try
        {
            Assert.True(await worker.Started.WaitAsync(TimeSpan.FromSeconds(5)));
            clock.Advance(1);
            await WaitForAsync(() => worker.Report.ComputerFrames > 0);

            endpoints.Connected = false;
            clock.Advance(1);
            await WaitForAsync(() => worker.Report.Events.Any(item => item.Description.Contains("正在尝试重新连接")));
            var attempts = endpoints.OpenAttempts;
            clock.Advance(TimeSpan.FromMilliseconds(400));
            await WaitForAsync(() => endpoints.OpenAttempts > attempts);
            Assert.False(worker.Completion.IsCompleted);

            endpoints.Connected = true;
            clock.Advance(TimeSpan.FromMilliseconds(400));
            await WaitForAsync(() => worker.Report.Events.Any(item => item.Description.Contains("已重新连接")));
            clock.Advance(1);
            var result = await worker.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(result.Failure);
            Assert.Equal(entry.Id, result.Report.Id);
            Assert.True(result.Report.FramesWritten > 0);
            Assert.True(result.Report.MicrophoneSilentFrames > 0);
            Assert.True(result.Report.ComputerSilentFrames > 0);
        }
        finally { await worker.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Theory]
    [InlineData("expired", "已过期")]
    [InlineData("unknown", "无法确认会议客户端静音状态")]
    [InlineData("timeout", "读取会议静音状态超时")]
    [InlineData("unverified", "客户端安装路径未通过验证")]
    [InlineData("nonunique", "会议上下文无法唯一确认")]
    [InlineData("disabled", "会议静音跟随已关闭")]
    [InlineData("unmuted", "已确认会议客户端麦克风开启")]
    public async Task OnlyFreshConfirmedMeetingMuteStopsMicrophoneFrames(string change, string status)
    {
        var clock = new TestClock();
        var endpoints = new FakeEndpoints(clock);
        var options = new RecordingCaptureOptions { ArchiveRoot = ArchiveRoot };
        var entry = new CaptureArchive(StateRoot).Prepare(ArchiveRoot, "会议静音退化", null, clock.GetLocalNow(), automatic: false);
        var worker = new WasapiCaptureRecording(entry, options, null, endpoints, clock, clock.GetTimestamp());
        try
        {
            Assert.True(await worker.Started.WaitAsync(TimeSpan.FromSeconds(5)));
            worker.SetMeetingMute(new(MeetingMuteState.Muted, clock.GetTimestamp(), "已确认会议客户端静音"));
            clock.Advance(1);
            await WaitForAsync(() => worker.Report.Duration >= TimeSpan.FromSeconds(1));
            var muted = worker.Report;
            Assert.True(worker.MeetingMuted);
            Assert.Equal("会议客户端已静音", muted.MicrophoneMuteReason);
            Assert.Equal(0, muted.MicrophoneFrames);
            Assert.True(muted.ComputerFrames > 0);

            if (change == "expired") clock.Advance(MeetingMuteObservation.MaximumAge);
            else
            {
                var state = change switch
                {
                    "unverified" => MeetingMuteState.UnverifiedInstallation,
                    "disabled" => MeetingMuteState.Disabled,
                    "unmuted" => MeetingMuteState.Unmuted,
                    _ => MeetingMuteState.Unknown
                };
                worker.SetMeetingMute(new(state, clock.GetTimestamp(), status));
                clock.Advance(TimeSpan.FromMilliseconds(500));
            }
            await WaitForAsync(() => worker.Report.MicrophoneMuteReason is null && worker.Report.MeetingMuteStatus.Contains(status));

            clock.Advance(TimeSpan.FromMilliseconds(750));
            await WaitForAsync(() => worker.Report.MicrophoneFrames > 0);
            Assert.False(worker.MeetingMuted);
            Assert.True(worker.Report.ComputerFrames > muted.ComputerFrames);
            Assert.Contains(worker.Report.Events, item => item.Description == "麦克风录音恢复");
        }
        finally { await worker.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task CanRestartWhilePriorCaptureRegistrationIsBlockedAndQueueStaysSerial()
    {
        var clock = new TestClock();
        var endpoints = new FakeEndpoints(clock);
        var options = new RecordingCaptureOptions { ArchiveRoot = ArchiveRoot };
        var firstRegistration = new TaskCompletionSource<CapturedRecording>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRegistration = new TaskCompletionSource<CapturedRecording>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        await using var controller = new RecordingCaptureController(() => options, _ => { }, async (capture, token) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                firstRegistration.SetResult(capture);
                await releaseFirst.Task.WaitAsync(token);
            }
            else
            {
                secondRegistration.SetResult(capture);
                await releaseSecond.Task.WaitAsync(token);
            }
        }, StateRoot, false, TestPlatform(clock, endpoints));

        await controller.InitializeAsync();
        await controller.StartManualAsync();
        clock.Advance(1);
        await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var first = await firstRegistration.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(controller.Current.CanStart);
        Assert.True(controller.Current.IsRegistering);
        Assert.False(controller.Current.IsSaving);
        Assert.True(Assert.Single(controller.Current.Pending).ReadyToRegister);

        // Clicking recovery for the already queued job cannot duplicate its registration.
        await controller.RecoverAsync(first.Id).WaitAsync(TimeSpan.FromSeconds(5));
        await controller.StartManualAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(controller.Current.IsRecording);
        var secondId = Assert.IsType<CaptureReport>(controller.Current.Report).Id;
        Assert.NotEqual(first.Id, secondId);
        clock.Advance(1);
        await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(controller.Current.CanStart);
        Assert.Equal(1, Volatile.Read(ref attempts));
        Assert.Equal(2, controller.Current.Pending.Count);

        releaseFirst.SetResult();
        var second = await secondRegistration.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(secondId, second.Id);
        Assert.Equal(second.Id, controller.Current.Report?.Id);
        releaseSecond.SetResult();
        await WaitForAsync(() => !controller.Current.IsRegistering && controller.Current.Pending.Count == 0);
        Assert.Equal(2, Volatile.Read(ref attempts));
        Assert.Equal(second.FilePath, controller.Current.LastSavedPath);
    }

    [Fact]
    public async Task PendingRegistrationReplaysOnNextInitialization()
    {
        var options = new RecordingCaptureOptions { ArchiveRoot = ArchiveRoot };
        var platform = TestPlatform(TimeProvider.System, new FakeEndpoints(TimeProvider.System));
        var attempts = new List<CapturedRecording>();
        await using (var controller = new RecordingCaptureController(() => options, _ => { }, (recording, _) =>
            {
                attempts.Add(recording);
                throw new IOException("fixture registration failure");
            }, StateRoot, false, platform))
        {
            await controller.InitializeAsync();
            await controller.StartManualAsync();
            await Task.Delay(100);
            await controller.StopAsync();
            await WaitForAsync(() => !controller.Current.IsRegistering);
            Assert.True(Assert.Single(controller.Current.Pending).ReadyToRegister);
            Assert.Contains("fixture registration failure", controller.Current.Issue);
        }

        var beginReplay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var interruptedReplay = new RecordingCaptureController(() => options, _ => { }, async (recording, token) =>
        {
            attempts.Add(recording);
            beginReplay.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, StateRoot, false, platform))
        {
            await interruptedReplay.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await beginReplay.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(interruptedReplay.Current.IsRegistering);
            Assert.True(interruptedReplay.Current.CanStart);
            await interruptedReplay.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Assert.Single(interruptedReplay.Current.Pending).ReadyToRegister);
            Assert.True(File.Exists(attempts[0].FilePath));
        }

        await using var replay = new RecordingCaptureController(() => options, _ => { }, (recording, _) =>
        {
            attempts.Add(recording);
            return Task.CompletedTask;
        }, StateRoot, false, platform);
        await replay.InitializeAsync();
        await WaitForAsync(() => !replay.Current.IsRegistering && replay.Current.Pending.Count == 0);
        Assert.Equal(3, attempts.Count);
        Assert.All(attempts, recording => Assert.Equal(attempts[0], recording));
        Assert.Empty(replay.Current.Pending);
    }

    private static CapturePlatform TestPlatform(TimeProvider clock, ICaptureEndpoints endpoints) => new(clock, endpoints,
        _ => new([], true), _ => MeetingMuteState.Unknown, () => new NoOpReservation(), () => false, () => false, "");

    private static async Task StartAutomaticAsync(RecordingCaptureController controller, TestClock clock, Func<int> scans)
    {
        await WaitForAsync(() => scans() >= 1);
        for (var second = 0; second < 7 && !controller.Current.IsRecording; second++)
        {
            var priorScans = scans();
            clock.Advance(1);
            await WaitForAsync(() => scans() > priorScans);
            await controller.RefreshOptionsAsync();
        }
        await WaitForAsync(() => controller.Current.IsRecording && controller.Current.Automatic);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var since = Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.True(Stopwatch.GetElapsedTime(since) < TimeSpan.FromSeconds(8));
            await Task.Delay(20);
        }
    }

    private static byte[] PcmPacket(int frames, int channels, short amplitude)
    {
        var bytes = new byte[frames * channels * 2];
        for (var i = 0; i < frames * channels; i++) BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), amplitude);
        return bytes;
    }

    private static void WriteSynthesizedMp3(string path)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var encoder = WasapiCaptureRecording.OpenEncoder(output);
        var buffer = new byte[44100 * 2 * 4];
        for (var i = 0; i < 88200; i++)
        {
            var at = i / 44100.0;
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(i * 4), (short)(i < 44100 ? 10000 * Math.Sin(at * 880 * Math.Tau) : 0));
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(i * 4 + 2), (short)(15000 * Math.Sin(at * 440 * Math.Tau)));
        }
        encoder.Write(buffer, 0, buffer.Length);
    }

    private static double Rms(byte[] pcm, int channel, double start, double end)
    {
        var first = (int)(44100 * start);
        var last = (int)(44100 * end);
        var sum = 0.0;
        for (var frame = first; frame < last; frame++)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(frame * 4 + channel * 2)) / 32768.0;
            sum += sample * sample;
        }
        return Math.Sqrt(sum / (last - first));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class NoOpReservation : IDisposable { public void Dispose() { } }

    private sealed class TestClock : TimeProvider
    {
        private long _elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => TimeSpan.TicksPerHour + Interlocked.Read(ref _elapsed);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref _elapsed));
        internal void Advance(int seconds) => Advance(TimeSpan.FromSeconds(seconds));
        internal void Advance(TimeSpan elapsed) => Interlocked.Add(ref _elapsed, elapsed.Ticks);
    }

    private sealed class FakeEndpoints(TimeProvider clock) : ICaptureEndpoints
    {
        internal List<FakeEndpoint> Opened { get; } = [];
        internal volatile bool Connected = true;
        private int _openAttempts;
        internal int OpenAttempts => Volatile.Read(ref _openAttempts);
        public IReadOnlyList<CaptureMicrophone> Microphones() => [new("", "模拟默认麦克风"), new("new-mic", "模拟替换麦克风")];
        public string DefaultId(CaptureChannel channel) => channel == CaptureChannel.Microphone ? "test-mic" : "test-out";
        public ICaptureEndpoint Start(CaptureChannel channel, string? id)
        {
            Interlocked.Increment(ref _openAttempts);
            if (id == "bad" || !Connected) throw new IOException("fixture disconnected");
            var endpoint = new FakeEndpoint(clock, id ?? DefaultId(channel), channel, () => Connected);
            Opened.Add(endpoint);
            return endpoint;
        }
    }

    private sealed class FakeEndpoint(TimeProvider clock, string id, CaptureChannel channel, Func<bool> connected) : ICaptureEndpoint
    {
        private readonly byte[] _packet = PcmPacket(441, channel == CaptureChannel.Microphone ? 1 : 2, 12000);
        private long _next = (long)((Int128)clock.GetTimestamp() * TimeSpan.TicksPerSecond / clock.TimestampFrequency);
        public string Id => id;
        public string Name => id;
        public WaveFormat Format { get; } = new(44100, 16, channel == CaptureChannel.Microphone ? 1 : 2);
        public bool IsMuted => false;
        internal bool Stopped { get; private set; }
        public void Drain(Action<EndpointPacket> accept)
        {
            if (!connected()) throw new IOException("fixture disconnected");
            var now = (long)((Int128)clock.GetTimestamp() * TimeSpan.TicksPerSecond / clock.TimestampFrequency);
            var tenMilliseconds = TimeSpan.TicksPerMillisecond * 10;
            while (_next + tenMilliseconds <= now)
            {
                accept(new(_packet, 441, _next, false, false, false));
                _next += tenMilliseconds;
            }
        }
        public void Stop() => Stopped = true;
        public void Dispose() => Stop();
    }

    private CaptureJournalEntry Stage(CaptureArchive archive, DateTimeOffset start, TimeSpan duration)
    {
        var entry = archive.Prepare(ArchiveRoot, "合成/会议", null, start, automatic: true);
        WriteSynthesizedMp3(entry.PartialPath);
        return archive.Seal(entry, new CaptureReport(entry.Id, entry.Title, start, start + duration,
            duration, true, null, null, null, "", 0, 0, 0, 0, 0, []), false);
    }

    [Theory]
    [InlineData(13455, 60, true)]
    [InlineData(59999, 60, true)]
    [InlineData(60000, 60, false)]
    [InlineData(13000, 0, false)]
    public async Task Built_in_capture_chooses_one_folder_before_publishing_and_registers_that_source(
        int durationMs, int minimumSeconds, bool filtered)
    {
        var settings = new AppSettings { OutputDirectory = ArchiveRoot, RecordingMinimumSeconds = minimumSeconds,
            RecordingSpeechMinimumSeconds = 0 };
        var paths = new AppPaths(Path.Combine(_root, "library"));
        var store = new SqliteRepository(paths);
        store.Initialize();
        await using var app = new AppServices(paths, settings, enableCapture: true, calendarOffline: true);
        var archive = new CaptureArchive(StateRoot);
        var entry = Stage(archive, DateTimeOffset.Now, TimeSpan.FromMilliseconds(durationMs));
        Assert.Empty(Directory.EnumerateDirectories(ArchiveRoot));
        var published = await archive.PublishAsync(entry, screen: app.Capture!.ScreenCapture);
        Assert.False(File.Exists(entry.PartialPath));
        Assert.Equal(published.FilePath, Assert.Single(Directory.GetFiles(ArchiveRoot, "*", SearchOption.AllDirectories)));
        if (filtered)
        {
            Assert.Equal(Path.Combine(ArchiveRoot, "已过滤"), Path.GetDirectoryName(published.FilePath));
            Assert.Equal("已过滤", Path.GetFileName(Assert.Single(Directory.GetDirectories(ArchiveRoot))));
        }
        else
        {
            Assert.Equal(entry.FinalPath, published.FilePath);
            Assert.Equal(4, Path.GetRelativePath(ArchiveRoot, published.FilePath).Split(Path.DirectorySeparatorChar).Length);
            Assert.False(Directory.Exists(Path.Combine(ArchiveRoot, "已过滤")));
        }

        settings.RecordingMinimumSeconds = filtered ? 0 : 3600;
        var retry = await archive.PublishAsync(Assert.Single(archive.Load()), screen: (_, _, _) =>
            throw new InvalidOperationException("must reuse the saved decision"));
        Assert.Equal(published, retry);
        var id = await app.Engine.RegisterCapturedRecordingAsync(retry.ToCapturedAudio());
        Assert.Equal(id, await app.Engine.RegisterCapturedRecordingAsync(published.ToCapturedAudio()));
        archive.Acknowledge(entry);
        Assert.Equal(filtered ? RecordingVisibility.Filtered : RecordingVisibility.Library, app.Engine.GetRecordingVisibility(id));
        Assert.Equal(ArchiveRoot, store.GetRecording(id).Capture!.ArchiveRoot);
        var source = Assert.Single(store.GetSources(id));
        Assert.Equal(published.FilePath, source.Path);
        Assert.True(SourceSnapshot.Verify(source));
        if (filtered)
        {
            await app.Engine.RestoreRecordingAsync(id);
            Assert.Equal(RecordingVisibility.Library, app.Engine.GetRecordingVisibility(id));
            Assert.Equal(RecordingState.Ready, store.GetRecording(id).State);
            Assert.True(File.Exists(source.Path));
            Assert.Empty(store.GetAttempts());
        }
    }

    [Fact]
    public async Task Low_speech_and_interrupted_captures_share_one_folder_without_overwriting_or_rescanning()
    {
        var archive = new CaptureArchive(StateRoot);
        var at = DateTimeOffset.Now;
        var first = Stage(archive, at, TimeSpan.FromMinutes(2));
        var second = archive.Prepare(ArchiveRoot, first.Title, null, at, false);
        WriteSynthesizedMp3(second.PartialPath);
        var repaired = archive.Recover(second);
        static Task<(string? Reason, string? Error)> Filter(string path, TimeSpan duration, CancellationToken token) =>
            Task.FromResult<(string?, string?)>(("有效人声少于 10 秒", null));
        var a = await archive.PublishAsync(first, screen: Filter);
        var b = await archive.PublishAsync(repaired, screen: Filter);
        Assert.True(b.Interrupted);
        Assert.NotEqual(a.FilePath, b.FilePath);
        archive.Acknowledge(first);
        archive.Acknowledge(repaired);
        Assert.Empty(archive.Load());
        var folder = Assert.Single(Directory.EnumerateDirectories(ArchiveRoot));
        Assert.Equal("已过滤", Path.GetFileName(folder));
        Assert.Equal(2, Directory.GetFiles(folder, "*.mp3").Length);
        Assert.False(File.Exists(second.PartialPath));
        var intake = new RecordingIntake(new AppPaths(StateRoot), new AppSettings
            { InputDirectories = [ArchiveRoot], OutputDirectory = Path.Combine(_root, "new-output") });
        var unrelated = Path.Combine(folder, "external.wav");
        File.WriteAllText(unrelated, "user-owned");
        Assert.Equal(unrelated, Assert.Single(intake.Discover()));
    }

    [Fact]
    public async Task Unavailable_filter_folder_preserves_the_stage_and_decision_for_retry()
    {
        var archive = new CaptureArchive(StateRoot);
        var entry = Stage(archive, DateTimeOffset.Now, TimeSpan.FromSeconds(9));
        var blocked = Path.Combine(ArchiveRoot, "已过滤");
        File.WriteAllText(blocked, "foreign");
        await Assert.ThrowsAsync<IOException>(() => archive.PublishAsync(entry,
            screen: (_, _, _) => Task.FromResult<(string?, string?)>(("录音少于 60 秒", null))));
        Assert.True(File.Exists(entry.PartialPath));
        Assert.False(File.Exists(entry.FinalPath));
        Assert.Equal("foreign", File.ReadAllText(blocked));
        File.Move(blocked, blocked + ".old");
        var retry = Assert.Single(archive.Load());
        var published = await archive.PublishAsync(retry);
        Assert.Equal(blocked, Path.GetDirectoryName(published.FilePath));
        Assert.True(File.Exists(published.FilePath));
    }

    [Fact]
    public async Task Capture_publish_refuses_a_foreign_destination_and_resumes_after_the_user_moves_it()
    {
        var archive = new CaptureArchive(StateRoot);
        var entry = archive.Prepare(ArchiveRoot, "同名会议", null, DateTimeOffset.Now, false);
        WriteSynthesizedMp3(entry.PartialPath);
        var end = entry.StartedAt.AddSeconds(2);
        var report = new CaptureReport(entry.Id, entry.Title, entry.StartedAt, end, end - entry.StartedAt,
            false, null, null, null, "", 0, 0, 0, 0, 0, []);
        var pending = archive.Seal(entry, report, false);
        Directory.CreateDirectory(Path.GetDirectoryName(entry.FinalPath)!);
        File.WriteAllText(entry.FinalPath, "user-owned");
        await Assert.ThrowsAsync<IOException>(() => archive.PublishAsync(pending));
        Assert.Equal("user-owned", File.ReadAllText(entry.FinalPath));
        Assert.Equal(entry.PartialPath, CaptureArchive.Pending(pending).LocalPath);
        Assert.False(File.Exists(archive.ReceiptPath(entry)));
        File.Move(entry.FinalPath, entry.FinalPath + ".external");
        var published = await archive.PublishAsync(pending);
        Assert.True(PortableCaptureTag.HasMarker(published.FilePath));
        Assert.Equal(published, await archive.PublishAsync(Assert.Single(archive.Load())));
        File.Delete(archive.ReceiptPath(entry));
        await Assert.ThrowsAsync<IOException>(() => archive.PublishAsync(pending));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Archive_start_failure_retries_only_with_new_scans_and_stops_after_four_delays(bool permanentFailure)
    {
        var clock = new TestClock();
        var options = new RecordingCaptureOptions { ArchiveRoot = ArchiveRoot, AutoRecordMeetings = true, EndDebounceSeconds = 1 };
        var meeting = new AudioMeeting(22, "Zoom", "synthetic meeting", "test-out");
        int scans = 0;
        var platform = TestPlatform(clock, new FakeEndpoints(clock)) with
        {
            Scan = _ => { Interlocked.Increment(ref scans); return new([meeting], true); }
        };
        Directory.CreateDirectory(_root);
        File.WriteAllText(ArchiveRoot, "synthetic block");
        await using var controller = new RecordingCaptureController(() => options, v => options = v, (_, _) => Task.CompletedTask,
            StateRoot, false, platform);
        await controller.InitializeAsync();
        await WaitForAsync(() => Volatile.Read(ref scans) >= 1);
        async Task ScanAfter(int seconds)
        {
            var previous = Volatile.Read(ref scans);
            clock.Advance(seconds);
            await WaitForAsync(() => Volatile.Read(ref scans) > previous);
            await controller.RefreshOptionsAsync();
        }
        for (int i = 0; i < 7 && controller.Current.Issue is null; i++) await ScanAfter(1);
        Assert.Contains("无法开始录音", controller.Current.Issue);
        Assert.False(controller.Current.IsRecording);
        Assert.False(controller.Current.AutoRecordSuppressed);
        for (int i = 0; i < 3; i++) await controller.RefreshOptionsAsync();
        Assert.Contains("1/4", controller.Current.Issue);
        if (permanentFailure)
        {
            foreach (var delay in new[] { 3, 10, 30, 60 }) await ScanAfter(delay + 2);
            Assert.Contains("自动重试已用完", controller.Current.Issue);
        }
        Assert.Equal("synthetic block", File.ReadAllText(ArchiveRoot));
        File.Delete(ArchiveRoot);
        Directory.CreateDirectory(ArchiveRoot);
        for (int i = 0; i < 6 && !controller.Current.IsRecording; i++) await ScanAfter(20);
        Assert.Equal(!permanentFailure, controller.Current.IsRecording);
        Assert.Empty(controller.Current.Pending);
    }

    [Fact]
    public void Empty_indexed_folders_and_unopened_capture_journals_are_reserved_by_meeting_id()
    {
        var archive = new CaptureArchive(StateRoot);
        var at = DateTimeOffset.Now;
        var prior = archive.Prepare(ArchiveRoot, "同名会议", null, at, false);
        Assert.True(archive.DiscardUnopened(prior));
        var folder = new DirectoryInfo(Path.GetDirectoryName(prior.FinalPath)!);
        var index = new { Root = ArchiveRoot, RecordingId = Guid.NewGuid(), Week = Path.GetRelativePath(ArchiveRoot, folder.Parent!.FullName),
            Stem = folder.Name, FileName = "旧稿.md" };
        File.WriteAllText(Path.Combine(_root, "transcript-export-index.json"), JsonSerializer.Serialize(new[] { index }));
        var first = archive.Prepare(ArchiveRoot, "同名会议", null, at, false);
        var second = new CaptureArchive(StateRoot).Prepare(ArchiveRoot, "同名会议", null, at, false);
        Assert.NotEqual(prior.FinalPath, first.FinalPath);
        Assert.NotEqual(first.FinalPath, second.FinalPath);
        Assert.NotEqual(prior.FinalPath, second.FinalPath);
        Assert.True(archive.DiscardUnopened(first));
        Assert.True(archive.DiscardUnopened(second));
    }
}
