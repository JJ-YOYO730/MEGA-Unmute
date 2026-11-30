using System.Security.Cryptography;
using System.Text;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core.Audio;

internal static class StereoEchoEvidence
{
    private const int MaximumLagMs = 450;
    private const int TimestampToleranceMs = 160;
    private const int MinimumTurnMs = 900;

    internal static IReadOnlyDictionary<Guid, Guid> Find(Chunk microphone, Chunk computer,
        IReadOnlyList<Utterance> microphoneLines, IReadOnlyList<Utterance> computerLines, CancellationToken ct,
        ISet<Guid>? verifiedWeakMicrophoneIds = null, short[]? verifiedMicrophoneSamples = null, short[]? verifiedComputerSamples = null,
        IDictionary<Guid, Guid>? possibleEchoes = null)
    {
        if (microphone.Channel != AudioChannel.Microphone || computer.Channel != AudioChannel.Computer
            || microphone.RecordingId != computer.RecordingId || microphone.SourceRecordingId != computer.SourceRecordingId
            || microphone.StartSample != computer.StartSample || microphone.SampleCount != computer.SampleCount
            || microphone.SampleRate != 16_000 || computer.SampleRate != 16_000)
            return new Dictionary<Guid, Guid>();

        var remote = computerLines.Where(line => ReliableTiming(line, computer))
            .Select(line => (Line: line, Text: Normalize(line.OriginalText))).Where(item => item.Text.Length >= 8).ToArray();
        var candidates = new List<(Guid Microphone, Guid Computer, bool Confirmed, bool Weak)>();
        foreach (var mic in microphoneLines.Where(line => ReliableTiming(line, microphone)))
        {
            ct.ThrowIfCancellationRequested();
            var text = Normalize(mic.OriginalText);
            if (text.Length < 8) continue;
            foreach (var (pc, remoteText) in remote)
            {
                var canFold = !mic.IsOverlapping && !pc.IsOverlapping;
                var exact = canFold && text == remoteText && Synchronized(mic, pc);
                // Only fold into a computer line covering the microphone turn, never into one covering its prefix alone.
                var covered = pc.LocalStartMs <= mic.LocalStartMs + TimestampToleranceMs
                    && pc.LocalEndMs >= mic.LocalEndMs - TimestampToleranceMs;
                if (!exact && !covered) continue;
                verifiedMicrophoneSamples ??= ReadVerifiedSamples(microphone);
                verifiedComputerSamples ??= ReadVerifiedSamples(computer);
                if (verifiedMicrophoneSamples?.LongLength != microphone.SampleCount
                    || verifiedComputerSamples?.LongLength != computer.SampleCount) return new Dictionary<Guid, Guid>();
                var start = checked((int)mic.LocalStartMs!.Value * 16);
                var end = checked((int)mic.LocalEndMs!.Value * 16);
                var playbackDelay = covered ? WeakPlaybackEcho.FindDelay(verifiedMicrophoneSamples, verifiedComputerSamples, start, end,
                    checked((int)pc.LocalStartMs!.Value * 16), checked((int)pc.LocalEndMs!.Value * 16), ct) : null;
                var weak = canFold && playbackDelay is { } delay
                    && (WeakPlaybackEcho.ExplainsWholeTurn(verifiedMicrophoneSamples, verifiedComputerSamples, start, end, delay, ct)
                        || WeakPlaybackEcho.ExplainsFilteredTurn(verifiedMicrophoneSamples, verifiedComputerSamples, start, end, delay, ct));
                var confirmed = weak || exact && LegacyDelay(verifiedMicrophoneSamples, verifiedComputerSamples, mic, pc, ct) is { } lag
                    && WeakPlaybackEcho.ExplainsWholeTurn(verifiedMicrophoneSamples, verifiedComputerSamples, start, end, lag, ct);
                if (confirmed || playbackDelay.HasValue) candidates.Add((mic.Id, pc.Id, confirmed, weak));
            }
        }

        var uniqueComputer = candidates.GroupBy(pair => pair.Computer).Where(group => group.Count() == 1)
            .Select(group => group.Key).ToHashSet();
        var result = new Dictionary<Guid, Guid>();
        foreach (var group in candidates.GroupBy(pair => pair.Microphone).Where(group => group.Count() == 1))
        {
            var pair = group.Single();
            if (!uniqueComputer.Contains(pair.Computer)) continue;
            if (!pair.Confirmed)
            {
                if (possibleEchoes is not null) possibleEchoes[pair.Microphone] = pair.Computer;
                continue;
            }
            result.Add(pair.Microphone, pair.Computer);
            if (pair.Weak) verifiedWeakMicrophoneIds?.Add(pair.Microphone);
        }
        return result;
    }

