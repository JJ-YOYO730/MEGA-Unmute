using System.Buffers.Binary;
using NAudio.Wave;

namespace MeetingAudioAgent.App.Capture;

internal enum CaptureChannel { Microphone, Computer }

// A frame address is shared by both sources. A missing packet therefore occupies time instead
// of moving all later audio forward, and the silence of one channel never stalls the other.
internal sealed class CaptureTimeline
{
    internal const int SampleRate = 44_100;
    internal const int Capacity = 2 * SampleRate;
    private const int ChunkFrames = SampleRate / 50;
    private readonly Channel _microphone = new();
    private readonly Channel _computer = new();
    private readonly byte[] _pcm = new byte[ChunkFrames * 4];
    private int _level;
    private int _wavePeak;
    private long _routeCheckedThrough;
    private bool _wasWrongOutput;
    internal CaptureSignalHealth? Health { get; init; }
    internal volatile WeComSpeechActivity? SpeakerActivity;

    internal long FramesWritten { get; private set; }
    internal long MicrophoneFrames => _microphone.Frames;
    internal long ComputerFrames => _computer.Frames;
    internal RecordingLevel TakeLevel() => (RecordingLevel)Interlocked.Exchange(ref _level, 0);
    internal int TakeWavePeak() => Interlocked.Exchange(ref _wavePeak, 0);

    // Route observations use capture time. The encoder trails the devices by 250 ms,
    // so observing only the current device at encode time would trust the fallback tail.
    internal void ObserveOutputRoute(long atFrame)
    {
        var wrong = Health?.WrongOutput == true;
        if (wrong || _wasWrongOutput) SpeakerActivity?.ExcludeOutput(_routeCheckedThrough, atFrame);
        _routeCheckedThrough = Math.Max(_routeCheckedThrough, atFrame);
        _wasWrongOutput = wrong;
    }

    internal void Put(CaptureChannel channel, long startFrame, ReadOnlySpan<float> samples)
    {
        var destination = GetChannel(channel);
        var first = Math.Max(startFrame, FramesWritten);
        var end = Math.Min(startFrame + samples.Length, FramesWritten + Capacity);
        // Delayed packets retain their actual timestamp, including a block straddling
        // the moment we detected the mismatch. Keep the PCM exactly as received.
        if (channel == CaptureChannel.Computer && Health?.WrongOutput == true)
            SpeakerActivity?.ExcludeOutput(first, end);
        for (var frame = first; frame < end; frame++)
        {
            var slot = (int)(frame % Capacity);
            destination.Data[slot] = samples[(int)(frame - startFrame)];
            destination.Stamps[slot] = frame + 1;
        }
    }

    internal void EraseMicrophoneFrom(long frame)
    {
        for (var position = Math.Max(FramesWritten, frame); position < FramesWritten + Capacity; position++)
            _microphone.Stamps[(int)(position % Capacity)] = 0;
    }

    internal void WriteUntil(long targetFrame, Action<byte[], int> write)
    {
        if (targetFrame > _routeCheckedThrough && Health?.WrongOutput == true)
            SpeakerActivity?.ExcludeOutput(Math.Max(FramesWritten, _routeCheckedThrough), targetFrame);
        while (FramesWritten < targetFrame)
        {
            var count = (int)Math.Min(targetFrame - FramesWritten, ChunkFrames);
            var microphoneFrames = 0;
            var computerFrames = 0;
            var micPeak = 0;
            var computerPeak = 0;
            var activity = SpeakerActivity;
            if (activity is not null) count = Math.Min(count, ChunkFrames - (int)(FramesWritten % ChunkFrames));
            for (var i = 0; i < count; i++)
            {
                var frame = FramesWritten + i;
                var slot = (int)(frame % Capacity);
                var hasMic = _microphone.Stamps[slot] == frame + 1;
                var hasComputer = _computer.Stamps[slot] == frame + 1;
                var mic = hasMic ? Quantize(_microphone.Data[slot]) : (short)0;
                var output = hasComputer ? Quantize(_computer.Data[slot]) : (short)0;
                BinaryPrimitives.WriteInt16LittleEndian(_pcm.AsSpan(i * 4), mic);
                BinaryPrimitives.WriteInt16LittleEndian(_pcm.AsSpan(i * 4 + 2), output);
                computerPeak = Math.Max(computerPeak, Math.Abs((int)output));
                micPeak = Math.Max(micPeak, Math.Abs((int)mic));
                if (hasMic) microphoneFrames++;
                if (hasComputer) computerFrames++;
            }
            var peak = Math.Max(micPeak, computerPeak);
            activity?.Record(FramesWritten, count, micPeak, computerPeak);
            write(_pcm, count * 4);
            var level = peak >= 8192 ? RecordingLevel.High : peak >= 2048 ? RecordingLevel.Medium : RecordingLevel.Low;
            if ((int)level > Volatile.Read(ref _level)) Volatile.Write(ref _level, (int)level);
            if (peak > Volatile.Read(ref _wavePeak)) Volatile.Write(ref _wavePeak, peak);
            Health?.Observe(FramesWritten, count, microphoneFrames, computerFrames, micPeak, computerPeak);
            _microphone.Frames += microphoneFrames;
            _computer.Frames += computerFrames;
            FramesWritten += count;
        }
    }

