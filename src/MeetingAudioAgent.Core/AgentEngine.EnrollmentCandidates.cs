using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core;

public sealed record EnrollmentCandidate(Guid RecordingId, Guid UtteranceId, string Meeting, string Text, long StartMs);

public sealed partial class AgentEngine
{
    public IReadOnlyList<EnrollmentCandidate> GetEnrollmentCandidates(Guid personId, IReadOnlyList<VoiceSampleInfo> samples, CancellationToken ct = default)
    {
        var represented = samples.Where(sample => sample.PersonId == personId)
            .SelectMany(sample => sample.Components.Select(part => part.SourceRecordingId).Append(sample.RecordingId)).ToHashSet();
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in represented.ToArray())
        {
            ct.ThrowIfCancellationRequested();
            var record = store.FindRecording(id);
            if (record?.ContentHash is { Length: > 0 } hash) hashes.Add(hash);
            if (record?.SegmentRecordingIds is { } segments) represented.UnionWith(segments);
            foreach (var chunk in store.GetChunks(id)) hashes.Add(chunk.Sha256);
        }
        var results = new List<EnrollmentCandidate>();
        foreach (var recording in store.AutomaticEnrollmentSources(personId))
        {
            ct.ThrowIfCancellationRequested();
            if (recording.AudioRetiredAtUtc.HasValue || recording.CombinedRecordingId.HasValue || represented.Contains(recording.Id)
                || recording.SegmentRecordingIds?.Any(represented.Contains) == true ||
                recording.ContentHash is { Length: > 0 } full && hashes.Contains(full)) continue;
            var chunks = store.GetChunks(recording.Id);
            if (chunks.Any(chunk => chunk.SourceRecordingId is { } parent && represented.Contains(parent))) continue;
            var (raw, excluded) = store.ReadTranscriptSpeech(recording.Id);
            var byId = chunks.Where(chunk => chunk.State == ChunkState.Completed && chunk.Sha256.Length == 64 && !hashes.Contains(chunk.Sha256) &&
                File.Exists(chunk.WavPath)).ToDictionary(chunk => chunk.Id);
            var byChunk = raw.ToLookup(line => line.ChunkId);
            var visible = new TranscriptSpeechFilter(excluded).Visible(TranscriptSpeechProjection.Build(recording, chunks, raw).Visible);
            var best = visible.Where(line => line.IdentitySource == IdentitySource.Suggested && line.SuggestedPersonId == personId &&
                !line.IsLocked && !line.ExplicitlyClearedIdentity && !line.VoiceEnrollmentSuppressed && !line.IsOverlapping &&
                line.TimingWarning is null && line.RecognitionWarning is null && line.EndMs - line.StartMs >= 5000 &&
                byId.TryGetValue(line.ChunkId, out var source) && EnrollmentRanges([line], byChunk[source.Id].ToArray(), raw, source).Count > 0)
                .OrderByDescending(line => line.EndMs - line.StartMs).ThenBy(line => line.Id).FirstOrDefault();
            if (best is null) continue;
            results.Add(new(recording.Id, best.Id, recording.Name, best.DisplayText, best.StartMs!.Value));
            represented.Add(recording.Id);
            if (recording.SegmentRecordingIds is { } parts) represented.UnionWith(parts);
            if (recording.ContentHash is { Length: > 0 } audioHash) hashes.Add(audioHash);
            hashes.Add(byId[best.ChunkId].Sha256);
            if (results.Count == 3) break;
        }
        return results;
    }
}
