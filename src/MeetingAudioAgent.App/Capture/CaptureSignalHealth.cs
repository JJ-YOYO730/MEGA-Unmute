namespace MeetingAudioAgent.App.Capture;

// Runs on the recording thread, using the same sample clock and peaks as the MP3
// writer. There is no second audio buffer, device open or timer for health checks.
internal sealed class CaptureSignalHealth(Action<TimeSpan, string> report)
{
    private readonly Channel _microphone = new(true, report);
    private readonly Channel _computer = new(false, report);

    internal bool Muted { get; set; }
    internal bool MicrophoneAvailable { get; set; }
    internal bool OutputAvailable { get; set; }
    internal bool MeetingOutput { get; set; }
    internal bool WrongOutput { get; set; }

    internal string? Warning => (_microphone.Warning, _computer.Warning) switch
    {
        (null, var computer) => computer,
        (var microphone, null) => microphone,
        (var microphone, var computer) => microphone + " " + computer
    };

    internal void Observe(long firstFrame, int count, int microphoneFrames, int computerFrames, int microphonePeak, int computerPeak)
    {
        _microphone.Observe(firstFrame, count, microphoneFrames, microphonePeak, MicrophoneAvailable, Muted, true);
        _computer.Observe(firstFrame, count, computerFrames, computerPeak, OutputAvailable, false, MeetingOutput, WrongOutput);
    }

    internal void Finish(long frames)
    {
        _microphone.Finish(frames);
        _computer.Finish(frames);
    }

    private enum Signal { Normal, Muted, Idle, Disconnected, WrongRoute, NoPackets, Quiet, Ended }

    private sealed class Channel(bool microphone, Action<TimeSpan, string> report)
    {
        private readonly string _name = microphone ? "麦克风" : "电脑声音";
        private bool _heard;
        private Signal _signal;
        private long _since;
        internal string? Warning { get; private set; }

        internal void Observe(long start, int count, int frames, int peak, bool available, bool muted, bool expected, bool wrongOutput = false)
        {
            // WASAPI loopback may omit packets entirely during ordinary silence. A lack of
            // loopback packets by itself says nothing about whether the device is broken.
            var firstMicCheck = microphone && !_heard;
            var signal = muted ? Signal.Muted :
                !available && frames == 0 ? Signal.Disconnected :
                wrongOutput ? Signal.WrongRoute :
                !expected && frames == 0 ? Signal.Idle :
                microphone && frames == 0 ? Signal.NoPackets :
                expected && peak < (firstMicCheck ? 160 : 8) ? Signal.Quiet :
                Signal.Normal;
            if (signal == Signal.Normal && frames > 0) _heard = true;
            if (signal != _signal) Transition(start, signal);
            if (Warning is not null || signal is Signal.Normal or Signal.Muted or Signal.Idle) return;
            var seconds = signal switch
            {
                Signal.Disconnected or Signal.WrongRoute => 2,
                Signal.NoPackets => 3,
                _ => firstMicCheck ? 8 : 45
            };
            if (start + count - _since < seconds * CaptureTimeline.SampleRate) return;
            Warning = signal switch
            {
                Signal.Disconnected => _name + "设备不可用，正在尝试重新连接。",
                Signal.WrongRoute => "当前录制的播放设备与会议输出不一致，请核对会议的播放设备。",
                Signal.NoPackets => "麦克风没有收到声音数据，请检查录音设备。",
                _ => _name + "持续接近静音。如果有人在说话，请检查设备和音量。"
            };
            report(At(_since), Warning);
        }

        internal void Finish(long frames) => Transition(frames, Signal.Ended);

        private void Transition(long at, Signal next)
        {
            if (Warning is not null)
            {
                // Opening a device does not prove that it is delivering packets yet.
                // Only close this interval when actual sound returns or monitoring stops.
                if ((_signal is Signal.Disconnected or Signal.WrongRoute && next is Signal.NoPackets or Signal.Quiet) ||
                    (_signal == Signal.NoPackets && next == Signal.Quiet))
                {
                    Warning = _name + "尚未检测到声音，请核对设备。";
                    report(At(at), _name + (_signal == Signal.NoPackets ? "已收到数据，继续检查音量。" : "设备已连接，等待声音信号。"));
                    _signal = next;
                    return;
                }
                var change = next switch
                {
                    Signal.Normal => "已恢复",
                    Signal.Muted => "已静音，暂停检查",
                    Signal.Idle => "设备已连接，目前没有播放数据",
                    Signal.Ended => "到录音结束时仍未恢复",
                    _ => "信号状态已变化"
                };
                report(At(at), $"{_name}{change}（本段 {At(_since):hh\\:mm\\:ss} 至 {At(at):hh\\:mm\\:ss}，共 {(at - _since) / (double)CaptureTimeline.SampleRate:0.0} 秒）");
                Warning = null;
            }
            _since = at;
            _signal = next;
        }

        private static TimeSpan At(long frame) => TimeSpan.FromSeconds(frame / (double)CaptureTimeline.SampleRate);
    }
}
