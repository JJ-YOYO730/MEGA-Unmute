namespace MeetingAudioAgent.Core.Domain;

public enum CaptureChannelLayout
{
    Unknown,
    LeftMicrophoneRightComputer
}

public enum AudioChannel
{
    Mixed,
    Microphone,
    Computer
}

public enum AudioNonSpeechKind
{
    NearSilence,
    SteadyBackground
}

public readonly record struct AudioNonSpeechRange(long StartMs, long EndMs, AudioNonSpeechKind Kind);

internal static class AudioNonSpeechRanges
{
    public static IReadOnlyList<AudioNonSpeechRange> Intersect(IReadOnlyList<AudioNonSpeechRange> first,
        IReadOnlyList<AudioNonSpeechRange> second)
    {
        var result = new List<AudioNonSpeechRange>();
        int left = 0, right = 0;
        while (left < first.Count && right < second.Count)
        {
            var a = first[left];
            var b = second[right];
            var start = Math.Max(a.StartMs, b.StartMs);
            var end = Math.Min(a.EndMs, b.EndMs);
            if (end > start)
                result.Add(new(start, end, a.Kind == b.Kind ? a.Kind : AudioNonSpeechKind.SteadyBackground));
            if (a.EndMs <= b.EndMs) left++;
            if (b.EndMs <= a.EndMs) right++;
        }
        return result;
    }

    public static IReadOnlyList<AudioNonSpeechRange> Join(IEnumerable<AudioNonSpeechRange> ranges)
    {
        var joined = new List<AudioNonSpeechRange>();
        foreach (var range in ranges.OrderBy(range => range.StartMs))
        {
            if (joined.Count > 0 && joined[^1].Kind == range.Kind && joined[^1].EndMs >= range.StartMs)
                joined[^1] = joined[^1] with { EndMs = Math.Max(joined[^1].EndMs, range.EndMs) };
            else
                joined.Add(range);
        }
        return joined;
    }
}
