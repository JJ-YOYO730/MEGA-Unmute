using System.Text;
using MeetingAudioAgent.Core.Contracts;

namespace MeetingAudioAgent.Voice;

public sealed class VoiceQualityException(string message) : InvalidOperationException(message);
public sealed record SelectedVoice(short[] Pcm, float[] Samples, IReadOnlyList<TimeRange> UsedRanges,
    double Rms, long EffectiveVoiceMs, double ClippedRatio)
{
    /// <summary>Level applied to quiet speech before analysis; 1 when the audio already passed as recorded.</summary>
    public double Gain { get; init; } = 1;
}

public static class VoiceQuality
{
    public const string Version = "pcm16-16k-mono-range-quality-v1";
    public const int SampleRate = 16000;
    public const int MaximumSeconds = VoiceMatchRequest.MaximumScoredVoiceMs / 1000;
    public static SelectedVoice Select(short[] pcm, IReadOnlyList<TimeRange> ranges, int minimumDurationMs = 3000)
        => Select(pcm, ranges, minimumDurationMs, minimumContinuousMs: 1500);

    public static SelectedVoice SelectForMeetingCluster(short[] pcm, IReadOnlyList<TimeRange> ranges)
        => Select(pcm, ranges, VoiceMatchRequest.MinimumClusteringMs, VoiceMatchRequest.MinimumClusteringMs);

    private static SelectedVoice Select(short[] pcm, IReadOnlyList<TimeRange> ranges, int minimumDurationMs, int minimumContinuousMs)
    {
        if (ranges.Count is 0 or > 256) throw new VoiceQualityException("需要选择明确的单人声音区间（最多256段）。");
        var ordered = ranges.OrderBy(x => x.StartMs).ToArray();
        long previousEnd = -1;
        foreach (var r in ordered)
        {
            if (!r.StartMs.HasValue || !r.EndMs.HasValue || r.StartMs < 0 || r.EndMs <= r.StartMs || r.EndMs > pcm.LongLength * 1000 / SampleRate)
                throw new VoiceQualityException("声音区间缺少可靠时间或超出分片范围，人物未知。");
            if (r.IsOverlapping || r.StartMs < previousEnd) throw new VoiceQualityException("重叠讲话区间不能用于人物声音注册或匹配。");
            previousEnd = r.EndMs.Value;
        }
        var selected = new List<short>(SampleRate * MaximumSeconds);
        var used = new List<TimeRange>();
        foreach (var r in ordered)
        {
            var start = checked((int)(r.StartMs!.Value * SampleRate / 1000));
            var count = (int)Math.Min(r.EndMs!.Value * SampleRate / 1000 - start,SampleRate * MaximumSeconds-selected.Count);
            if (count <= 0) break;
            selected.AddRange(pcm.AsSpan(start,count).ToArray());
            used.Add(new(r.StartMs,start * 1000L / SampleRate + count * 1000L / SampleRate));
        }
        if (selected.Count < SampleRate * minimumDurationMs / 1000 || !used.Any(range => range.EndMs - range.StartMs >= minimumContinuousMs))
            throw new VoiceQualityException(FormattableString.Invariant($"清晰声音总时长至少需要 {minimumDurationMs / 1000d:0.#} 秒。"));
        var array = selected.ToArray(); var waveform = array.Select(x => x/32768f).ToArray();
        var clipped = 0; var crossings = 0;
        for (var i = 0; i < array.Length; i++)
        {
            if (Math.Abs((int)array[i]) >= 32760) clipped++;
            if (i > 0 && Math.Sign(array[i]) != Math.Sign(array[i-1])) crossings++;
        }
        if (clipped/(double)array.Length > .05) throw new VoiceQualityException("声音削波过多，请换用未失真的单人发言。");
        if (crossings/(double)array.Length > .48) throw new VoiceQualityException("声音高频噪声过多，请换用清晰的单人发言。");
        var level = Measure(waveform, used);
        var gain = 1d;
        if (level.Rms < .005 || level.LongestActiveMs < minimumContinuousMs)
        {
            // Quiet speakers (far from the microphone, or a low playback volume) used to be rejected outright.
            // Audio that already passed is never rescaled, so existing samples and cached vectors keep their values.
            gain = QuietSpeechGain(level.FrameRms);
            if (gain <= 1) throw new VoiceQualityException("有效有声区间不足或音量过低，请选择清晰的单人发言。");
            array = array.Select(x => (short)Math.Clamp(Math.Round(x * gain), short.MinValue, short.MaxValue)).ToArray();
            waveform = array.Select(x => x/32768f).ToArray();
            level = Measure(waveform, used);
            if (level.Rms < .005 || level.LongestActiveMs < minimumContinuousMs)
                throw new VoiceQualityException("有效有声区间不足或音量过低，请选择清晰的单人发言。");
        }
        return new(array,waveform,used,level.Rms,level.ActiveFrames*20,clipped/(double)array.Length) { Gain = gain };
    }

