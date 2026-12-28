namespace MeetingAudioAgent.Core.Assistant;

public sealed partial class FollowUpService
{
    // Weight is a retention budget, not a measurement of the managed heap. Bound the
    // number of small entries and the estimated size of transcripts and generated text.
    internal const int CacheMeetingLimit = 96;
    internal const long CacheWeightLimit = 16L * 1024 * 1024;
    private sealed record CachedSource(string Key, FollowUpMeetingEvidence Evidence, long Weight, LinkedListNode<Guid> Node);
    private readonly Dictionary<Guid, CachedSource> sourceCache = [];
    private readonly LinkedList<Guid> recentSources = [];
    private readonly object sourceCacheGate = new();
    private long cachedWeight;

    internal (int Count, long Weight) EvidenceCacheUsage
    {
        get { lock (sourceCacheGate) return (sourceCache.Count, cachedWeight); }
    }

    private FollowUpMeetingEvidence? CachedEvidence(Guid id, string key)
    {
        lock (sourceCacheGate)
        {
            if (!sourceCache.TryGetValue(id, out var item) || item.Key != key) return null;
            recentSources.Remove(item.Node);
            recentSources.AddFirst(item.Node);
            return item.Evidence;
        }
    }

    private void CacheEvidence(Guid id, string key, FollowUpMeetingEvidence evidence, long revision)
    {
        var weight = 2048L;
        foreach (var line in evidence.Source.Lines)
        {
            var original = evidence.Original(line);
            weight += 512L + 2L * line.Text.Length + (original == line.Text ? 0 : 2L * original.Length);
            if (weight > CacheWeightLimit) return;
        }
        if (evidence.Version?.Artifact is { } body)
            weight += 2L * (body.DataJson.Length + (long)body.Html.Length + body.PlainText.Length);
        if (weight > CacheWeightLimit) return;
        lock (sourceCacheGate)
        {
            if (revision != sourceCacheRevision) return;
            if (sourceCache.Remove(id, out var old))
            {
                recentSources.Remove(old.Node);
                cachedWeight -= old.Weight;
            }
            while (recentSources.Last is { } tail &&
                   (sourceCache.Count >= CacheMeetingLimit || cachedWeight + weight > CacheWeightLimit))
            {
                cachedWeight -= sourceCache[tail.Value].Weight;
                sourceCache.Remove(tail.Value);
                recentSources.RemoveLast();
            }
            sourceCache[id] = new(key, evidence, weight, recentSources.AddFirst(id));
            cachedWeight += weight;
        }
    }
}
