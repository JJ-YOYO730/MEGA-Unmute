using MeetingAudioAgent.Core.Contracts;

namespace MeetingAudioAgent.Voice;

public sealed record VoiceVector(Guid PersonId, string ModelVersion, string PreprocessingVersion, float[] Embedding)
{
    public Guid? AutomaticMeetingRecordingId { get; init; }
    public Guid SampleId { get; init; }
    internal Guid SourceRecordingId { get; init; }
    internal string SourceHash { get; init; } = "";
    internal bool Candidate { get; init; }
    internal MeetingLearningProof? Learning { get; init; }
    internal bool FromMeeting(Guid id) => AutomaticMeetingRecordingId == id ||
        Learning?.VerifiedBy == id || Learning?.ReferenceRecordings.Contains(id) == true;
}

public static class VoiceMatcher
{
    public const float AutomaticThreshold = 0.65f;
    public const float SingleProfileThresholdIncrease = 0.08f;
    public const float AutomaticMargin = 0.10f;
    public const float AdvisoryThreshold = 0.55f;
    public const float AdvisoryMargin = 0.05f;
    public const float MeetingClusterThreshold = 0.65f;

    internal static bool SamePageSpeaker(float[] first, float[] second, float threshold) =>
        first.Length == second.Length && Cosine(Normalize(first), Normalize(second))
            >= Math.Max(threshold, AutomaticThreshold + SingleProfileThresholdIncrease);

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
        CancellationToken ct = default, float threshold = AutomaticThreshold, float margin = AutomaticMargin)
    {
        if (!float.IsFinite(threshold) || threshold is < 0 or > 1 || !float.IsFinite(margin) || margin is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(threshold), "会议声音匹配阈值无效。");
        threshold = Math.Max(AutomaticThreshold, threshold);
        margin = Math.Max(AutomaticMargin, margin);
        // Key order (shorter numeric speaker IDs first) also breaks exact score ties, independent of input order.
        var order = Enumerable.Range(0, scopes.Count).OrderBy(i => scopes[i].SpeakerScopeKey.Length)
            .ThenBy(i => scopes[i].SpeakerScopeKey, StringComparer.Ordinal).ThenBy(i => scopes[i].ChunkId).ToArray();
        var ordered = order.Select(i => scopes[i]).ToArray();
        var vectors = ordered.Select(scope => scope.Embedding is { } vector ? Normalize(vector) : null).ToArray();
        var groups = MeetingVoiceClusters.Build(ordered, vectors, ct);
        var anchors = Enumerable.Range(0, ordered.Length).Where(i => ordered[i] is
            { IsConfirmedMeetingAnchor: true, ClusteringOnly: false, CanCluster: true, ConfirmedPersonId: not null } && vectors[i] is not null).ToArray();
        var anchorsByChunk = anchors.ToLookup(i => ordered[i].ChunkId);
        var references = ProfileCenters(samples, modelVersion, preprocessingVersion);
        var matches = new VoiceClusterMatch[ordered.Length];
        var unknown = new VoiceMatchResult(null, null, null, "没有可用的本地声音向量。");
        foreach (var group in groups.Where(group => group.Count != 0))
        {
            ct.ThrowIfCancellationRequested();
            var full = group.Where(i => !ordered[i].ClusteringOnly && ordered[i].CanCluster && vectors[i] is not null).ToArray();
            var profile = full.Length == 0 ? unknown : Rank(Centroid(full.Select(i => vectors[i]!).ToArray()),
                references, threshold, margin, advisory: true);
            foreach (var i in group.Where(i => !ordered[i].ClusteringOnly))
            {
                ct.ThrowIfCancellationRequested();
                var scope = ordered[i];
                var match = profile;
                if (!scope.CanCluster || vectors[i] is null) match = unknown;
                else if (anchors.Length != 0)
                {
                    var scores = new Dictionary<Guid, float>();
                    foreach (var a in anchors)
                    {
                        if (!MeetingVoiceClusters.Compatible(scope, ordered[a]) || vectors[i]!.Length != vectors[a]!.Length) continue;
                        var person = ordered[a].ConfirmedPersonId!.Value;
                        var score = Cosine(vectors[i]!, vectors[a]!);
                        if (!scores.TryGetValue(person, out var prior) || score > prior) scores[person] = score;
                    }
                    foreach (var a in anchorsByChunk[scope.ChunkId]) scores.Remove(ordered[a].ConfirmedPersonId!.Value);
                    // Compare the target's own evidence when a named anchor competes with enrolled profiles.
                    // Including that anchor in the query centroid would artificially favor its identity.
                    var competingProfile = scores.Count != 0 && full.Length > 1
                        ? Rank(vectors[i]!, references, threshold, margin, advisory: true) : profile;
                    match = RankMeetingAnchors(competingProfile, scores, threshold, margin);
                }
                var candidate = match.PersonId ?? match.AdvisoryPersonId;
                if (candidate is not null && (scope.ConfirmedPersonId is { } confirmed && confirmed != candidate ||
                    full.Any(member => ordered[member].ConfirmedPersonId is { } known && known != candidate)))
                    match = match with { PersonId = null, AdvisoryPersonId = null, Reason = "与已确认的人物归属冲突。" };
                var local = scope.CanCluster && scope.MicrophoneSelfPersonId is { } self && vectors[i] is { } vector
                    ? Rank(vector, references, threshold, margin, advisory: false, self) : null;
                matches[order[i]] = new(scope.SpeakerScopeKey, ordered[group[0]].SpeakerScopeKey, match) { MicrophoneScopeMatch = local };
            }
            var shortMembers = group.Where(i => ordered[i].ClusteringOnly).ToArray();
            if (shortMembers.Length == 0) continue;
            // A short turn only inherits an unambiguous name already supported by full turns.
            // Its vector is never compared to individual identity anchors or profile samples.
            var supported = full.Select(i => ordered[i].IsConfirmedMeetingAnchor && ordered[i].ConfirmedPersonId is { } person
                ? person : matches[order[i]].Match.PersonId).OfType<Guid>().Distinct().ToArray();
            Guid? groupPerson = supported.Length == 1 && full.All(i =>
                matches[order[i]].Match.AdvisoryPersonId is not { } alternative || alternative == supported[0]) ? supported[0] : null;
            foreach (var i in shortMembers)
            {
                var scope = ordered[i];
                var inherit = groupPerson is { } person && (scope.ConfirmedPersonId is null || scope.ConfirmedPersonId == person)
                    && !anchorsByChunk[scope.ChunkId].Any(a => ordered[a].ConfirmedPersonId == person);
                var match = new VoiceMatchResult(inherit ? groupPerson : null, null, null,
                    inherit ? "短发言与本场会议的清晰发言组匹配。" : "短发言缺少已核实的会议内分组依据。");
                matches[order[i]] = new(scope.SpeakerScopeKey, ordered[group[0]].SpeakerScopeKey, match);
            }
        }
        return matches;
    }

    private static VoiceMatchResult RankMeetingAnchors(VoiceMatchResult profile, Dictionary<Guid, float> anchors, float threshold, float margin)
    {
        if (anchors.Count == 0) return profile;
        // The same person may have both kinds of evidence. Only another identity is a runner-up.
        var scores = new Dictionary<Guid, float>(anchors);
        if (profile.Evidence is { } evidence)
        {
            AddProfileScore(evidence.BestPersonId, evidence.BestScore);
            if (evidence.RunnerUpId is { } runner && evidence.RunnerUpScore is { } score) AddProfileScore(runner, score);
        }
        var ranking = scores.OrderByDescending(item => item.Value).ThenBy(item => item.Key).Take(2).ToArray();
        var (person, best) = ranking[0];
        float? second = ranking.Length == 2 ? ranking[1].Value : null;
        var runnerScore = second ?? float.NegativeInfinity;
        var hasAnchor = anchors.TryGetValue(person, out var anchorScore);
        if (!hasAnchor && profile.BestScore == best && profile.SecondScore == second) return profile;
        var anchorAccepts = hasAnchor && anchorScore >= threshold && anchorScore - runnerScore + 1e-7f >= margin;
        var profileAccepts = profile.PersonId == person && profile.BestScore - runnerScore + 1e-7f >= margin;
        if (profileAccepts && (!anchorAccepts || profile.BestScore >= anchorScore))
            return profile with { SecondScore = second, Reason = "本地人物样本匹配，已核对会议内候选。" };
        if (anchorAccepts) return new(person, best, second, "本场会议已确认的声音相似。");
        var anchorSuggests = hasAnchor && anchorScore >= AdvisoryThreshold && anchorScore - runnerScore + 1e-7f >= AdvisoryMargin;
        var profileSuggests = (profile.PersonId ?? profile.AdvisoryPersonId) == person && profile.BestScore - runnerScore + 1e-7f >= AdvisoryMargin;
        if (profileSuggests && (!anchorSuggests || profile.BestScore >= anchorScore))
            return profile with { PersonId = null, AdvisoryPersonId = person, SecondScore = second, Reason = "本地人物样本候选，已核对会议内候选。" };
        if (anchorSuggests)
            return new(null, best, second, "本场会议人物候选，待人工确认。") { AdvisoryPersonId = person };
        return new(null, best, second, "会议内候选的相似度或分差不足。");

        void AddProfileScore(Guid id, float score)
        {
            if (!scores.TryGetValue(id, out var other) || score > other) scores[id] = score;
        }
    }

    private sealed record Profile(Guid Id, float[] Center, VoiceVector[] Samples);
    private sealed record ReferenceLibrary(Profile[] Profiles, string Revision, string Model, string Preprocessing);

    // A set of automatic supplements gets at most a quarter of the final weight.
    // Human references always take precedence over any kind of automatic sample.
    private static float[] ProfileCenter(VoiceVector[] samples)
    {
        var basis = samples.Where(s => !s.AutomaticMeetingRecordingId.HasValue).ToArray();
        if (basis.Length == 0) basis = samples.Where(s => s.Learning?.IsSupplement != true).ToArray();
        var center = Centroid(basis.Select(s => s.Embedding).ToArray());
        if (basis.Length == samples.Length) return center;
        var extra = Centroid(samples.Except(basis).Select(s => s.Embedding).ToArray());
        return Normalize(center.Zip(extra, (a,b) => 3 * a + b).ToArray());
    }

    private static ReferenceLibrary ProfileCenters(IReadOnlyList<VoiceVector> samples, string modelVersion,
        string preprocessingVersion)
    {
        var eligible = samples.Where(x => x.ModelVersion == modelVersion && x.PreprocessingVersion == preprocessingVersion)
            .OrderBy(x => x.PersonId).ThenBy(x => x.SampleId).ToArray();
        var profiles = eligible.GroupBy(x => x.PersonId).Select(group => new Profile(group.Key,
            ProfileCenter(group.ToArray()), group.ToArray())).ToArray();
        // Sample vectors are immutable. Reassignment, suspension and replacement all change this membership digest.
        var membership = string.Join(',', eligible.Select(x => $"{x.PersonId:N}/{x.SampleId:N}/{x.AutomaticMeetingRecordingId:N}/{x.Learning?.IsSupplement}"));
        var revision = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("person-centroid-v2|" + membership)));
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
            var remaining = first.Samples.Where(x => x.SampleId != bestSample.SampleId).ToArray();
            // The remaining directions can cancel exactly. A diagnostic must never veto the actual decision.
            try { without = Cosine(query, ProfileCenter(remaining)); }
            catch (ArgumentException) { }
        }
        var effectiveThreshold = Math.Min(1f, threshold + (second.HasValue ? 0 : SingleProfileThresholdIncrease));
        var evidence = new VoiceDecisionEvidence(library.Revision, library.Model, library.Preprocessing, first.Id,
            first.Score, rankings.Length > 1 ? rankings[1].Id : null, second,
            effectiveThreshold, margin, bestSample, without);
        VoiceMatchResult Result(Guid? person, string reason, Guid? candidate = null) =>
            new(person, first.Score, second, reason) { MicrophoneSelfScore = selfScore, AdvisoryPersonId = candidate, Evidence = evidence };
        var gap = second is { } runnerUp ? first.Score - runnerUp : float.PositiveInfinity;
        // Scores are single-precision. Allow the rounding error of a cosine subtraction at the boundary.
        const float precision = 0.0000001f;
        if (first.Score >= effectiveThreshold && gap + precision >= margin)
            return Result(first.Id, advisory ? "本地声音相似度自动认定。" : "本地声音相似度建议，待人工确认。");
        if (!second.HasValue && first.Score >= threshold)
            return Result(null, "本地声音相似度候选。", first.Id);
        if (advisory && second.HasValue && first.Score >= AdvisoryThreshold && gap + precision >= AdvisoryMargin)
            return Result(null, "本地声音相似度候选。", first.Id);
        if (first.Score < threshold) return Result(null, "最高余弦相似度未达到绝对阈值，人物未知。");
        return Result(null, "前两名余弦相似度分差不足，人物未知。");
    }

    internal static float Cosine(float[] first, float[] second)
    {
        double score = 0;
        for (var index = 0; index < first.Length; index++) score += (double)first[index] * second[index];
        return (float)Math.Clamp(score, -1, 1);
    }
}
