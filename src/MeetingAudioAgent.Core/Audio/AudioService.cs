using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
namespace MeetingAudioAgent.Core.Audio;

public sealed partial class AudioService(AppPaths paths, AppSettings settings) : IAudioService
{
    private const int SampleRate = 16_000;

    public async Task<IReadOnlyList<Chunk>> PrepareAsync(Recording recording, CancellationToken ct = default)
    {
        if (recording.SnapshotPath is null) throw new InvalidOperationException("尚未建立源文件快照");
        var directory = Path.Combine(paths.CacheDirectory, recording.Id.ToString("N"), recording.ConfigVersion);
        Directory.CreateDirectory(directory);
        var token = Guid.NewGuid().ToString("N");
        var decoded = Path.Combine(directory, token + ".decoded.tmp.wav");
        var mixed = Path.Combine(directory, token + ".mixed.tmp.wav");
        var processed = Path.Combine(directory, "processed.wav");
        var input = recording.SnapshotPath;
        var header = TryReadHeader(input);
        var canVerifyQuiet = true;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (header is not { SampleRate: SampleRate, Channels: 1 or 2 })
            {
                var ffmpeg = ResolveFfmpeg();
                // Never request two output channels to determine provenance. That would upmix mono.
                await DecodeWaveAsync(ffmpeg, input, decoded, ct, preserveChannels: true).ConfigureAwait(false);
                input = decoded;
                header = ReadHeader(decoded);
                if (header.Value.Channels > 2)
                {
                    await DecodeWaveAsync(ffmpeg, recording.SnapshotPath, mixed, ct).ConfigureAwait(false);
                    input = mixed;
                    header = ReadHeader(mixed);
                    canVerifyQuiet = false;
                }
            }

            var format = header.Value;
            var split = format.Channels == 2 && recording.ChannelLayout == CaptureChannelLayout.LeftMicrophoneRightComputer
                && (recording.RetranscribeWithSeparateChannels ?? recording.MicrophoneSelfPersonId is not null);
            if (recording.RetranscribeWithSeparateChannels == true && !split)
                throw new InvalidDataException("原始录音无法分离为麦克风和电脑双声道。");
            var duration = recording.ProcessingConfigJson is { } json ? JsonSerializer.Deserialize<ProcessingConfig>(json)?.ChunkSeconds ?? 240 : 240;
            var limit = SampleRate * Math.Clamp(duration, 1, 240);
            var chunks = await PrepareChunksAsync(recording, input, format, Path.Combine(directory, "chunks", token),
                split ? null : mixed, split, canVerifyQuiet, limit, ct).ConfigureAwait(false);
            if (!split)
            {
                if (format.Channels == 1 && input != mixed) File.Copy(input, mixed, true);
                File.Move(mixed, processed, true);
            }
            return chunks;
        }
        finally
        {
            DeleteTemporary(decoded);
            DeleteTemporary(mixed);
        }
    }

    public string ResolveFfmpeg() => FfmpegLocator.Resolve(paths, settings, AppContext.BaseDirectory);

    private static PcmWaveHeader? TryReadHeader(string path)
    {
        try { return ReadHeader(path); }
        catch (InvalidDataException) { return null; }
    }

    private static PcmWaveHeader ReadHeader(string path)
    {
        using var file = File.OpenRead(path);
        return WavePcm.ReadHeader(file);
    }

    private static async Task<IReadOnlyList<Chunk>> PrepareChunksAsync(Recording recording, string path, PcmWaveHeader format,
        string directory, string? mixedPath, bool split, bool canVerifyQuiet, int limit, CancellationToken ct)
    {
        using var input = File.OpenRead(path);
        input.Position = format.DataOffset;
        var stereo = format.Channels == 2;
        using var mixed = stereo && mixedPath is not null ? File.Create(mixedPath) : null;
        if (mixed is not null) WavePcm.WriteHeader(mixed, SampleRate, 1, format.SampleCount);
        var trackDingTalk = stereo && canVerifyQuiet && recording.ChannelLayout == CaptureChannelLayout.LeftMicrophoneRightComputer
            && recording.Capture?.HasPageNames == true;
        var analyzer = new AudioNonSpeechAnalyzer(trackDingTalk);
        var secondAnalyzer = stereo ? new AudioNonSpeechAnalyzer(trackDingTalk) : null;
        var bytes = new byte[checked((int)Math.Min(format.SampleCount, limit) * format.Channels * 2)];
        var result = new List<Chunk>();
        var trackActivity = trackDingTalk && MeetingStereo.HasRelevantPage(recording);
        byte[]? activity = null;

        for (long offset = 0; offset < format.SampleCount; offset += limit)
        {
            ct.ThrowIfCancellationRequested();
            var count = (int)Math.Min(limit, format.SampleCount - offset);
            var byteCount = count * format.Channels * 2;
            await input.ReadExactlyAsync(bytes.AsMemory(0, byteCount), ct).ConfigureAwait(false);
            if (stereo)
            {
                var (left, right) = Deinterleave(bytes, count);
                if (trackActivity) activity = MeetingStereo.Measure(left, right);
                analyzer.Observe(MemoryMarshal.Cast<byte, short>(left));
                secondAnalyzer!.Observe(MemoryMarshal.Cast<byte, short>(right));
                if (split)
                {
                    await AddChunk(offset, count, left, AudioChannel.Microphone).ConfigureAwait(false);
                    await AddChunk(offset, count, right, AudioChannel.Computer).ConfigureAwait(false);
                }
                else
                {
                    var mono = Mix(left, right);
                    mixed!.Write(mono);
                    await AddChunk(offset, count, mono, AudioChannel.Mixed).ConfigureAwait(false);
                }
            }
            else
            {
                var mono = bytes.AsSpan(0, byteCount).ToArray();
                if (canVerifyQuiet) analyzer.Observe(MemoryMarshal.Cast<byte, short>(mono));
                await AddChunk(offset, count, mono, AudioChannel.Mixed).ConfigureAwait(false);
            }
        }

        var firstRanges = analyzer.Finish();
        var secondRanges = secondAnalyzer?.Finish() ?? [];
        var mixedRanges = stereo && !split ? AudioNonSpeechRanges.Intersect(firstRanges, secondRanges) : firstRanges;
        for (var index = 0; index < result.Count; index++)
        {
            var chunk = result[index];
            var ranges = chunk.Channel switch
            {
                AudioChannel.Microphone => firstRanges,
                AudioChannel.Computer => secondRanges,
                _ => mixedRanges
            };
            var start = chunk.StartMs;
            var end = start + chunk.DurationMs;
            var local = LocalRanges(ranges, start, end);
            if (trackDingTalk)
                chunk = chunk with
                {
                    DingTalkLaneSilence = new(LocalRanges(analyzer.DingTalkQuietRanges, start, end),
                        LocalRanges(secondAnalyzer!.DingTalkQuietRanges, start, end))
                };
            var empty = local.Any(range => range.Kind == AudioNonSpeechKind.NearSilence
                && range.StartMs == 0 && range.EndMs == chunk.DurationMs);
            result[index] = local.Length == 0 ? chunk :
                chunk with { NonSpeechRanges = local, State = empty ? ChunkState.Completed : ChunkState.Pending };
        }
        return result;

        async Task AddChunk(long offset, long count, byte[] pcm, AudioChannel channel)
        {
            var wavPath = Path.Combine(directory, $"chunk-{result.Count:D5}.wav");
            WavePcm.Write(wavPath, new(SampleRate, 1, 16, pcm));
            using var saved = File.OpenRead(wavPath);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(saved, ct).ConfigureAwait(false));
            result.Add(new(Guid.NewGuid(), recording.Id, result.Count, recording.ConfigVersion, wavPath, offset, count, SampleRate, hash)
            {
                Channel = channel,
                MeetingStereoActivity = activity,
                MicrophoneSelfPersonId = channel == AudioChannel.Microphone ? recording.MicrophoneSelfPersonId : null
            });
        }
    }

    private static AudioNonSpeechRange[] LocalRanges(IReadOnlyList<AudioNonSpeechRange> ranges, long start, long end) =>
        ranges.Where(range => range.StartMs < end && start < range.EndMs)
            .Select(range => new AudioNonSpeechRange(Math.Max(0, range.StartMs - start),
                Math.Min(range.EndMs, end) - start, range.Kind)).ToArray();

    internal static (byte[] Left, byte[] Right) Deinterleave(byte[] bytes, int count)
    {
        var left = new byte[count * 2];
        var right = new byte[count * 2];
        var samples = MemoryMarshal.Cast<byte, short>(bytes.AsSpan());
        var leftSamples = MemoryMarshal.Cast<byte, short>(left.AsSpan());
        var rightSamples = MemoryMarshal.Cast<byte, short>(right.AsSpan());
        for (var frame = 0; frame < count; frame++)
        {
            leftSamples[frame] = samples[frame * 2];
            rightSamples[frame] = samples[frame * 2 + 1];
        }
        return (left, right);
    }

    internal static byte[] Mix(byte[] left, byte[] right)
    {
        var first = MemoryMarshal.Cast<byte, short>(left.AsSpan());
        var second = MemoryMarshal.Cast<byte, short>(right.AsSpan());
        long energyFirst = 0, energySecond = 0, cross = 0;
        for (var i = 0; i < first.Length; i++)
        {
            energyFirst += first[i] * (int)first[i];
            energySecond += second[i] * (int)second[i];
            cross += first[i] * (int)second[i];
        }
        // A nearly identical waveform with reversed polarity would otherwise cancel in mono.
        if (cross < -0.998 * Math.Sqrt((double)energyFirst * energySecond))
            return energyFirst >= energySecond ? left : right;
        for (var i = 0; i < first.Length; i++)
            first[i] = (short)((first[i] + second[i]) / 2);
        return left;
    }

    private static void DeleteTemporary(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static async Task DecodeWaveAsync(string executable, string source, string destination, CancellationToken ct,
        bool preserveChannels = false, bool preserveSampleRate = false, long startMs = 0, long? durationMs = null)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        var arguments = new List<string> { "-nostdin", "-hide_banner", "-v", "error", "-y" };
        static string Seconds(long ms) => (ms / 1000m).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (startMs > 0) arguments.AddRange(["-ss", Seconds(startMs)]);
        arguments.AddRange(["-i", source, "-vn", "-c:a", "pcm_s16le"]);
        if (durationMs.HasValue) arguments.AddRange(["-t", Seconds(durationMs.Value)]);
        if (!preserveSampleRate) arguments.AddRange(["-ar", "16000"]);
        if (!preserveChannels) arguments.AddRange(["-ac", "1"]);
        arguments.Add(destination);
        foreach (var arg in arguments)
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("FFmpeg 未能启动");
        using var registration = ct.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } });
        var errorTask = process.StandardError.ReadToEndAsync();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            await stdoutTask.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidDataException("FFmpeg 转换失败：" + error[..Math.Min(error.Length, 2000)]);
        }
        catch
        {
            // Cancellation may signal before FFmpeg's process handle has closed the partial file.
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            try { await Task.WhenAll(errorTask, stdoutTask).ConfigureAwait(false); } catch (IOException) { }
            try { File.Delete(destination); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
