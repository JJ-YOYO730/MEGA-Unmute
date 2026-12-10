using MeetingAudioAgent.Core.Contracts;

namespace MeetingAudioAgent.Voice;

internal static class MeetingVoiceClusters
{
    private const float ClearSeedThreshold = .72f;
    private const float PairFloor = .50f;
    private const float SingletonThreshold = .62f;
    private const float SingletonMargin = .08f;
    internal const float ShortThreshold = .80f;
    internal const float ShortMargin = .12f;
    private readonly record struct Link(float Average, float Minimum);

    // Caller supplies a stable scope order. Each merge updates one row of average links, while
    // the minimum carries both the pair floor and any hard conflict through subsequent merges.
    internal static List<int>[] Build(VoiceScopeEmbedding[] scopes, float[]?[] vectors, CancellationToken ct)
    {
        var groups = Enumerable.Range(0, scopes.Length).Select(index => new List<int> { index }).ToArray();
        var full = Enumerable.Range(0, scopes.Length)
            .Where(index => scopes[index].CanCluster && !scopes[index].ClusteringOnly && vectors[index] is not null).ToArray();
        var verifiedAnchors = new Guid?[scopes.Length];
        foreach (var index in full)
            if (scopes[index].IsConfirmedMeetingAnchor) verifiedAnchors[index] = scopes[index].ConfirmedPersonId;
        var links = new Link[scopes.Length][];
        var queue = new PriorityQueue<(int Left, int Right), (float Score, int Left, int Right)>();
        for (var r = 0; r < full.Length; r++)
        {
            ct.ThrowIfCancellationRequested();
            var right = full[r];
            links[right] = new Link[right];
            for (var l = 0; l < r; l++)
            {
                var left = full[l];
                var score = Similarity(left, right);
                SetLink(left, right, new(score, score));
            }
        }

        while (queue.TryDequeue(out var pair, out var priority))
        {
            ct.ThrowIfCancellationRequested();
            var (left, right) = pair;
            var link = links[right][left];
            if (groups[left].Count == 0 || groups[right].Count == 0 || link.Average != -priority.Score || link.Minimum < PairFloor) continue;
            if (link.Average < ClearSeedThreshold &&
                (AmbiguousSingleton(left, right, link.Average) || AmbiguousSingleton(right, left, link.Average))) continue;
            int leftCount = groups[left].Count, rightCount = groups[right].Count;
            groups[left].AddRange(groups[right]);
            groups[right].Clear();
            verifiedAnchors[left] ??= verifiedAnchors[right];
            foreach (var other in full)
            {
                if (other == left || groups[other].Count == 0) continue;
                var a = links[Math.Max(left, other)][Math.Min(left, other)];
                var b = links[Math.Max(right, other)][Math.Min(right, other)];
                var average = (a.Average * leftCount + b.Average * rightCount) / (leftCount + rightCount);
                SetLink(Math.Min(left, other), Math.Max(left, other), new(average, Math.Min(a.Minimum, b.Minimum)));
            }
        }

        // Freeze the seed centers before proposing attachments. An absorbed turn cannot anchor
        // another turn, and a short turn can never contribute its voice to a center.
        var seeds = full.Where(index => groups[index].Count >= 2 || groups[index].Count == 1 && scopes[index].IsConfirmedMeetingAnchor
            && scopes[index].ConfirmedPersonId.HasValue).ToDictionary(index => index,
                index => VoiceMatcher.Centroid(groups[index].Select(member => vectors[member]!).ToArray()));
        var proposals = new List<(int Scope, int Seed, float Score)>();
        var candidates = new List<(int Seed, float Score)>();
        for (var index = 0; index < scopes.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            if (groups[index].Count != 1 || seeds.ContainsKey(index) || !scopes[index].CanCluster || vectors[index] is not { } vector) continue;
            var floor = scopes[index].ClusteringOnly ? VoiceMatcher.MeetingClusterThreshold : PairFloor;
            candidates.Clear();
            int best = -1;
            float first = float.NegativeInfinity;
            foreach (var (seed, center) in seeds)
            {
                if (vector.Length != center.Length || groups[seed].Any(member => Similarity(index, member) < floor)) continue;
                var score = VoiceMatcher.Cosine(vector, center);
                candidates.Add((seed, score));
                if (score > first) { first = score; best = seed; }
            }
            var threshold = scopes[index].ClusteringOnly ? ShortThreshold : SingletonThreshold;
            if (best < 0 || first < threshold) continue;
            var margin = scopes[index].ClusteringOnly ? ShortMargin : SingletonMargin;
            var second = candidates.Where(candidate => candidate.Seed != best && !SharesVerifiedAnchor(best, candidate.Seed))
                .Select(candidate => candidate.Score).DefaultIfEmpty(float.NegativeInfinity).Max();
            if (first - second >= margin) proposals.Add((index, best, first));
        }
        foreach (var (index, seed, _) in proposals.OrderByDescending(item => item.Score).ThenBy(item => item.Scope))
        {
            ct.ThrowIfCancellationRequested();
            // Several independent proposals may come from the same chunk or disagree in identity.
            if (groups[seed].Any(member => Similarity(index, member) < PairFloor)) continue;
            groups[seed].Add(index);
            groups[index].Clear();
        }
        return groups;

        float Similarity(int left, int right)
        {
            if (!Compatible(scopes[left], scopes[right]) || vectors[left] is not { } a || vectors[right] is not { } b || a.Length != b.Length)
                return float.NegativeInfinity;
            return VoiceMatcher.Cosine(a, b);
        }

        bool AmbiguousSingleton(int index, int partner, float score)
        {
            if (groups[index].Count != 1) return false;
            foreach (var other in full)
            {
                if (other == index || other == partner || groups[other].Count == 0 || SharesVerifiedAnchor(partner, other)) continue;
                var alternative = links[Math.Max(index, other)][Math.Min(index, other)];
                if (alternative.Minimum >= PairFloor && score - alternative.Average < SingletonMargin) return true;
            }
            return false;
        }

        // Two clusters with independent manual confirmation for the same person do not compete for identity.
        bool SharesVerifiedAnchor(int left, int right) => verifiedAnchors[left] is { } person && verifiedAnchors[right] == person;

        void SetLink(int left, int right, Link link)
        {
            links[right][left] = link;
            if (link.Average >= VoiceMatcher.MeetingClusterThreshold && link.Minimum >= PairFloor)
                queue.Enqueue((left, right), (-link.Average, left, right));
        }
    }

    internal static bool Compatible(VoiceScopeEmbedding a, VoiceScopeEmbedding b) => a.CanCluster && b.CanCluster
        && a.ChunkId != b.ChunkId && !(a.ConfirmedPersonId is { } first && b.ConfirmedPersonId is { } second && first != second);
}
