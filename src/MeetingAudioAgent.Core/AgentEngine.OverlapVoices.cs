using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    private int OverlapPaddingMs => Math.Clamp(settings.OverlapBoundaryPaddingMs, 0, 2000);

    internal sealed record CleanSlice(Guid LineId, TimeRange Range, long OverlapMs)
    {
        public string CacheKey => FormattableString.Invariant($"overlap/{LineId:N}/{Range.StartMs}/{Range.EndMs}");
        public string Version(IMeetingVoiceService voice, Chunk chunk) =>
            VoiceMatchRequest.EmbeddingInputVersion(voice.EmbeddingVersion, chunk.Sha256, [Range])
            + FormattableString.Invariant($"/overlap-v1/{OverlapMs}");
    }

    internal static IReadOnlyList<CleanSlice> CleanOverlapSlices(Utterance line, IEnumerable<Utterance> lines, Chunk chunk, int paddingMs)
    {
        if (!line.IsOverlapping || line.ExcludesGroupInheritedAudio || line.TimingWarning is not null || line.RecognitionWarning is not null ||
            string.IsNullOrWhiteSpace(line.RawSpeakerId) || line.LocalStartMs is not { } start || line.LocalEndMs is not { } end ||
            start < 0 || end <= start || end > chunk.DurationMs) return [];
        var conflicts = new List<(long Start, long End)>();
        foreach (var other in lines.Where(item => item.Id != line.Id && item.ChunkId == line.ChunkId &&
                     item.LocalStartMs < end && item.LocalEndMs > start))
        {
            if (other.TimingWarning is not null || string.IsNullOrWhiteSpace(other.RawSpeakerId) ||
                other.RawSpeakerId == line.RawSpeakerId) return [];
            conflicts.Add((Math.Max(start, other.LocalStartMs!.Value), Math.Min(end, other.LocalEndMs!.Value)));
        }
        if (conflicts.Count == 0) return [];
        var ordered = conflicts.OrderBy(item => item.Start).ToArray();
        var cursor = start;
        long overlapMs = 0;
        foreach (var item in ordered)
        {
            overlapMs += Math.Max(0, item.End - Math.Max(cursor, item.Start));
            cursor = Math.Max(cursor, item.End);
        }
        if (overlapMs > 1500) return [];
        var excluded = ordered.Select(span => (Start: span.Start - paddingMs, End: span.End + paddingMs))
            .Concat((chunk.NonSpeechRanges ?? []).Select(quiet => (Start: quiet.StartMs, End: quiet.EndMs)))
            .Where(span => span.End > start && span.Start < end).OrderBy(span => span.Start);
        var slices = new List<CleanSlice>();
        cursor = start;
        foreach (var span in excluded)
        {
            Append(cursor, Math.Min(end, span.Start));
            cursor = Math.Max(cursor, span.End);
        }
        Append(cursor, end);
        return slices;

        void Append(long from, long to)
        {
            if (to - from >= MinimumEnrollmentMs)
                slices.Add(new(line.Id, new(from, Math.Min(to, from + VoiceMatchRequest.MaximumScoredVoiceMs)), overlapMs));
        }
    }

    private async Task<Dictionary<Guid, (VoiceMatchResult? Match, IReadOnlyList<TimeRange>? Ranges)>> MatchOverlapSlicesAsync(
        IEnumerable<Utterance> lines, IReadOnlyDictionary<Guid, Chunk> chunks, ILookup<Guid, Utterance> raw,
        Dictionary<(Guid ChunkId, string Speaker), CachedSpeakerEmbedding> cache, IMeetingVoiceService service, CancellationToken ct)
    {
        var slices = new List<CleanSlice>();
        var inputs = new List<VoiceScopeEmbedding>();
        foreach (var line in lines)
        {
            var chunk = chunks[line.ChunkId];
            foreach (var slice in CleanOverlapSlices(line, raw[chunk.Id], chunk, OverlapPaddingMs))
            {
                slices.Add(slice);
                cache.TryGetValue((chunk.Id, slice.CacheKey), out var stored);
                var vector = stored?.InputVersion == slice.Version(service, chunk) ? stored.Embedding : null;
                // A shared chunk ID keeps these observations independent in the complete-link matcher.
                inputs.Add(new(slice.CacheKey, Guid.Empty, vector) { RecordingId = chunk.SourceRecordingId ?? chunk.RecordingId });
            }
        }
        var results = new Dictionary<Guid, (VoiceMatchResult?, IReadOnlyList<TimeRange>?)>();
        if (slices.Count == 0) return results;
        var decisions = new Dictionary<string, VoiceClusterMatch>(StringComparer.Ordinal);
        foreach (var batch in inputs.Chunk(32))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var decision in await service.MatchCachedMeetingAsync(batch, ct).ConfigureAwait(false))
                decisions.Add(decision.SpeakerScopeKey, decision);
        }
        foreach (var group in slices.GroupBy(slice => slice.LineId))
        {
            var matches = group.Select(slice => decisions[slice.CacheKey].Match).ToArray();
            var identities = matches.Select(match => match.PersonId ?? match.AdvisoryPersonId).Distinct().ToArray();
            if (identities.Length != 1 || identities[0] is null) continue;
            var weakest = matches.OrderBy(match => match.PersonId.HasValue).ThenBy(match => match.BestScore).First();
            results.Add(group.Key, (weakest, group.Select(slice => slice.Range).ToArray()));
        }
        return results;
    }
}
