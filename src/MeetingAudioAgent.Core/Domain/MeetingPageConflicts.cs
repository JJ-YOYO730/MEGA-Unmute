namespace MeetingAudioAgent.Core.Domain;

internal static class MeetingPageConflicts
{
    // A meeting group may span ASR chunks. Raw numbers alone are local to a chunk.
    // Neither key can transfer evidence to another original recording in a merge.
    internal static (Guid Scope, string? Meeting, string? Raw, Guid Single) GroupKey(Utterance line,
        IReadOnlyDictionary<Guid, Chunk> chunks)
    {
        if (!string.IsNullOrWhiteSpace(line.MeetingSpeakerKey) && chunks.TryGetValue(line.ChunkId, out var chunk))
            return (chunk.SourceRecordingId ?? chunk.RecordingId, line.MeetingSpeakerKey, null, Guid.Empty);
        return (line.ChunkId, null, line.RawSpeakerId, string.IsNullOrWhiteSpace(line.RawSpeakerId) ? line.Id : Guid.Empty);
    }

    // A conflict is a veto, never evidence for some other identity.
    internal static IReadOnlyDictionary<Guid, MeetingPageSpeakerLabel> Screen(
        IReadOnlyDictionary<Guid, MeetingPageSpeakerLabel> labels, IReadOnlyList<Chunk> chunks,
        IReadOnlyList<Utterance> visible, IReadOnlyDictionary<Guid, string>? people, ISet<Guid>? conflicts = null)
    {
        if (labels.Count == 0) return labels;
        var byChunk = chunks.ToDictionary(c => c.Id);
        var names = (people ?? new Dictionary<Guid, string>()).ToLookup(p => p.Value.Trim(), p => p.Key, StringComparer.OrdinalIgnoreCase);
        var keep = new Dictionary<Guid, MeetingPageSpeakerLabel>();
        var groups = visible.GroupBy(line => GroupKey(line, byChunk));
        foreach (var group in groups)
        {
            var displayed = group.Where(l => labels.ContainsKey(l.Id)).ToArray();
            if (displayed.Length == 0) continue;
            var first = labels[displayed[0].Id];
            var target = first.Name.Trim();
            var matches = names[target].Take(2).ToArray();
            bool Mismatch(Guid? person) => person is { } id && (matches.Length != 1 || matches[0] != id);
            var groupConflict = displayed.Any(l =>
                labels[l.Id].Provider != first.Provider || labels[l.Id].Name != first.Name || labels[l.Id].Lane != first.Lane) ||
                group.Any(l => Mismatch(l.ManualPersonId) || Mismatch(l.MeetingMatchedPersonId) ||
                    Mismatch(l.AdvisoryPersonId) || DingTalkSpeakerAlignment.HasResolvedVoice(l) && Mismatch(l.PersonId) ||
                    l.RejectedVoicePersonIds?.Any(id => names[target].Contains(id)) == true);
            foreach (var line in displayed)
            {
                var label = labels[line.Id];
                var self = byChunk.GetValueOrDefault(line.ChunkId)?.MicrophoneSelfPersonId;
                if (groupConflict || label.ConflictingSpeaker || Mismatch(line.VerifiedMicrophonePersonId) ||
                    self != null && (label.Lane == AudioChannel.Microphone && Mismatch(self) ||
                        label.Lane == AudioChannel.Computer && names[target].Contains(self.Value)))
                {
                    conflicts?.Add(line.Id);
                    continue;
                }
                keep[line.Id] = label;
            }
        }
        // A rejected witness cannot upgrade an OCR name or qualify a learning sample.
        foreach (var (id, label) in labels)
            if (label.CorroboratingLineId is { } witness && keep.ContainsKey(id) && !keep.ContainsKey(witness))
                keep[id] = label with { CorroboratingLineId = null };
        return keep;
    }
}
