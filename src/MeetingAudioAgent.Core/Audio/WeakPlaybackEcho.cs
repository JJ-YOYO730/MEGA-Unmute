namespace MeetingAudioAgent.Core.Audio;

// Acoustic evidence only: none of these thresholds silence audio or classify a person.
internal static class WeakPlaybackEcho
{
    private const int SamplesPerMs = 16;
    private const int FrameLength = 40 * SamplesPerMs;
    private const int DelayTolerance = 2 * SamplesPerMs;
    private const double MinimumWeakEnergyRatio = 40; // ~16 dB playback-to-microphone before testing the waveform.
    // A sustained second source must not become its own acceptable residual baseline.
    private const double MaximumResidualFraction = 0.04;
    private const double QuantizationPower = 4; // PCM16 units, used only inside an otherwise verified copy.

    internal static int? FindDelay(short[] mic, short[] pc, int start, int end, int remoteStart, int remoteEnd,
        CancellationToken ct)
    {
        var micPower = CenteredPower(mic, start, end - start);
        if (micPower < 36 || CenteredPower(pc, start, end - start) < MinimumWeakEnergyRatio * micPower) return null;

        // Choose a voiced anchor in each part, looking for the same distinct physical delay
        // across the turn. A partial match is a review hint; only full residual checks permit folding.
        var parts = end - start >= 1800 * SamplesPerMs ? 5 : 3;
        var length = Math.Min(240 * SamplesPerMs, (end - start) / parts - 1);
        var lags = new List<int>(parts);
        for (var part = 0; part < parts; part++)
        {
            var from = start + (end - start) * part / parts;
            var until = start + (end - start) * (part + 1) / parts;
            var loudest = from;
            double peakPower = 0;
            for (var i = from; i + length <= until; i += length / 2)
            {
                var power = CenteredPower(mic, i, length);
                if (power <= peakPower) continue;
                peakPower = power;
                loudest = i;
            }
            if (peakPower < 36) continue;
            var lag = DistinctDelay(mic, pc, loudest, length, ct);
            if (lag is { } value) lags.Add(value);
        }
        lags.Sort();
        // Count distinct anchors only. Ambiguous or periodic windows never cast a vote.
        if (lags.Count < 3) return null;
        var delay = lags[lags.Count / 2];
        if (lags.Count(lag => Math.Abs(lag - delay) <= DelayTolerance) < 3) return null;
        // ASR boundaries are approximate, but a delayed copy cannot justify discarding a separate mic-only tail.
        if (start + delay < remoteStart - 160 * SamplesPerMs || end + delay > remoteEnd + 160 * SamplesPerMs) return null;
        return delay;
    }

    private static int? DistinctDelay(short[] mic, short[] pc, int start, int length, CancellationToken ct)
    {
        var lower = Math.Max(-160 * SamplesPerMs, -start);
        var upper = Math.Min(8 * SamplesPerMs, pc.Length - start - length);
        if (lower > upper) return null;
        var scores = new double[upper - lower + 1];
        var best = 0;
        for (var i = 0; i < scores.Length; i++)
        {
            if ((i & 127) == 0) ct.ThrowIfCancellationRequested();
            var frame = Compare(mic, pc, start, length, lower + i, stride: 6);
            if (frame.PcPower < MinimumWeakEnergyRatio * frame.MicPower) continue;
            scores[i] = frame.CorrelationSquared;
            if (scores[i] > scores[best]) best = i;
        }
        if (scores[best] < 0.09) return null;
        var competingPeak = Math.Pow(Math.Sqrt(scores[best]) - 0.05, 2);
        for (var i = 0; i < scores.Length; i++)
            if (Math.Abs(i - best) > DelayTolerance && scores[i] > competingPeak) return null;
        return lower + best;
    }

    internal static bool ExplainsWholeTurn(short[] mic, short[] pc, int start, int end, int delay, CancellationToken ct)
    {
        // Evaluate consecutive frames INCLUDING both ends. Three excellent matches alone do not rule out a local reply.
        var fractions = new List<double>();
        for (var i = start; i < end; i += FrameLength)
        {
            ct.ThrowIfCancellationRequested();
            var count = Math.Min(end - i, FrameLength);
            // Avoid a tiny final frame with too few samples to distinguish two voices.
            var frameStart = count < FrameLength ? Math.Max(start, end - FrameLength) : i;
            count = Math.Min(FrameLength, end - frameStart);
            if (CenteredPower(mic, frameStart, count) <= QuantizationPower) continue;
            var lower = Math.Max(delay - DelayTolerance, -frameStart);
            var upper = Math.Min(delay + DelayTolerance, pc.Length - frameStart - count);
            var best = default(Frame);
            var bestLag = lower;
            for (var lag = lower; lag <= upper; lag++)
            {
                var frame = Compare(mic, pc, frameStart, count, lag, stride: 2);
                if (frame.CorrelationSquared <= best.CorrelationSquared) continue;
                best = frame;
                bestLag = lag;
            }
            if (lower > upper) return false;
            best = Compare(mic, pc, frameStart, count, bestLag, stride: 1);
            if (best.PcPower <= QuantizationPower) return false;
            // Power remaining after projecting the mic waveform onto the time-aligned reference.
            var residual = best.MicPower * (1 - best.CorrelationSquared);
            var fraction = Math.Max(0, residual - QuantizationPower) / best.MicPower;
            if (fraction > MaximumResidualFraction) return false;
            fractions.Add(fraction);
        }

        return ResidualsStaySmall(fractions);
    }

