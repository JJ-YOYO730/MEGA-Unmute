using MeetingAudioAgent.Core.Contracts;

namespace MeetingAudioAgent.Voice;

public sealed record VoiceVector(Guid PersonId, string ModelVersion, string PreprocessingVersion, float[] Embedding)
{
    public Guid SampleId { get; init; }
}

public static class VoiceMatcher
{
    public const float AutomaticThreshold = 0.65f;
    public const float SingleProfileThresholdIncrease = 0.08f;
    public const float AutomaticMargin = 0.10f;
    public const float AdvisoryThreshold = 0.55f;
    public const float AdvisoryMargin = 0.05f;
    public const float MeetingClusterThreshold = 0.65f;

    public static float[] Normalize(IReadOnlyList<float> vector)
    {
        if (vector.Count == 0 || vector.Any(x => !float.IsFinite(x))) throw new ArgumentException("声音向量为空或含非有限数值。");
        double sum = 0;
        foreach (var x in vector) sum += (double)x * x;
        if (sum < 1e-20) throw new ArgumentException("声音向量不能为零。");
        var norm = Math.Sqrt(sum);
        return vector.Select(x => (float)(x / norm)).ToArray();
    }

    public static float[] Centroid(IReadOnlyList<float[]> samples)
    {
        if (samples.Count == 0) throw new ArgumentException("人物没有有效声音样本。");
        var dimensions = samples[0].Length;
        if (samples.Any(x => x.Length != dimensions)) throw new ArgumentException("声音向量维数不一致。");
        var mean = new double[dimensions];
        foreach (var sample in samples)
        {
            var normalized = Normalize(sample);
            for (var i = 0; i < dimensions; i++) mean[i] += normalized[i] / (double)samples.Count;
        }
        return Normalize(mean.Select(x => (float)x).ToArray());
    }

    public static VoiceMatchResult Match(float[] embedding, string modelVersion, string preprocessingVersion,
        IReadOnlyList<VoiceVector> samples, float threshold, float margin, Guid? microphoneSelfPersonId = null)
    {
        if (!float.IsFinite(threshold) || threshold < -1 || threshold > 1 || !float.IsFinite(margin) || margin < 0 || margin > 2)
            throw new ArgumentOutOfRangeException(nameof(threshold),"声音匹配阈值无效。");
        return Rank(Normalize(embedding), ProfileCenters(samples, modelVersion, preprocessingVersion), threshold, margin,
            advisory: false, microphoneSelfPersonId);
    }

    public static IReadOnlyList<VoiceClusterMatch> MatchMeeting(IReadOnlyList<VoiceScopeEmbedding> scopes,
        IReadOnlyList<VoiceVector> samples, string modelVersion, string preprocessingVersion,
        CancellationToken ct = default)
    {
        var vectors = scopes.Select(scope => scope.Embedding is { } vector ? Normalize(vector) : null).ToArray();
        var clusters = Enumerable.Range(0, scopes.Count).Select(index => new List<int> { index }).ToArray();
        var merged = new bool[scopes.Count];
        var links = new float[scopes.Count][];
        var candidates = new PriorityQueue<(int Left, int Right), (float NegativeScore, int Left, int Right)>();
        var comparable = Enumerable.Range(0, scopes.Count).Where(index => scopes[index].CanCluster && vectors[index] is not null).ToArray();
        for (var position = 0; position < comparable.Length; position++)
        {
            ct.ThrowIfCancellationRequested();
            var right = comparable[position];
            links[right] = new float[right];
            for (var prior = 0; prior < position; prior++)
            {
                var left = comparable[prior];
                var a = scopes[left];
                var b = scopes[right];
                var conflict = a.ChunkId == b.ChunkId ||
                    (a.ConfirmedPersonId is { } known && b.ConfirmedPersonId is { } other && known != other);
                var score = !conflict && vectors[left] is { } first && vectors[right] is { } second
                    && first.Length == second.Length ? Cosine(first, second) : float.NegativeInfinity;
                SetLink(left, right, score);
            }
        }

        while (candidates.TryDequeue(out var pair, out var priority))
        {
            ct.ThrowIfCancellationRequested();
            var (left, right) = pair;
            if (merged[left] || merged[right] || links[right][left] != -priority.NegativeScore) continue;
            clusters[left].AddRange(clusters[right]);
            merged[right] = true;
            // Complete-link requires every pair of source vectors to remain compatible.
            foreach (var other in comparable)
            {
                if (other == left || merged[other]) continue;
                SetLink(Math.Min(left, other), Math.Max(left, other), Math.Min(
                    links[Math.Max(left, other)][Math.Min(left, other)],
                    links[Math.Max(right, other)][Math.Min(right, other)]));
            }
        }

        var profiles = ProfileCenters(samples, modelVersion, preprocessingVersion);
        var matches = new VoiceClusterMatch[scopes.Count];
        for (var anchor = 0; anchor < scopes.Count; anchor++)
        {
            if (merged[anchor]) continue;
            ct.ThrowIfCancellationRequested();
            var cluster = clusters[anchor];
            var speech = cluster.Select(index => vectors[index]).OfType<float[]>().ToArray();
            var match = speech.Length > 0 ? Rank(Centroid(speech), profiles, AutomaticThreshold, AutomaticMargin, advisory: true)
                : new VoiceMatchResult(null, null, null, "没有可用的本地声音向量。");
            var candidate = match.PersonId ?? match.AdvisoryPersonId;
            if (candidate is not null && cluster.Any(index => !scopes[index].CanCluster ||
                    scopes[index].ConfirmedPersonId is { } known && known != candidate))
                match = match with { PersonId = null, AdvisoryPersonId = null, Reason = "与已确认的人物归属冲突。" };
            foreach (var index in cluster)
            {
                var local = scopes[index].MicrophoneSelfPersonId is { } self && vectors[index] is { } vector
                    ? Rank(vector, profiles, AutomaticThreshold, AutomaticMargin, advisory: false, self) : null;
                matches[index] = new(scopes[index].SpeakerScopeKey, scopes[anchor].SpeakerScopeKey, match)
                    { MicrophoneScopeMatch = local };
            }
        }
        return matches;

        void SetLink(int left, int right, float score)
        {
            if (links[right][left] == score) return;
            links[right][left] = score;
            if (score >= MeetingClusterThreshold) candidates.Enqueue((left, right), (-score, left, right));
        }
    }