    private static bool ReliableTiming(Utterance line, Chunk chunk) => line.ChunkId == chunk.Id && line.RecordingId == chunk.RecordingId
        && line.TimingWarning is null
        && line.LocalStartMs is { } s && line.LocalEndMs is { } e && s >= 0 && e <= chunk.DurationMs && e - s >= MinimumTurnMs;

    private static bool Synchronized(Utterance left, Utterance right)
    {
        var leftStart = left.LocalStartMs!.Value;
        var leftEnd = left.LocalEndMs!.Value;
        var rightStart = right.LocalStartMs!.Value;
        var rightEnd = right.LocalEndMs!.Value;
        var overlap = Math.Min(leftEnd, rightEnd) - Math.Max(leftStart, rightStart);
        return Math.Abs(leftStart - rightStart) <= MaximumLagMs && Math.Abs(leftEnd - rightEnd) <= MaximumLagMs
            && overlap >= 0.7 * Math.Max(leftEnd - leftStart, rightEnd - rightStart);
    }

    private static string Normalize(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var rune in text.Normalize(NormalizationForm.FormKC).EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune)) result.Append(Rune.ToUpperInvariant(rune));
        return result.ToString();
    }

    internal static short[]? ReadVerifiedSamples(Chunk chunk)
    {
        try
        {
            var bytes = File.ReadAllBytes(chunk.WavPath);
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), chunk.Sha256, StringComparison.OrdinalIgnoreCase))
                return null;
            using var source = new MemoryStream(bytes, writable: false);
            var header = WavePcm.ReadHeader(source);
            if (header is not { Channels: 1, SampleRate: 16_000 } || header.SampleCount != chunk.SampleCount) return null;
            var samples = new short[checked((int)header.SampleCount)];
            Buffer.BlockCopy(bytes, checked((int)header.DataOffset), samples, 0, checked(samples.Length * sizeof(short)));
            return samples;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    private static int? LegacyDelay(short[] microphone, short[] computer, Utterance left, Utterance right,
        CancellationToken ct)
    {
        const int samplesPerMs = 16;
        const int windowSamples = 120 * samplesPerMs;
        var expectedLag = (int)(right.LocalStartMs!.Value - left.LocalStartMs!.Value);
        var lower = Math.Max(-MaximumLagMs, expectedLag - TimestampToleranceMs) * samplesPerMs;
        var upper = Math.Min(MaximumLagMs, expectedLag + TimestampToleranceMs) * samplesPerMs;
        var start = (int)left.LocalStartMs.Value * samplesPerMs;
        var duration = (int)(left.LocalEndMs!.Value - left.LocalStartMs.Value) * samplesPerMs;
        int? anchor = null;
        foreach (var fraction in new[] { 0.2, 0.5, 0.8 })
        {
            var windowStart = start + (int)(duration * fraction) - windowSamples / 2;
            var minimumLag = Math.Max(lower, 2 - windowStart);
            var maximumLag = Math.Min(upper, computer.Length - windowStart - windowSamples);
            var best = BestDelay(microphone, computer, windowStart, windowSamples, minimumLag, maximumLag, ct);
            if (best is null || anchor is { } earlier && Math.Abs(earlier - best.Value) > 8) return null;
            anchor = best;
        }
        return anchor;
    }

    private static int? BestDelay(short[] first, short[] second, int start, int count, int lower, int upper,
        CancellationToken ct)
    {
        if (lower > upper || start < 2 || start + count > first.Length) return null;
        var scores = new double[upper - lower + 1];
        var best = -1;
        var bestScore = 0.0;
        for (var index = 0; index < scores.Length; index++)
        {
            if (index % 128 == 0) ct.ThrowIfCancellationRequested();
            var delay = lower + index;
            long energyFirst = 0, energySecond = 0, covariance = 0;
            for (var sample = start; sample < start + count; sample += 4)
            {
                var a = first[sample] - first[sample - 2];
                var b = second[sample + delay] - second[sample + delay - 2];
                energyFirst += (long)a * a;
                energySecond += (long)b * b;
                covariance += (long)a * b;
            }
            if (energyFirst < 36L * count / 4 || energySecond < 36L * count / 4) continue;
            var score = Math.Abs(covariance) / Math.Sqrt((double)energyFirst * energySecond);
            scores[index] = score;
            if (score <= bestScore) continue;
            best = index;
            bestScore = score;
        }
        if (bestScore < 0.96) return null;
        // A periodic tone admits many equivalent offsets. Require a distinct lag peak.
        for (var index = 0; index < scores.Length; index++)
            if (Math.Abs(index - best) > 32 && scores[index] > bestScore - 0.05) return null;
        return lower + best;
    }
}
