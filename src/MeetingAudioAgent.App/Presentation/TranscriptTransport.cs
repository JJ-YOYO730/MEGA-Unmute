using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Presentation;

/// <summary>Playable ranges on the original, uncompressed meeting clock. All end points are exclusive.</summary>
internal sealed class TranscriptTransport
{
    internal sealed record Clip(TranscriptPlaybackTrack Track, long StartMs, long? EndMs);

    public IReadOnlyList<Clip> Clips { get; }
    public long? EndMs { get; }
    private readonly bool fullTimeline;

    public TranscriptTransport(IReadOnlyList<TranscriptPlaybackTrack> tracks, IReadOnlyList<AudioSkipRange>? excluded,
        IReadOnlyList<AudioSkipRange>? included, long? endMs = null)
    {
        // null means "all". An empty selection must never fall back to playing everybody.
        fullTimeline = included is null;
        var keep = Subtract(included is null ? [new(0, long.MaxValue)] : Merge(included), Merge(excluded ?? []));
        var sources = tracks.Where(t => t.DurationMs is null or > 0).OrderBy(t => t.TimelineOffsetMs).ToArray();
        var clips = new List<Clip>();
        var first = 0;
        for (var n = 0; n < sources.Length; n++)
        {
            var track = sources[n];
            var start = track.TimelineOffsetMs;
            var end = track.DurationMs is { } duration ? checked(start + duration) : long.MaxValue;
            // A merged recording may have a gap between tracks. Never extend audio over
            // that gap, or replay the same timestamp twice at a rounded chunk boundary.
            if (n + 1 < sources.Length) end = Math.Min(end, sources[n + 1].TimelineOffsetMs);
            end = Math.Min(end, endMs ?? long.MaxValue);
            if (end <= start) continue;
            EndMs = end == long.MaxValue ? null : end;
            while (first < keep.Count && keep[first].EndMs <= start) first++;
            for (var j = first; j < keep.Count && keep[j].StartMs < end; j++)
            {
                var stop = Math.Min(keep[j].EndMs, end);
                clips.Add(new(track, Math.Max(start, keep[j].StartMs), stop == long.MaxValue ? null : stop));
            }
        }
        Clips = clips;
    }

    public (int Index, long Position) Locate(long requested)
    {
        var lo = 0;
        var hi = Clips.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (Clips[mid].EndMs is { } end && end <= requested) lo = mid + 1;
            else hi = mid;
        }
        if (lo == Clips.Count)
        {
            if (lo == 0) return (-1, 0);
            // At the far right of a full recording, do not jump back to the beginning.
            // A speaker-only queue instead snaps to its last utterance in the empty tail.
            var last = Clips[^1];
            return (lo - 1, fullTimeline && last.EndMs is { } end ? end - 1 : last.StartMs);
        }
        return (lo, Math.Max(requested, Clips[lo].StartMs));
    }

    // Capture mixing produces a new file starting at media time zero. Decode just the
    // requested excerpt for a short preview, but share one file across a speaker queue.
    public TranscriptPlaybackTrack MediaFor(int index)
    {
        var track = Clips[index].Track;
        if (!track.CenterCaptureChannels) return track;
        int first = index, last = index;
        while (first > 0 && Clips[first - 1].Track == track) first--;
        while (last + 1 < Clips.Count && Clips[last + 1].Track == track) last++;
        var start = Clips[first].StartMs;
        return track with
        {
            TimelineOffsetMs = start,
            MediaOffsetMs = track.MediaOffsetMs + (start - track.TimelineOffsetMs),
            DurationMs = Clips[last].EndMs - start
        };
    }

    private static List<AudioSkipRange> Merge(IEnumerable<AudioSkipRange> source)
    {
        var result = new List<AudioSkipRange>();
        foreach (var range in source.Where(r => r.EndMs > r.StartMs).OrderBy(r => r.StartMs))
        {
            if (result.Count == 0 || range.StartMs > result[^1].EndMs) result.Add(range);
            else if (range.EndMs > result[^1].EndMs) result[^1] = new(result[^1].StartMs, range.EndMs);
        }
        return result;
    }

    private static List<AudioSkipRange> Subtract(List<AudioSkipRange> keep, List<AudioSkipRange> skip)
    {
        if (skip.Count == 0) return keep;
        var result = new List<AudioSkipRange>();
        var j = 0;
        foreach (var range in keep)
        {
            var start = range.StartMs;
            while (j < skip.Count && skip[j].StartMs < range.EndMs)
            {
                if (skip[j].StartMs > start) result.Add(new(start, skip[j].StartMs));
                start = Math.Max(start, skip[j].EndMs);
                if (start >= range.EndMs) break;
                j++;
            }
            if (start < range.EndMs) result.Add(new(start, range.EndMs));
        }
        return result;
    }
}
