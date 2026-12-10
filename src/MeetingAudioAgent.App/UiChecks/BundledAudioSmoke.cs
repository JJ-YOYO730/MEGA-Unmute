using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.App;

internal static class BundledAudioSmoke
{
    internal static async Task VerifyAsync(string tempDirectory)
    {
        var executable = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "components", "ffmpeg", "ffmpeg.exe"));
        if (!File.Exists(executable)) throw new FileNotFoundException("发布验收失败：随软件内置的音频组件 FFmpeg 缺失。", executable);

        var directory = Path.Combine(tempDirectory, "内置音频 验证-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var paths = AppPaths.CreateDefault(Path.Combine(directory, "data"));
        paths.EnsureDirectories();
        if (Directory.EnumerateFileSystemEntries(paths.ToolsDirectory).Any()) throw new InvalidOperationException("内置音频验收必须使用空的用户音频组件目录。");
        var settings = new AppSettings { FfmpegPath = null };
        var audio = new AudioService(paths, settings);
        if (!string.Equals(audio.ResolveFfmpeg(), executable, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("未配置音频组件路径时，未使用软件随附的 FFmpeg。");

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var version = (await RunFfmpegAsync(executable, ["-version"], timeout.Token)).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).First();
        var wavPath = Path.Combine(directory, "合成测试 双声道48k-241秒.wav");
        WriteSyntheticWave(wavPath, 241);
        var wavReport = await VerifyConversionAsync(audio, paths, wavPath, "PCM16 WAV", 241, timeout.Token);

        var mp3Path = Path.Combine(directory, "合成测试 双声道48k-3秒.mp3");
        using (var fixture = typeof(BundledAudioSmoke).Assembly.GetManifestResourceStream("MeetingAudioAgent.App.Resources.BundledAudioSmokeFixture.mp3") ?? throw new InvalidOperationException("合成 MP3 验收资源缺失。"))
        using (var destination = File.Create(mp3Path))
            await fixture.CopyToAsync(destination, timeout.Token);
        var mp3Report = await VerifyConversionAsync(audio, paths, mp3Path, "MP3", 3, timeout.Token);

        var report = new
        {
            success = true,
            executablePath = executable,
            executableSha256 = await HashAsync(executable, timeout.Token),
            version,
            customFfmpegPath = settings.FfmpegPath,
            userToolsDirectoryInitiallyEmpty = true,
            sourcesAreSynthetic = true,
            externalNetworkRequests = 0,
            cases = new[] { wavReport, mp3Report }
        };
        await File.WriteAllTextAsync(Path.Combine(tempDirectory, "audio-bundle-check.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), timeout.Token);
    }

    private static async Task<AudioCaseReport> VerifyConversionAsync(AudioService audio, AppPaths paths, string sourcePath, string sourceFormat, int seconds, CancellationToken ct)
    {
        var sourceHashBefore = await HashAsync(sourcePath, ct);
        var recording = new Recording(Guid.NewGuid(), Path.GetFileName(sourcePath), sourceHashBefore, sourcePath, "bundled-audio-smoke", RecordingState.Ready);
        var chunks = await audio.PrepareAsync(recording, ct);
        var sourceHashAfter = await HashAsync(sourcePath, ct);
        if (sourceHashBefore != sourceHashAfter) throw new InvalidOperationException("音频转换修改了合成源文件。");

        var processedPath = Path.Combine(paths.CacheDirectory, recording.Id.ToString("N"), recording.ConfigVersion, "processed.wav");
        var processed = WavePcm.Read(processedPath);
        var expectedSamples = (long)seconds * 16000;
        ValidatePcm(processed);
        if (processed.SampleCount != expectedSamples) throw new InvalidOperationException($"{sourceFormat} 转换后样本数异常：{processed.SampleCount}，预期 {expectedSamples}。");
        if (chunks.Count != (expectedSamples + 240 * 16000 - 1) / (240 * 16000)) throw new InvalidOperationException("内置音频分段数量异常。");

        var reports = new List<ChunkReport>();
        long cursor = 0;
        foreach (var chunk in chunks)
        {
            var wave = WavePcm.Read(chunk.WavPath);
            ValidatePcm(wave);
            if (chunk.StartSample != cursor || chunk.SampleCount != wave.SampleCount || chunk.SampleRate != 16000 || chunk.SampleCount is < 1 or > 3840000) throw new InvalidOperationException("内置音频分段样本边界或格式异常。");
            if (!processed.Data.AsSpan(checked((int)(cursor * 2)), wave.Data.Length).SequenceEqual(wave.Data)) throw new InvalidOperationException("内置音频分段未保留处理副本的连续样本。");
            var hash = await HashAsync(chunk.WavPath, ct);
            if (hash != chunk.Sha256) throw new InvalidOperationException("内置音频分段校验值与处理结果不一致。");
            reports.Add(new(chunk.WavPath, chunk.StartSample, chunk.SampleCount, Describe(wave), hash));
            cursor += chunk.SampleCount;
        }
        if (cursor != expectedSamples) throw new InvalidOperationException("内置音频分段总时长或样本数异常。");

        return new(sourcePath, sourceFormat, 48000, 2, seconds, expectedSamples, sourceHashBefore, sourceHashAfter, processedPath, Describe(processed), await HashAsync(processedPath, ct), reports);
    }

    private static void ValidatePcm(PcmWave wave)
    {
        if (wave.SampleRate != 16000 || wave.Channels != 1 || wave.BitsPerSample != 16) throw new InvalidOperationException("内置音频组件未生成 16kHz 单声道 PCM16 处理副本。");
    }

    private static AudioMetadata Describe(PcmWave wave) => new(wave.SampleRate, wave.Channels, wave.BitsPerSample, wave.SampleCount, (double)wave.SampleCount / wave.SampleRate);

    private static void WriteSyntheticWave(string path, int seconds)
    {
        const int sampleRate = 48000;
        var frames = checked(sampleRate * seconds);
        var data = new byte[checked(frames * 4)];
        for (var frame = 0; frame < frames; frame++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(frame * 4, 2), (short)(Math.Sin(2 * Math.PI * 220 * frame / sampleRate) * 3500));
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(frame * 4 + 2, 2), (short)(Math.Sin(2 * Math.PI * 440 * frame / sampleRate) * 2800));
        }
        WavePcm.Write(path, new(sampleRate, 2, 16, data));
    }

    private static async Task<string> RunFfmpegAsync(string executable, string[] arguments, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new IOException("内置 FFmpeg 未能启动。");
        using var registration = ct.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } });
        var outputTask = process.StandardOutput.ReadToEndAsync(ct);
        var errorTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0) throw new InvalidOperationException("内置 FFmpeg 合成音频验收失败：" + error[..Math.Min(error.Length, 2000)]);
        return output;
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
    }

    private sealed record AudioMetadata(int SampleRate, int Channels, int BitsPerSample, long SampleCount, double DurationSeconds);
    private sealed record ChunkReport(string Path, long StartSample, long SampleCount, AudioMetadata Audio, string Sha256);
    private sealed record AudioCaseReport(string SourcePath, string SourceFormat, int SourceSampleRate, int SourceChannels, int ExpectedDurationSeconds, long ExpectedOutputSamples, string SourceSha256Before, string SourceSha256After, string ProcessedPath, AudioMetadata ProcessedAudio, string ProcessedSha256, IReadOnlyList<ChunkReport> Chunks);
}
