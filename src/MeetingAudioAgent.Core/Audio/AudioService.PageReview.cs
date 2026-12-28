using System.Security.Cryptography;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core.Audio;

public sealed partial class AudioService
{
    // Old recordings have only the exact-silence map. Recover activity locally on an
    // explicit transcript read, never during the minutes scanner or voice enrolment.
    private readonly SemaphoreSlim pageReviewGate = new(1, 1);
    private readonly Dictionary<(string Hash, long Start, long Length), byte[]> pageReviewCache = [];

    internal async Task<IReadOnlyList<Chunk>> ReviewStereoAsync(Recording recording, IReadOnlyList<Chunk> chunks,
        IReadOnlyList<Utterance> visible, CancellationToken ct)
    {
        if (!MeetingStereo.HasRelevantPage(recording) || recording.AudioRetiredAtUtc.HasValue ||
            recording is not { State: RecordingState.Completed, ContentHash: { Length: 64 } hash, SnapshotPath: { } file } ||
            !File.Exists(file) || chunks.All(c => c.MeetingStereoActivity != null)) return chunks;

        var times = recording.Capture!.DingTalkSpeakerSamples!
            .Where(f => f.Available && f.Name != null && !DingTalkSpeakerAlignment.IsWeComShareText(f.Name))
            .Select(f => f.AtMs).Order().ToArray();
        bool HasName(Utterance line)
        {
            if (line.StartMs is not long start || line.EndMs is not long end || line.IsLocked ||
                line.PersonId.HasValue || line.ExplicitlyClearedIdentity) return false;
            int i = Array.BinarySearch(times, start);
            if (i < 0) i = ~i;
            return i + 2 < times.Length && times[i + 2] < end;
        }
        var interested = visible.Where(HasName).Select(l => l.ChunkId).ToHashSet();
        if (interested.Count == 0) return chunks;
        var windows = chunks.Where(c => interested.Contains(c.Id)).Select(c => (c.StartSample, c.SampleCount)).ToHashSet();
        await pageReviewGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = chunks.ToArray();
            using var snapshot = File.OpenRead(file);
            bool verified = false;
            for (int i = 0; i < result.Length; i++)
            {
                var c = result[i];
                if (c.MeetingStereoActivity != null || !windows.Contains((c.StartSample, c.SampleCount)) || c.SampleRate != SampleRate ||
                    c.StartSample < 0 || c.SampleCount is <= 0 or > SampleRate * 240 ||
                    c.RecordingId != recording.Id ||
                    c.SourceRecordingId is { } source && source != recording.Id) continue;
                var key = (hash, c.StartSample, c.SampleCount);
                if (!pageReviewCache.TryGetValue(key, out var bins))
                {
                    if (!verified)
                    {
                        var digest = await SHA256.HashDataAsync(snapshot, ct).ConfigureAwait(false);
                        if (!hash.Equals(Convert.ToHexString(digest), StringComparison.OrdinalIgnoreCase)) return chunks;
                        verified = true;
                    }
                    var directory = Path.Combine(paths.CacheDirectory, recording.Id.ToString("N"));
                    Directory.CreateDirectory(directory);
                    // A previous process may have exited between decode and disposal.
                    foreach (var pending in Directory.EnumerateFiles(directory, "*.review.tmp.wav"))
                        if (Guid.TryParseExact(Path.GetFileName(pending)[..^".review.tmp.wav".Length], "N", out _) &&
                            File.GetLastWriteTimeUtc(pending) < DateTime.UtcNow.AddHours(-1)) DeleteTemporary(pending);
                    var wav = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".review.tmp.wav");
                    try
                    {
                        await DecodeWaveAsync(ResolveFfmpeg(), file, wav, ct, preserveChannels: true,
                            startMs: c.StartMs, durationMs: c.DurationMs).ConfigureAwait(false);
                        using var input = File.OpenRead(wav);
                        var header = WavePcm.ReadHeader(input);
                        if (header is not { Channels: 2, SampleRate: SampleRate } ||
                            Math.Abs(header.SampleCount - c.SampleCount) > SampleRate / 10) continue;
                        bins = new byte[header.SampleCount / 1600];
                        var buffer = new byte[SampleRate * 4];
                        input.Position = header.DataOffset;
                        for (int j = 0; j < bins.Length; j += 10)
                        {
                            int count = Math.Min(10, bins.Length - j) * 1600;
                            await input.ReadExactlyAsync(buffer.AsMemory(0, count * 4), ct).ConfigureAwait(false);
                            var (left, right) = Deinterleave(buffer, count);
                            MeetingStereo.Measure(left, right).CopyTo(bins, j);
                        }
                        if (pageReviewCache.Count >= 128) pageReviewCache.Clear();
                        pageReviewCache[key] = bins;
                    }
                    finally { DeleteTemporary(wav); }
                }
                result[i] = c with { MeetingStereoActivity = bins };
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Missing decoder or expired audio must not make the saved transcript unreadable.
            ct.ThrowIfCancellationRequested();
            return chunks;
        }
        finally { pageReviewGate.Release(); }
    }
}