    private sealed record Profile(Guid Id, float[] Center, VoiceVector[] Samples);
    private sealed record ReferenceLibrary(Profile[] Profiles, string Revision, string Model, string Preprocessing);

    private static ReferenceLibrary ProfileCenters(IReadOnlyList<VoiceVector> samples, string modelVersion,
        string preprocessingVersion)
    {
        var eligible = samples.Where(x => x.ModelVersion == modelVersion && x.PreprocessingVersion == preprocessingVersion)
            .OrderBy(x => x.PersonId).ThenBy(x => x.SampleId).ToArray();
        var profiles = eligible.GroupBy(x => x.PersonId).Select(group => new Profile(group.Key,
            Centroid(group.Select(x => x.Embedding).ToArray()), group.ToArray())).ToArray();
        // Sample vectors are immutable. Reassignment, suspension and replacement all change this membership digest.
        var membership = string.Join(',', eligible.Select(x => $"{x.PersonId:N}/{x.SampleId:N}"));
        var revision = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("person-centroid-v1|" + membership)));
        return new(profiles, revision, modelVersion, preprocessingVersion);
    }

    private static VoiceMatchResult Rank(float[] query, ReferenceLibrary library,
        float threshold, float margin, bool advisory, Guid? microphoneSelfPersonId = null)
    {
        var rankings = library.Profiles.Select(profile =>
            {
                if (profile.Center.Length != query.Length) throw new ArgumentException("同版本声音向量维数不一致。");
                return (profile.Id, Score: Cosine(query, profile.Center), profile.Samples);
            }).OrderByDescending(x => x.Score).ThenBy(x => x.Id).ToArray();
        if (rankings.Length == 0) return new(null,null,null,"没有相同模型及预处理版本的已确认人物样本。");
        var first = rankings[0]; float? second = rankings.Length > 1 ? rankings[1].Score : null;
        var selfScore = microphoneSelfPersonId is { } self
            ? rankings.Where(entry => entry.Id == self).Select(entry => (float?)entry.Score).FirstOrDefault() : null;
        var bestSample = first.Samples.Where(x => x.SampleId != Guid.Empty)
            .Select(x => new ReferenceSampleScore(x.SampleId, Cosine(query, Normalize(x.Embedding))))
            .OrderByDescending(x => x.Score).ThenBy(x => x.SampleId).FirstOrDefault();
        float? without = null;
        if (first.Samples.Length > 1 && bestSample is not null)
        {
            var remaining = first.Samples.Where(x => x.SampleId != bestSample.SampleId).Select(x => x.Embedding).ToArray();
            // The remaining directions can cancel exactly. A diagnostic must never veto the actual decision.
            try { without = Cosine(query, Centroid(remaining)); }
            catch (ArgumentException) { }
        }
        var evidence = new VoiceDecisionEvidence(library.Revision, library.Model, library.Preprocessing, first.Id,
            first.Score, rankings.Length > 1 ? rankings[1].Id : null, second,
            threshold + (second.HasValue ? 0 : SingleProfileThresholdIncrease), margin, bestSample, without);
        VoiceMatchResult Result(Guid? person, string reason, Guid? candidate = null) =>
            new(person, first.Score, second, reason) { MicrophoneSelfScore = selfScore, AdvisoryPersonId = candidate, Evidence = evidence };
        var gap = second is { } runnerUp ? first.Score - runnerUp : float.PositiveInfinity;
        // Scores are single-precision. Allow the rounding error of a cosine subtraction at the boundary.
        const float precision = 0.0000001f;
        if (first.Score >= threshold + (second.HasValue ? 0 : SingleProfileThresholdIncrease) && gap + precision >= margin)
            return Result(first.Id, advisory ? "本地声音相似度自动认定。" : "本地声音相似度建议，待人工确认。");
        if (!second.HasValue && first.Score >= threshold)
            return Result(null, "本地声音相似度候选。", first.Id);
        if (advisory && second.HasValue && first.Score >= AdvisoryThreshold && gap + precision >= AdvisoryMargin)
            return Result(null, "本地声音相似度候选。", first.Id);
        if (first.Score < threshold) return Result(null, "最高余弦相似度未达到绝对阈值，人物未知。");
        return Result(null, "前两名余弦相似度分差不足，人物未知。");
    }

    private static float Cosine(float[] first, float[] second)
    {
        double score = 0;
        for (var index = 0; index < first.Length; index++) score += (double)first[index] * second[index];
        return (float)Math.Clamp(score, -1, 1);
    }
}
