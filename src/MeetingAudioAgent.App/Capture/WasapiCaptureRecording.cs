using System.Collections.Concurrent;
using MeetingAudioAgent.Core.Intake;
using NAudio.Lame;
using NAudio.Wave;

namespace MeetingAudioAgent.App.Capture;

internal sealed record CaptureRecordingResult(CaptureReport Report, string? Failure, bool OpenedStage, bool MonitoringInterrupted);

internal sealed class WasapiCaptureRecording
{
    private static readonly TimeSpan WriteDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DrainTime = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan DeviceRefreshInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan EndpointRetryInterval = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan EndpointLossGrace = TimeSpan.FromSeconds(6);
    private const string EndpointLossMessage = "麦克风和播放设备均已中断，已暂存此前录音。";
    private readonly CaptureJournalEntry _entry;
    private readonly TimeProvider _clock;
    private readonly ICaptureEndpoints _endpoints;
    private readonly long _start;
    private readonly long _startQpc;
    private static readonly TimeSpan MaximumWriterGap = TimeSpan.FromMinutes(1);
    private readonly CaptureTimeline _timeline;
    private readonly CaptureSignalHealth _health;
    private IReadOnlyList<CaptureEvent>? _eventSnapshot;
    private int _refreshEndpoints;
    private readonly HashSet<CaptureChannel> _reportedOpenFailures = [];
    private readonly List<CaptureEvent> _events = [];
    private readonly ConcurrentQueue<ManualMute> _manualMutes = new();
    private readonly TaskCompletionSource<bool> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _switchLock = new();
    private EndpointBranch? _microphone;
    private EndpointBranch? _computer;
    private MicrophoneSwitch? _switch;
    private string _requestedMicrophone;
    private string? _requestedOutput;
    private MeetingMuteObservation _meetingMute;
    private string? _microphoneMuteReason;
    private string? _lastMicrophoneName;
    private string? _lastOutputName;
    private long _microphoneValidFrom;
    private long _stop = long.MaxValue;
    private bool _manualMute;
    private bool _deviceMute;
    private bool _finished;
    private CaptureReport _report;

