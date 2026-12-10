namespace MeetingAudioAgent.Core.Meetings;

/// <summary>How much of each minute was spoken, for the thin "temperature" strip above a transcript. Local, no model.</summary>
public static class MeetingHeat
{
    /// <summary>
    /// Fraction (0–1) of each whole minute covered by speech. Overlapping speakers count once.
    /// The result spans <paramref name="totalMs"/> or the last sentence, whichever is longer.
    /// </summary>
    public static double[] PerMinute(IEnumerable<(long StartMs, long EndMs)> spans, long totalMs = 0)
    {
        var merged = new List<(long Start, long End)>();
        foreach (var (start, end) in spans.Where(span => span.EndMs > span.StartMs).OrderBy(span => span.StartMs))
        {
            var from = Math.Max(0, start);
            if (merged.Count > 0 && from <= merged[^1].End) merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end));
            else merged.Add((from, end));
        }
        var length = Math.Max(totalMs, merged.Count == 0 ? 0 : merged[^1].End);
        var minutes = (int)Math.Ceiling(length / 60_000d);
        var spoken = new double[minutes];
        foreach (var (start, end) in merged)
        {
            for (var minute = (int)(start / 60_000); minute < minutes && minute * 60_000L < end; minute++)
            {
                var overlap = Math.Min(end, (minute + 1) * 60_000L) - Math.Max(start, minute * 60_000L);
                if (overlap > 0) spoken[minute] += overlap;
            }
        }
        return spoken.Select(ms => Math.Clamp(ms / 60_000d, 0, 1)).ToArray();
    }
}
