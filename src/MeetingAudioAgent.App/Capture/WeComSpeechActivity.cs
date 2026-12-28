using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Capture;

// All page providers exclude known mismatches. Only WeCom also needs the 20 ms
// peak bins. The recorder reads these after the writer has drained the last packets.
internal sealed class WeComSpeechActivity(bool trackLevels = true)
{
    private readonly List<byte> _bins = [];
    private readonly List<(long From, long Until)> _wrongOutput = [];
    private const int Peak = 79; // 0.24% of signed 16-bit full scale
    private const int BinFrames = CaptureTimeline.SampleRate / 50;
    private const int MaxBins = 24 * 3600 * 50;

    internal void Record(long firstFrame, int frameCount, int mic, int computer)
    {
        if (!trackLevels || frameCount <= 0 || firstFrame < 0) return;
        var index = (firstFrame + frameCount - 1) / BinFrames;
        if (index >= MaxBins) return;
        while (_bins.Count <= index) _bins.Add(0);
        _bins[(int)index] |= (byte)((mic >= Peak ? 1 : 0) | (computer >= Peak ? 2 : 0));
    }

    internal void ExcludeOutput(long firstFrame, long endFrame)
    {
        if (firstFrame < 0 || endFrame <= firstFrame) return;
        // Cover the complete 20 ms bins so a peak in a partial block cannot verify a name.
        var from = firstFrame / BinFrames * 20;
        var until = ((endFrame - 1) / BinFrames + 1) * 20;
        var index = _wrongOutput.Count;
        while (index > 0 && _wrongOutput[index - 1].From > until) index--;
        while (index > 0 && _wrongOutput[index - 1].Until >= from)
        {
            var last = _wrongOutput[index - 1];
            if (last.From <= from && last.Until >= until) return;
            from = Math.Min(last.From, from);
            until = Math.Max(last.Until, until);
            _wrongOutput.RemoveAt(--index);
        }
        _wrongOutput.Insert(index, (from, until));
    }

    private IReadOnlyList<DingTalkSpeakerSample> ExcludeMismatches(IReadOnlyList<DingTalkSpeakerSample> samples)
    {
        if (_wrongOutput.Count == 0) return samples;
        var result = new List<DingTalkSpeakerSample>(samples.Count);
        var i = 0;
        foreach (var (from, until) in _wrongOutput)
        {
            while (i < samples.Count && samples[i].AtMs < from) result.Add(samples[i++]);
            // Keep the exact excluded interval, even past the last poll. Audio may
            // still be present from the wrong device. No name or lane survives here.
            var provider = samples.Count == 0 ? default : samples[Math.Min(i, samples.Count - 1)].Provider;
            result.Add(new(from, false, null) { Provider = provider, WrongOutputUntilMs = until });
            while (i < samples.Count && samples[i].AtMs < until)
            {
                var sample = samples[i++];
                if (sample.AtMs > from) result.Add(new(sample.AtMs, false, null) { Provider = sample.Provider });
            }
            // Keep both unreadable boundaries for readers that predate interval markers.
            if (i < samples.Count && result[^1].AtMs < until - 1)
                result.Add(new(until - 1, false, null) { Provider = provider });
        }
        while (i < samples.Count) result.Add(samples[i++]);
        return result;
    }

    internal IReadOnlyList<DingTalkSpeakerSample>? Filter(IReadOnlyList<DingTalkSpeakerSample>? samples)
    {
        if (samples is not { Count: > 0 } && _wrongOutput.Count == 0) return samples;
        samples = ExcludeMismatches(samples ?? []);
        if (!trackLevels) return DingTalkSpeakerAlignment.KeepNamesOrMismatches(samples);
        var result = samples.ToArray();
        string? lastVerified = null;
        var self = new HashSet<string>(StringComparer.Ordinal);
        long blankStart = -1;
        for (int i = 0; i < samples.Count;)
        {
            var start = samples[i];
            if (start.Provider != MeetingPageProvider.WeCom || !start.Available || start.Name is not { } name)
            {
                if (start is { Available: true, Provider: MeetingPageProvider.WeCom, Name: null })
                {
                    if (blankStart < 0 || i == 0 || start.AtMs - samples[i - 1].AtMs > 950) blankStart = start.AtMs;
                    if (start.AtMs - blankStart >= 250) lastVerified = null;
                }
                else blankStart = -1;
                i++;
                continue;
            }
            blankStart = -1;
            var end = i + 1;
            bool own = start.LaneHint == AudioChannel.Microphone;
            bool remote = start.LaneHint == AudioChannel.Computer;
            while (end < samples.Count && samples[end] is { Available: true, Provider: MeetingPageProvider.WeCom } next
                && next.Name == name && next.AtMs - samples[end - 1].AtMs <= 950)
            {
                own |= next.LaneHint == AudioChannel.Microphone;
                remote |= next.LaneHint == AudioChannel.Computer;
                end++;
            }
            if (own) self.Add(name);
            // Core already discards a name visible on entry, after a gap or on a window switch.
            // Retain it as the baseline so the next genuine switch can still be observed.
            var baseline = i == 0 || !samples[i - 1].Available || start.AtMs - samples[i - 1].AtMs > 950;
            if (DingTalkSpeakerAlignment.IsWeComShareText(name) || own && remote || !own && self.Contains(name))
                Reject(i, end);
            else if (baseline)
                lastVerified ??= name;
            else if (name == lastVerified || end - i < 2 ||
                !HasActivity(start.AtMs, Math.Min(samples[end - 1].AtMs, start.AtMs + 1650), own))
                Reject(i, end);
            else
            {
                lastVerified = name;
                var lane = own ? AudioChannel.Microphone : AudioChannel.Computer;
                for (var j = i; j < end; j++) result[j] = result[j] with { LaneHint = lane };
            }
            i = end;
        }
        return DingTalkSpeakerAlignment.KeepNamesOrMismatches(result);

        void Reject(int from, int to)
        {
            for (int i = from; i < to; i++)
                result[i] = new(samples[i].AtMs, false, null) { Provider = MeetingPageProvider.WeCom };
        }
    }

    private bool HasActivity(long start, long end, bool own)
    {
        var mask = own ? 1 : 2;
        var first = -1L;
        for (var bin = (start + 19) / 20; bin < Math.Min(_bins.Count, end / 20); bin++)
        {
            if ((_bins[(int)bin] & mask) == 0) continue;
            if (first < 0) first = bin;
            else if (bin - first >= 5) return true;
        }
        return false;
    }
}