    internal static long FrameAt(long ticks) => (long)Math.Round((double)ticks * SampleRate / TimeSpan.TicksPerSecond);

    private Channel GetChannel(CaptureChannel channel) => channel == CaptureChannel.Microphone ? _microphone : _computer;

    private static short Quantize(float value) =>
        float.IsFinite(value) ? (short)Math.Clamp(MathF.Round(value * 32768f), short.MinValue, short.MaxValue) : (short)0;

    private sealed class Channel
    {
        internal readonly float[] Data = new float[Capacity];
        internal readonly long[] Stamps = new long[Capacity];
        internal long Frames;
    }
}

internal sealed class CapturePacketConverter(WaveFormat format)
{
    private static readonly Guid Pcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid Float = new("00000003-0000-0010-8000-00aa00389b71");
    private readonly bool _float = ReadSampleType(format);
    private readonly int _sampleBytes = format.BitsPerSample / 8;
    private float[] _mono = [];
    private float[] _resampled = [];
    private long? _previousEnd;

    internal void Append(CaptureTimeline timeline, CaptureChannel channel, EndpointPacket packet,
        long packetTimeTicks, long currentTimeTicks, long validFromFrame)
    {
        var durationTicks = (long)packet.Frames * TimeSpan.TicksPerSecond / format.SampleRate;
        var validTimestamp = packetTimeTicks >= -TimeSpan.TicksPerSecond &&
            packetTimeTicks <= currentTimeTicks + TimeSpan.TicksPerMillisecond * 50 && !packet.TimestampError;
        var at = validTimestamp ? packetTimeTicks : currentTimeTicks - durationTicks;
        if (!packet.Discontinuity && _previousEnd is { } previous &&
            (!validTimestamp && Math.Abs(previous - at) < TimeSpan.TicksPerMillisecond * 250 ||
             validTimestamp && Math.Abs(previous - at) < TimeSpan.TicksPerMillisecond)) at = previous;
        _previousEnd = at + durationTicks;

        var startFrame = CaptureTimeline.FrameAt(at);
        var endFrame = CaptureTimeline.FrameAt(at + durationTicks);
        var first = Math.Max(startFrame, validFromFrame);
        if (first >= endFrame || packet.Frames <= 0) return;

        var count = checked((int)(endFrame - first));
        if (_resampled.Length < count) _resampled = new float[count];
        var data = _resampled.AsSpan(0, count);
        if (packet.Silent) data.Clear();
        else
        {
            if (_mono.Length < packet.Frames) _mono = new float[packet.Frames];
            var samples = packet.Data.AsSpan();
            for (var frame = 0; frame < packet.Frames; frame++)
            {
                var sum = 0.0;
                for (var inputChannel = 0; inputChannel < format.Channels; inputChannel++)
                    sum += ReadSample(samples[(frame * format.BlockAlign + inputChannel * _sampleBytes)..]);
                _mono[frame] = (float)(sum / format.Channels);
            }
            for (var i = 0; i < count; i++)
            {
                var position = (double)(first + i - startFrame) * format.SampleRate / CaptureTimeline.SampleRate;
                var index = Math.Min((int)position, packet.Frames - 1);
                var next = Math.Min(index + 1, packet.Frames - 1);
                data[i] = _mono[index] + (_mono[next] - _mono[index]) * (float)(position - index);
            }
        }
        timeline.Put(channel, first, data);
    }

    private float ReadSample(ReadOnlySpan<byte> data)
    {
        float sample;
        if (_float)
            sample = _sampleBytes == 4 ? BinaryPrimitives.ReadSingleLittleEndian(data) : (float)BinaryPrimitives.ReadDoubleLittleEndian(data);
        else
            sample = _sampleBytes switch
            {
                1 => (data[0] - 128) / 128f,
                2 => BinaryPrimitives.ReadInt16LittleEndian(data) / 32768f,
                3 => (data[0] | data[1] << 8 | (sbyte)data[2] << 16) / 8388608f,
                _ => BinaryPrimitives.ReadInt32LittleEndian(data) / 2147483648f
            };
        return float.IsFinite(sample) ? Math.Clamp(sample, -1, 1) : 0;
    }

    private static bool ReadSampleType(WaveFormat format)
    {
        var encoding = format is WaveFormatExtensible extensible
            ? extensible.SubFormat == Pcm ? WaveFormatEncoding.Pcm : extensible.SubFormat == Float
                ? WaveFormatEncoding.IeeeFloat : WaveFormatEncoding.Unknown
            : format.Encoding;
        if (format.SampleRate > 0 && format.Channels > 0 && format.BlockAlign >= format.Channels * (format.BitsPerSample / 8))
        {
            if (encoding == WaveFormatEncoding.Pcm && format.BitsPerSample is 8 or 16 or 24 or 32) return false;
            if (encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample is 32 or 64) return true;
        }
        throw new NotSupportedException("音频端点格式不受支持。");
    }
}
