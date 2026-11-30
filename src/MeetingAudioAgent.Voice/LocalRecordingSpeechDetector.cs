using System.Buffers.Binary;
using System.Security.Cryptography;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Voice;

public sealed class LocalRecordingSpeechDetector(AppPaths paths, AppSettings settings) : IRecordingSpeechDetector
{
    private const int SampleRate = 16_000;
    private const int Window = 512;
    private const string FileName = "silero_vad.onnx";
    private const string ModelHash = "9E2449E1087496D8D4CABA907F23E0BD3F78D91FA552479BB9C23AC09CBB1FD6";
    private static readonly Lazy<string> ModelFile = new(FindModel);

    public Task<long> CountSpeechAsync(string audioPath, long minimumMilliseconds, CancellationToken ct = default) =>
        Task.Run(async () =>
        {
            if (minimumMilliseconds <= 0) return 0L;
            var model = ModelFile.Value;
            using var input = File.OpenRead(audioPath);
            if (TryReadHeader(input) is { SampleRate: SampleRate } header)
                return Count(input, header, model, minimumMilliseconds, ct);
            var decoded = Path.Combine(paths.CacheDirectory, Guid.NewGuid().ToString("N") + ".vad.wav");
            try
            {
                var decoder = FfmpegLocator.Resolve(paths, settings, AppContext.BaseDirectory);
                await AudioService.DecodeWaveAsync(decoder, audioPath, decoded, ct, preserveChannels: true).ConfigureAwait(false);
                using var wave = File.OpenRead(decoded);
                return Count(wave, WavePcm.ReadHeader(wave), model, minimumMilliseconds, ct);
            }
            finally
            {
                try { File.Delete(decoded); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }, ct);

    internal static long MeasureContinuousSpeech(short[] pcm, MeetingAudioAgent.Core.Contracts.TimeRange range, CancellationToken ct)
    {
        var first = checked((int)(range.StartMs!.Value * 16));
        var end = checked((int)(range.EndMs!.Value * 16));
        if (first < 0 || end > pcm.Length || first >= end) return 0;
        using var detector = new NativeRecordingVad(ModelFile.Value, SampleRate, Window);
        var frame = new float[Window];
        long longest = 0;
        for (var start = first; start < end; start += Window)
        {
            ct.ThrowIfCancellationRequested();
            var count = Math.Min(Window, end - start);
            for (var i = 0; i < count; i++) frame[i] = pcm[start + i] / 32768f;
            Array.Clear(frame, count, Window - count);
            detector.Accept(frame);
            Drain();
        }
        detector.Flush();
        Drain();
        return longest * 1000 / SampleRate;
        void Drain()
        {
            while (detector.TryTakeSegment(out var segment))
                longest = Math.Max(longest, Math.Min(segment.Samples, end - first - segment.Start));
        }
    }

    private static PcmWaveHeader? TryReadHeader(Stream stream)
    {
        try { return WavePcm.ReadHeader(stream); }
        catch (InvalidDataException) { return null; }
    }

    private static string FindModel()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                var file = Path.Combine(directory.FullName, "assets", "models", FileName);
                if (!File.Exists(file)) continue;
                using var model = File.OpenRead(file);
                if (!string.Equals(Convert.ToHexString(SHA256.HashData(model)), ModelHash, StringComparison.Ordinal))
                    throw new InvalidDataException("本地人声检测模型校验失败");
                return file;
            }
        }
        throw new FileNotFoundException("缺少本地人声检测模型，请重新完整解压 Unmute。");
    }

    private static long Count(Stream input, PcmWaveHeader header, string model, long minimum, CancellationToken ct)
    {
        var detectors = new List<NativeRecordingVad>(header.Channels);
        var lane = new float[Window];
        var stride = header.Channels * sizeof(short);
        var bytes = new byte[Window * stride];
        var segments = new List<(long Start, long End)>();
        try
        {
            for (var index = 0; index < header.Channels; index++) detectors.Add(new(model, SampleRate, Window));
            input.Position = header.DataOffset;
            for (long offset = 0; offset < header.SampleCount; offset += Window)
            {
                ct.ThrowIfCancellationRequested();
                var count = (int)Math.Min(Window, header.SampleCount - offset);
                input.ReadExactly(bytes.AsSpan(0, count * stride));
                var previousCount = segments.Count;
                for (var channel = 0; channel < detectors.Count; channel++)
                {
                    for (var sample = 0; sample < count; sample++)
                        lane[sample] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(sample * stride + channel * 2)) / 32768f;
                    Array.Clear(lane, count, Window - count);
                    detectors[channel].Accept(lane);
                    Drain(detectors[channel]);
                }
                if (segments.Count != previousCount && SpeechMilliseconds() >= minimum) return minimum;
            }
            foreach (var detector in detectors)
            {
                detector.Flush();
                Drain(detector);
            }
            return SpeechMilliseconds();
        }
        finally
        {
            foreach (var detector in detectors) detector.Dispose();
        }

        void Drain(NativeRecordingVad detector)
        {
            while (detector.TryTakeSegment(out var segment))
                segments.Add((Math.Max(0, segment.Start), Math.Min(header.SampleCount, segment.Start + segment.Samples)));
        }

        long SpeechMilliseconds()
        {
            // When both channels hear the same person, count each point on the recording clock once.
            long samples = 0, last = 0;
            foreach (var (start, end) in segments.OrderBy(segment => segment.Start))
            {
                if (end <= last) continue;
                samples += end - Math.Max(start, last);
                last = end;
            }
            return samples * 1000 / SampleRate;
        }
    }
}
