using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core.Audio;

/// <summary>Marks long, verified quiet intervals on a lane's original sample clock.</summary>
internal sealed class AudioNonSpeechAnalyzer(bool collectDingTalkQuiet = false)
{
    private const int SampleRate = 16_000;
    private const int FrameSamples = SampleRate / 5;
    private const int GuardSamples = SampleRate * 3 / 4;

    private readonly List<AudioNonSpeechRange> ranges = [];
    private long position;
    private long runStart;
    private NoiseSignature? run;
    private long? shortQuietStart;
    private List<AudioNonSpeechRange>? shortQuietRanges;

    internal IReadOnlyList<AudioNonSpeechRange> DingTalkQuietRanges => shortQuietRanges ?? [];

    internal void Observe(ReadOnlySpan<short> samples)
    {
        // Each input block is a whole number of seconds, except the last one.
        for (var offset = 0; offset < samples.Length; offset += FrameSamples)
        {
            var frame = samples.Slice(offset, Math.Min(FrameSamples, samples.Length - offset));
            var next = Classify(frame);
            if (collectDingTalkQuiet)
            {
                if (next?.Kind == AudioNonSpeechKind.NearSilence)
                    shortQuietStart ??= position;
                else
                    FinishShortQuiet(endOfAudio: false);
            }
            if (run is { } previous && (next is null || !previous.SameBackground(next.Value)))
                FinishRun(endOfAudio: false);
            if (run is null && next is { } signature)
            {
                run = signature;
                runStart = position;
            }
            position += frame.Length;
        }
    }

    internal IReadOnlyList<AudioNonSpeechRange> Finish()
    {
        FinishRun(endOfAudio: true);
        FinishShortQuiet(endOfAudio: true);
        return ranges;
    }

    private void FinishShortQuiet(bool endOfAudio)
    {
        if (shortQuietStart is not { } begin) return;
        shortQuietStart = null;
        const int guard = SampleRate / 20;
        if (position - begin < 2 * FrameSamples) return;
        var start = begin == 0 ? 0 : begin + guard;
        var end = endOfAudio ? position : position - guard;
        (shortQuietRanges ??= []).Add(new((start * 1000 + SampleRate - 1) / SampleRate, end * 1000 / SampleRate,
            AudioNonSpeechKind.NearSilence));
    }

    private void FinishRun(bool endOfAudio)
    {
        if (run is not { } signature) return;
        run = null;
        if (position - runStart < SampleRate * (signature.Kind == AudioNonSpeechKind.NearSilence ? 8 : 10))
            return;

        // Preserve the sound immediately before and after all transitions.
        var start = runStart == 0 ? 0 : runStart + GuardSamples;
        var end = endOfAudio ? position : position - GuardSamples;
        ranges.Add(new((start * 1000 + SampleRate - 1) / SampleRate, end * 1000 / SampleRate, signature.Kind));
    }

    private static NoiseSignature? Classify(ReadOnlySpan<short> frame)
    {
        var minimum = 0;
        var maximum = 0;
        long sum = 0, squares = 0;
        foreach (int sample in frame)
        {
            minimum = Math.Min(minimum, sample);
            maximum = Math.Max(maximum, sample);
            sum += sample;
            squares += sample * sample;
        }

        // Only near the PCM noise floor. An RMS gate by itself would remove quiet voices.
        if (minimum >= -8 && maximum <= 8) return new(AudioNonSpeechKind.NearSilence);
        if (frame.Length < FrameSamples / 2 || maximum - minimum > 2400) return null;

        var mean = (double)sum / frame.Length;
        var rms = Math.Sqrt(Math.Max(0, (double)squares / frame.Length - mean * mean));
        if (rms < 6 || Math.Max(maximum - mean, mean - minimum) > rms * 2.5) return null;

        // Detect a quiet, repeating background waveform (for example, motor or mains hum).
        // Require stable periods and test the residual at every sample, including brief changes.
        double firstCrossing = 0, lastCrossing = 0, minPeriod = double.MaxValue, maxPeriod = 0;
        var crossings = 0;
        for (var index = 1; index < frame.Length; index++)
        {
            if (frame[index - 1] >= mean || frame[index] < mean) continue;
            var crossing = index - 1 + (mean - frame[index - 1]) / (frame[index] - frame[index - 1]);
            if (crossings++ == 0) firstCrossing = crossing;
            else
            {
                minPeriod = Math.Min(minPeriod, crossing - lastCrossing);
                maxPeriod = Math.Max(maxPeriod, crossing - lastCrossing);
            }
            lastCrossing = crossing;
        }

        if (crossings < 4 || minPeriod < 24 || maxPeriod > 460 || maxPeriod - minPeriod > minPeriod * 0.035)
            return null;
        var period = (lastCrossing - firstCrossing) / (crossings - 1);
        var delay = (int)Math.Ceiling(period);
        var fraction = delay - period;
        var residualPeak = Math.Max(8, rms * 0.08);
        double residualSquares = 0;
        for (var index = delay; index < frame.Length; index++)
        {
            var previous = frame[index - delay];
            var expected = previous + fraction * (frame[index - delay + 1] - previous);
            var residual = frame[index] - expected;
            if (Math.Abs(residual) > residualPeak) return null;
            residualSquares += residual * residual;
        }
        if (Math.Sqrt(residualSquares / (frame.Length - delay)) > Math.Max(2, rms * 0.025))
            return null;
        return new(AudioNonSpeechKind.SteadyBackground, period, rms);
    }

    private readonly record struct NoiseSignature(AudioNonSpeechKind Kind, double Period = 0, double Rms = 0)
    {
        internal bool SameBackground(NoiseSignature other) => Kind == other.Kind
            && (Kind == AudioNonSpeechKind.NearSilence
                || Math.Abs(other.Period - Period) <= Period * 0.012 && Math.Abs(other.Rms - Rms) <= Rms * 0.12);
    }
}
