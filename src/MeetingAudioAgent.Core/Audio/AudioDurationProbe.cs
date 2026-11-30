using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Core.Audio;

internal static partial class AudioDurationProbe
{
    internal static async Task<long?> ReadAsync(string path, AppPaths paths, AppSettings settings, CancellationToken ct)
    {
        try
        {
            if (Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase) && ReadWaveLength(path) is { } waveMs)
                return waveMs;

            var executable = FfmpegLocator.Resolve(paths, settings, AppContext.BaseDirectory);
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            // The packaged FFmpeg has the WAV muxer only. With no output it opens the
            // input and prints header metadata without decoding or creating a file.
            foreach (var arg in new[] { "-nostdin", "-hide_banner", "-protocol_whitelist", "file", "-i", path })
                start.ArgumentList.Add(arg);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var process = Process.Start(start) ?? throw new IOException("无法启动音频组件。");
            using var cancellation = timeout.Token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(true); }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            });
            var diagnostic = process.StandardError.ReadToEndAsync(timeout.Token);
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var message = await diagnostic.ConfigureAwait(false);
            await output.ConfigureAwait(false);
            if (process.ExitCode == 1 && AudioStream().IsMatch(message)
                && message.Contains("At least one output file must be specified", StringComparison.Ordinal)
                && TimeSpan.TryParse(DurationField().Match(message).Groups[1].Value, CultureInfo.InvariantCulture, out var duration)
                && duration > TimeSpan.Zero)
                return (long)duration.TotalMilliseconds;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        return null;
    }

    private static long? ReadWaveLength(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new BinaryReader(stream);
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("RIFF"u8) || stream.Length < 12) return null;
        var declaredSize = reader.ReadUInt32();
        if (declaredSize + 8L > stream.Length || !reader.ReadBytes(4).AsSpan().SequenceEqual("WAVE"u8)) return null;
        uint? bytesPerSecond = null, dataLength = null;
        while (stream.Position <= stream.Length - 8)
        {
            var type = reader.ReadBytes(4);
            var length = reader.ReadUInt32();
            var end = stream.Position + length;
            if (end > stream.Length) return null;
            if (type.AsSpan().SequenceEqual("fmt "u8) && length >= 16)
            {
                if (reader.ReadUInt16() != 1) return null; // Compressed WAV uses the FFmpeg duration.
                _ = reader.ReadUInt16();
                _ = reader.ReadUInt32();
                bytesPerSecond = reader.ReadUInt32();
            }
            else if (type.AsSpan().SequenceEqual("data"u8)) dataLength = length;
            if (bytesPerSecond is > 0 && dataLength is > 0) return dataLength.Value * 1000L / bytesPerSecond.Value;
            stream.Position = end + length % 2;
        }
        return null;
    }

    [GeneratedRegex(@"Duration:\s+(\d+:\d+:\d+(?:\.\d+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex DurationField();

    [GeneratedRegex(@"^\s+Stream #0:[^\r\n]*:\s+Audio:", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex AudioStream();
}