    private static bool ResidualsStaySmall(List<double> fractions)
    {
        if (fractions.Count < 6) return false;
        fractions.Sort();
        // A clean digital copy has almost no residual. A brief new sound must not inherit a
        // large allowance just because it sits in a long, otherwise near-perfect match.
        var limit = Math.Clamp(4 * fractions[fractions.Count / 2], 0.015, MaximumResidualFraction);
        return fractions[^1] <= limit;
    }

    // A headphone changes the frequency response. Learn a short linear playback-to-mic filter
    // on alternating frames, and predict each frame EXCLUSIVELY from the other frames' fit.
    // This path never fits a filter or local gain on the frame being checked.
    internal static bool ExplainsFilteredTurn(short[] mic, short[] pc, int start, int end, int delay, CancellationToken ct)
    {
        const int taps = 25;
        var filters = new[] { new double[taps], new double[taps] };
        var energyFloor = taps * Math.Max(1, CenteredPower(pc, start, end - start) * 0.05);
        var step = Math.Max(1, (end - start) / 5000);
        for (var pass = 0; pass < 3; pass++)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = start + pass; i < end; i += step)
            {
                var x = i + delay - taps / 2;
                if (x < 0 || x + taps > pc.Length) continue;
                var filter = filters[(i - start) / FrameLength % 2];
                double energy = 0, predicted = 0;
                for (var k = 0; k < taps; k++)
                {
                    double sample = pc[x + k];
                    energy += sample * sample;
                    predicted += filter[k] * sample;
                }
                if (energy < energyFloor) continue;
                var correction = 0.25 * (mic[i] - predicted) / (energy + energyFloor);
                for (var k = 0; k < taps; k++) filter[k] += correction * pc[x + k];
            }
        }

        var fractions = new List<double>();
        for (var i = start; i < end; i += FrameLength)
        {
            ct.ThrowIfCancellationRequested();
            var until = Math.Min(end, i + FrameLength);
            double observed = 0, residual = 0;
            for (var sample = i; sample < until; sample++)
            {
                var x = sample + delay - taps / 2;
                if (x < 0 || x + taps > pc.Length) return false;
                var filter = filters[1 - (sample - start) / FrameLength % 2];
                double predicted = 0;
                for (var k = 0; k < taps; k++) predicted += filter[k] * pc[x + k];
                observed += (double)mic[sample] * mic[sample];
                var error = mic[sample] - predicted;
                residual += error * error;
            }
            var floor = QuantizationPower * (until - i);
            if (observed <= floor && residual <= floor) continue;
            var fraction = Math.Max(0, residual - floor) / Math.Max(floor, observed);
            if (fraction > MaximumResidualFraction) return false;
            fractions.Add(fraction);
        }
        return ResidualsStaySmall(fractions);
    }

    private static double CenteredPower(short[] data, int start, int length)
    {
        long sum = 0, energy = 0;
        for (var i = start; i < start + length; i++)
        {
            int sample = data[i];
            sum += sample;
            energy += (long)sample * sample;
        }
        var n = length;
        return Math.Max(0, energy / (double)n - Math.Pow((double)sum / n, 2));
    }

    private readonly record struct Frame(double MicPower, double PcPower, double CorrelationSquared);

    private static Frame Compare(short[] mic, short[] pc, int start, int length, int lag, int stride)
    {
        long sumMic = 0, sumPc = 0, energyMic = 0, energyPc = 0, cross = 0;
        for (var i = start; i < start + length; i += stride)
        {
            int a = mic[i], b = pc[i + lag];
            sumMic += a;
            sumPc += b;
            energyMic += (long)a * a;
            energyPc += (long)b * b;
            cross += (long)a * b;
        }
        var n = (length + stride - 1) / stride;
        var aPower = energyMic - (double)sumMic * sumMic / n;
        var bPower = energyPc - (double)sumPc * sumPc / n;
        var covariance = cross - (double)sumMic * sumPc / n;
        var r2 = aPower > 0 && bPower > 0 ? Math.Min(1, covariance * covariance / (aPower * bPower)) : 0;
        return new(aPower / n, bPower / n, r2);
    }
}