    internal WasapiCaptureRecording(CaptureJournalEntry entry, RecordingCaptureOptions options, string? outputDeviceId,
        ICaptureEndpoints endpoints, TimeProvider clock, long start)
    {
        _entry = entry;
        _health = new(AddEvent);
        _timeline = new() { Health = _health };
        _clock = clock;
        _endpoints = endpoints;
        _requestedMicrophone = options.MicrophoneDeviceId;
        _requestedOutput = outputDeviceId;
        _start = start;
        _startQpc = (long)((Int128)start * TimeSpan.TicksPerSecond / clock.TimestampFrequency);
        _meetingMute = new(options.FollowMeetingMicrophoneMute ? MeetingMuteState.Unknown : MeetingMuteState.Disabled, start,
            options.FollowMeetingMicrophoneMute ? "正在确认会议静音状态" : "会议静音跟随已关闭");
        _report = MakeReport(0, false);
        Completion = Task.Factory.StartNew(Run, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal Task<bool> Started => _started.Task;
    internal Task<CaptureRecordingResult> Completion { get; }
    internal CaptureReport Report => Volatile.Read(ref _report);
    internal RecordingLevel TakeLevel() => _timeline.TakeLevel();
    internal WeComSpeechActivity? SpeakerActivity
    {
        get => _timeline.SpeakerActivity;
        set => _timeline.SpeakerActivity = value;
    }
    internal int TakeWavePeak() => _timeline.TakeWavePeak();
    internal bool MeetingMuted => Volatile.Read(ref _meetingMute).Fresh(_clock).State == MeetingMuteState.Muted;

    internal void SetMeetingMute(MeetingMuteObservation observation) => Volatile.Write(ref _meetingMute, observation);
    internal void SetMeetingOutput(string outputDeviceId)
    {
        if (Interlocked.Exchange(ref _requestedOutput, outputDeviceId) != outputDeviceId) RefreshEndpoints();
    }
    internal void RefreshEndpoints() => Interlocked.Exchange(ref _refreshEndpoints, 1);
    internal void SetManualMute(bool muted) => _manualMutes.Enqueue(new(muted, _clock.GetTimestamp()));

    internal Task<bool> SwitchMicrophoneAsync(string deviceId)
    {
        lock (_switchLock)
        {
            if (_finished || Volatile.Read(ref _stop) != long.MaxValue || _switch is not null) return Task.FromResult(false);
            _switch = new(deviceId, new(TaskCreationOptions.RunContinuationsAsynchronously));
            return _switch.Completed.Task;
        }
    }

    internal Task<CaptureRecordingResult> StopAsync()
    {
        RecordStop(_clock.GetTimestamp());
        return Completion;
    }

    private CaptureRecordingResult Run()
    {
        FileStream? output = null;
        LameMP3FileWriter? encoder = null;
        string? failure = null;
        var openedStage = false;
        var interrupted = false;
        try
        {
            RefreshDevices(initial: true);
            if (!HasAudioSources) throw new IOException("麦克风和电脑声音设备均不可用。");
            output = new FileStream(_entry.PartialPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                64 * 1024, FileOptions.SequentialScan);
            openedStage = true;
            encoder = OpenEncoder(output);

            Volatile.Write(ref _report, MakeReport(TicksAt(_clock.GetTimestamp()), false));
            _started.TrySetResult(true);
            var lastPoll = _start;
            var lastRefresh = _start;
            var lastMuteCheck = _start;
            var lastReport = _start;
            var lastFlush = _start;
            long? bothEndpointsMissingSince = null;
            void Encode(byte[] data, int count) => encoder.Write(data, 0, count);
            while (Volatile.Read(ref _stop) == long.MaxValue)
            {
                var now = _clock.GetTimestamp();
                if (_clock.GetElapsedTime(lastPoll, now) > MaximumWriterGap)
                {
                    interrupted = true;
                    break;
                }
                lastPoll = now;
                ApplySwitch();
                var refreshInterval = bothEndpointsMissingSince.HasValue ? EndpointRetryInterval : DeviceRefreshInterval;
                if (Interlocked.Exchange(ref _refreshEndpoints, 0) != 0 || _clock.GetElapsedTime(lastRefresh, now) >= refreshInterval)
                {
                    RefreshDevices();
                    lastRefresh = now;
                }
                if (_clock.GetElapsedTime(lastMuteCheck, now) >= TimeSpan.FromMilliseconds(150))
                {
                    ReadEndpointMute();
                    lastMuteCheck = now;
                }
                ApplyMute(now);

                UpdateHealthInputs(now);
                var elapsed = TicksAt(now);
                _timeline.WriteUntil(CaptureTimeline.FrameAt(elapsed - TimeSpan.TicksPerSecond * 3 / 2), Encode);
                DrainAudio(now);
                if (HasAudioSources)
                {
                    if (bothEndpointsMissingSince.HasValue)
                        AddEvent("录音设备已重新连接，继续录音。");
                    bothEndpointsMissingSince = null;
                }
                else if (!bothEndpointsMissingSince.HasValue)
                {
                    bothEndpointsMissingSince = lastRefresh = now;
                    AddEvent("麦克风和播放设备暂时中断，正在尝试重新连接，期间录音补零。");
                }
                else if (_clock.GetElapsedTime(bothEndpointsMissingSince.Value, now) >= EndpointLossGrace)
                {
                    failure = EndpointLossMessage;
                    AddEvent(failure);
                    RecordStop(now);
                    break;
                }
                UpdateHealthInputs(now);
                _timeline.WriteUntil(CaptureTimeline.FrameAt(elapsed - WriteDelay.Ticks), Encode);
                if (_clock.GetElapsedTime(lastReport, now) >= TimeSpan.FromMilliseconds(250))
                {
                    Volatile.Write(ref _report, MakeReport(elapsed, false));
                    lastReport = now;
                }
                if (_clock.GetElapsedTime(lastFlush, now) >= TimeSpan.FromSeconds(3))
                {
                    output.Flush(flushToDisk: true);
                    lastFlush = now;
                }
                Thread.Sleep(10);
            }

            // A suspended writer may wake hours later. Keep the already captured prefix
            // instead of encoding the suspension as hours of silence, even on a racing stop.
            var stop = Volatile.Read(ref _stop);
            if (interrupted || _clock.GetElapsedTime(lastPoll, stop) > MaximumWriterGap)
            {
                interrupted = true;
                stop = lastPoll;
                failure = "录音处理已中断超过一分钟，已暂存中断前的录音。请在录音面板恢复。";
                AddEvent(TimeSpan.FromTicks(TicksAt(stop)), failure);
            }
            else
            {
                var drainStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                do
                {
                    var now = _clock.GetTimestamp();
                    ApplyMute(now);
                    DrainAudio(now);
                    if (!HasAudioSources) break;
                    Thread.Sleep(10);
                } while (System.Diagnostics.Stopwatch.GetElapsedTime(drainStarted) < DrainTime);
            }
            StopEndpoint(_microphone);
            StopEndpoint(_computer);
            if (!interrupted) DrainAudio(_clock.GetTimestamp());
            UpdateHealthInputs(stop);
            _timeline.WriteUntil(Math.Max(1, CaptureTimeline.FrameAt(TicksAt(stop))), Encode);
        }
        catch (Exception ex)
        {
            failure = "录音写入中断：" + ex.Message;
            AddEvent(failure);
        }
        finally
        {
            DisposeEndpoint(_microphone);
            DisposeEndpoint(_computer);
            try
            {
                encoder?.Dispose();
                output?.Flush(flushToDisk: true);
            }
            catch (Exception ex)
            {
                failure ??= "录音收尾失败：" + ex.Message;
                AddEvent(failure);
            }
            finally
            {
                try { output?.Dispose(); }
                catch (Exception ex) { failure ??= "无法关闭录音文件：" + ex.Message; }
            }

            lock (_switchLock)
            {
                _finished = true;
                _switch?.Completed.TrySetResult(false);
                _switch = null;
            }
            var ticks = (long)((double)_timeline.FramesWritten / CaptureTimeline.SampleRate * TimeSpan.TicksPerSecond);
            _health.Finish(_timeline.FramesWritten);
            Volatile.Write(ref _report, MakeReport(ticks, true));
            _started.TrySetResult(false);
        }
        return new(Report, failure, openedStage, interrupted);
    }

    internal static LameMP3FileWriter OpenEncoder(Stream output)
    {
        PortableCaptureTag.WritePlaceholder(output);
        return new(output, new(CaptureTimeline.SampleRate, 16, 2),
            new LameConfig
            {
                BitRate = 192, OutputSampleRate = CaptureTimeline.SampleRate,
                Mode = MPEGMode.Stereo, ForceMS = false, WriteVBRTag = false
            });
    }

    private void UpdateHealthInputs(long timestamp)
    {
        _health.Muted = _microphoneMuteReason is not null;
        _health.MicrophoneAvailable = _microphone is not null;
        _health.OutputAvailable = _computer is not null;
        var requested = Volatile.Read(ref _requestedOutput);
        _health.MeetingOutput = !string.IsNullOrEmpty(requested);
        _health.WrongOutput = _health.MeetingOutput && _computer is not null && _computer.Endpoint.Id != requested;
        _timeline.ObserveOutputRoute(CaptureTimeline.FrameAt(TicksAt(timestamp)));
    }

    private bool HasAudioSources => _microphone is not null || _computer is not null;

    private void RecordStop(long timestamp) => Interlocked.CompareExchange(ref _stop, timestamp, long.MaxValue);

    private void RefreshDevices(bool initial = false)
    {
        var (microphone, micPreferred) = FindReplacement(_microphone, CaptureChannel.Microphone, _requestedMicrophone);
        if (microphone is not null)
            InstallMicrophone(microphone, !micPreferred);
        else if (initial)
            AddEvent("麦克风设备不可用，左声道补零");

        var (output, outputPreferred) = FindReplacement(_computer, CaptureChannel.Computer, Volatile.Read(ref _requestedOutput));
        if (output is not null)
        {
            var previous = _computer;
            _computer = output;
            _lastOutputName = output.Endpoint.Name;
            AddEvent(outputPreferred ? "电脑声音设备 · " + _lastOutputName : "改用系统默认播放设备 · " + _lastOutputName);
            DisposeEndpoint(previous);
        }
        else if (initial) AddEvent("播放设备不可用，右声道补零");
    }

    private (EndpointBranch? Endpoint, bool Preferred) FindReplacement(EndpointBranch? current, CaptureChannel channel,
        string? preferredId)
    {
        var preferred = string.IsNullOrEmpty(preferredId) ? null : preferredId;
        var desired = preferred ?? FindDefault(channel);
        if (current is not null && (desired is null || current.Endpoint.Id == desired)) return (null, true);
        var replacement = TryOpen(channel, desired);
        if (replacement is not null) return (replacement, true);
        if (preferred is null || current is not null) return (null, false);
        var systemDefault = FindDefault(channel);
        if (systemDefault == desired) return (null, false);
        replacement = TryOpen(channel, systemDefault);
        return (replacement, false);
    }

    private void ApplySwitch()
    {
        MicrophoneSwitch? request;
        lock (_switchLock)
        {
            request = _switch;
            _switch = null;
        }
        if (request is null) return;

        EndpointBranch? candidate = null;
        var switched = false;
        try
        {
            var desired = request.DeviceId.Length == 0 ? FindDefault(CaptureChannel.Microphone) : request.DeviceId;
            if (desired is not null && desired == _microphone?.Endpoint.Id)
                switched = true;
            else if ((candidate = TryOpen(CaptureChannel.Microphone, desired)) is not null)
            {
                InstallMicrophone(candidate, usedFallback: false);
                switched = true;
            }
            else AddEvent("无法切换到指定麦克风，保留当前输入");
            if (switched) _requestedMicrophone = request.DeviceId;
        }
        finally { request.Completed.TrySetResult(switched); }
    }

    private void InstallMicrophone(EndpointBranch microphone, bool usedFallback)
    {
        var previous = _microphone;
        _microphone = microphone;
        _microphoneValidFrom = CaptureTimeline.FrameAt(TicksAt(_clock.GetTimestamp()));
        _timeline.EraseMicrophoneFrom(_timeline.FramesWritten);
        _lastMicrophoneName = microphone.Endpoint.Name;
        AddEvent(usedFallback ? "改用系统默认麦克风 · " + _lastMicrophoneName : "麦克风 · " + _lastMicrophoneName);
        ReadEndpointMute();
        DisposeEndpoint(previous);
    }

    private EndpointBranch? TryOpen(CaptureChannel channel, string? id)
    {
        ICaptureEndpoint? endpoint = null;
        try
        {
            endpoint = _endpoints.Start(channel, id);
            var replacement = new EndpointBranch(endpoint, new(endpoint.Format));
            _reportedOpenFailures.Remove(channel);
            return replacement;
        }
        catch (Exception ex)
        {
            // Repeated hotplug retries on a disconnected endpoint are one incident.
            if (_reportedOpenFailures.Add(channel)) AppLog.Write("Capture", $"无法打开录音端点（{channel}）：{ex}");
            try { endpoint?.Dispose(); }
            catch (Exception) { }
            return null;
        }
    }

    private string? FindDefault(CaptureChannel channel)
    {
        try { return _endpoints.DefaultId(channel); }
        catch (Exception) { return null; }
    }

    private void ReadEndpointMute()
    {
        try { _deviceMute = _microphone?.Endpoint.IsMuted == true; }
        catch (Exception) { _deviceMute = false; }
    }

    private void ApplyMute(long now)
    {
        var current = Volatile.Read(ref _meetingMute).Fresh(_clock);
        while (_manualMutes.TryDequeue(out var manual))
        {
            _manualMute = manual.Muted;
            UpdateGate(current, manual.Timestamp);
        }
        UpdateGate(current, now);
    }

    private void UpdateGate(MeetingMuteObservation meeting, long now)
    {
        var reason = _manualMute ? "手动关闭麦克风" : _deviceMute ? "Windows 麦克风已静音" :
            meeting.State == MeetingMuteState.Muted ? "会议客户端已静音" : null;
        if (reason == _microphoneMuteReason) return;
        var at = CaptureTimeline.FrameAt(TicksAt(now));
        if (reason is not null)
        {
            if (meeting.State == MeetingMuteState.Muted && !_manualMute && !_deviceMute)
                at = Math.Min(at, CaptureTimeline.FrameAt(TicksAt(meeting.ObservedAt)));
            _timeline.EraseMicrophoneFrom(at);
        }
        else _microphoneValidFrom = Math.Max(_microphoneValidFrom, at);
        _microphoneMuteReason = reason;
        AddEvent(reason ?? "麦克风录音恢复");
    }

    private void DrainAudio(long now)
    {
        _microphone = Drain(_microphone, CaptureChannel.Microphone, now);
        _computer = Drain(_computer, CaptureChannel.Computer, now);
    }

    private EndpointBranch? Drain(EndpointBranch? source, CaptureChannel channel, long now)
    {
        if (source is null) return null;
        var microphone = channel == CaptureChannel.Microphone;
        try
        {
            source.Endpoint.Drain(packet =>
            {
                if (microphone && _microphoneMuteReason is not null) return;
                source.Converter.Append(_timeline, channel, packet, packet.QpcTicks - _startQpc,
                    TicksAt(now), microphone ? _microphoneValidFrom : 0);
            });
            return source;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("音频端点中断：" + ex.Message);
            AddEvent(microphone ? "麦克风设备中断，左声道补零" : "播放设备中断，右声道补零");
            DisposeEndpoint(source);
            return null;
        }
    }

    private static void StopEndpoint(EndpointBranch? source)
    {
        try { source?.Endpoint.Stop(); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("无法停止录音端点：" + ex.Message); }
    }

    private static void DisposeEndpoint(EndpointBranch? source)
    {
        try { source?.Endpoint.Dispose(); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("无法释放录音端点：" + ex.Message); }
    }

    private long TicksAt(long timestamp) => _clock.GetElapsedTime(_start, timestamp).Ticks;

    private void AddEvent(string description) => AddEvent(TimeSpan.FromTicks(TicksAt(_clock.GetTimestamp())), description);

    private void AddEvent(TimeSpan at, string description)
    {
        if (_events.Count > 255) return;
        _events.Add(new(at, _events.Count == 255 ? "后续变更已省略" : description));
        _eventSnapshot = null;
    }

    private CaptureReport MakeReport(long ticks, bool ended)
    {
        var duration = TimeSpan.FromTicks(ticks);
        return new(_entry.Id, _entry.Title, _entry.StartedAt, ended ? _entry.StartedAt + duration : null, duration,
            _entry.Automatic, ended ? _lastMicrophoneName : _microphone?.Endpoint.Name,
            ended ? _lastOutputName : _computer?.Endpoint.Name, _microphoneMuteReason, Volatile.Read(ref _meetingMute).Fresh(_clock).Message,
            _timeline.MicrophoneFrames, _timeline.ComputerFrames, _timeline.FramesWritten - _timeline.MicrophoneFrames,
            _timeline.FramesWritten - _timeline.ComputerFrames, _timeline.FramesWritten,
            _eventSnapshot ??= Array.AsReadOnly(_events.OrderBy(item => item.At).ToArray()))
        { HealthWarning = ended ? null : _health.Warning };
    }

    private sealed record EndpointBranch(ICaptureEndpoint Endpoint, CapturePacketConverter Converter);
    private sealed record MicrophoneSwitch(string DeviceId, TaskCompletionSource<bool> Completed);
    private sealed record ManualMute(bool Muted, long Timestamp);
}