    /// <summary>Loudest sustained speech is brought to about -26 dBFS; quiet speech may rise by at most 30 dB.</summary>
    public const double MaximumQuietGain = 31.6;
    private const double TargetSpeechLevel = .05;
    /// <summary>Speech must stand at least 12 dB above the background, so a boost never turns noise into a voice.</summary>
    private const double MinimumSpeechToNoise = 4;

    internal static double QuietSpeechGain(IReadOnlyList<double> frameRms)
    {
        if (frameRms.Count < 10) return 1;
        var ordered = frameRms.Order().ToArray();
        var speech = ordered[(int)Math.Floor((ordered.Length - 1) * .95)];
        var background = ordered[(int)Math.Floor((ordered.Length - 1) * .20)];
        if (speech < 1e-4 || speech < background * MinimumSpeechToNoise) return 1;
        return Math.Min(MaximumQuietGain, TargetSpeechLevel / speech);
    }

    private sealed record Level(double Rms, int LongestActiveMs, int ActiveFrames, IReadOnlyList<double> FrameRms);

    private static Level Measure(float[] waveform, IReadOnlyList<TimeRange> used)
    {
        const int frameSize = 320;
        double sum = 0;
        foreach (var x in waveform) sum += x * (double)x;
        var frames = new List<double>(waveform.Length / frameSize + 1);
        var longestActiveMs = 0; var activeFrames = 0; var cursor = 0;
        foreach (var range in used)
        {
            var end = cursor + checked((int)((range.EndMs!.Value - range.StartMs!.Value) * SampleRate / 1000));
            var activeRunMs = 0;
            var quietMs = 0;
            for (var frame = cursor; frame + frameSize <= end; frame += frameSize)
            {
                double energy = 0;
                for (var sample = frame; sample < frame + frameSize; sample++)
                    energy += waveform[sample] * (double)waveform[sample];
                var frameRms = Math.Sqrt(energy / frameSize);
                frames.Add(frameRms);
                if (frameRms >= .01)
                {
                    activeFrames++;
                    activeRunMs += 20;
                    quietMs = 0;
                    longestActiveMs = Math.Max(longestActiveMs, activeRunMs);
                }
                else if ((quietMs += 20) >= 240) activeRunMs = 0;
            }
            cursor = end;
        }
        return new(waveform.Length == 0 ? 0 : Math.Sqrt(sum / waveform.Length), longestActiveMs, activeFrames, frames);
    }

    public static short[] ReadWave(string path)
    {
        using var stream = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        using var reader = new BinaryReader(stream,Encoding.ASCII);
        if (stream.Length < 44 || Encoding.ASCII.GetString(reader.ReadBytes(4)) != "RIFF") throw new VoiceQualityException("需要16kHz单声道PCM16 WAV处理副本。");
        reader.ReadUInt32(); if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "WAVE") throw new VoiceQualityException("WAV文件头无效。");
        var formatOk = false; byte[]? data = null;
        while (stream.Position + 8 <= stream.Length)
        {
            var id = Encoding.ASCII.GetString(reader.ReadBytes(4)); var length = reader.ReadUInt32(); var end = stream.Position + length;
            if (end > stream.Length) throw new VoiceQualityException("WAV文件不完整。");
            if (id == "fmt ")
            {
                if (length < 16) throw new VoiceQualityException("WAV格式无效。");
                var format = reader.ReadUInt16(); var channels = reader.ReadUInt16(); var rate = reader.ReadUInt32();
                reader.ReadUInt32(); var align = reader.ReadUInt16(); var bits = reader.ReadUInt16();
                formatOk = format == 1 && channels == 1 && rate == SampleRate && align == 2 && bits == 16;
            }
            if (id == "data")
            {
                // Bound reads even when an arbitrary file is passed instead of the normal <=240s chunk.
                if (length > SampleRate*2*3600 || length % 2 != 0) throw new VoiceQualityException("WAV声音数据长度无效或超过一小时。");
                data = reader.ReadBytes((int)length);
            }
            stream.Position = end + (length & 1);
        }
        if (!formatOk || data is null) throw new VoiceQualityException("需要16kHz单声道PCM16 WAV处理副本。");
        var samples = new short[data.Length/2]; Buffer.BlockCopy(data,0,samples,0,data.Length); return samples;
    }
    public static void WriteWave(string path, short[] samples)
    {
        using var writer = new BinaryWriter(File.Create(path),Encoding.ASCII);
        writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(36+samples.Length*2); writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(SampleRate); writer.Write(SampleRate*2); writer.Write((short)2); writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(samples.Length*2); foreach (var sample in samples) writer.Write(sample);
    }
}
