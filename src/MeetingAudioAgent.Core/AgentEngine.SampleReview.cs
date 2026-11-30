using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    public async Task ReviewVoiceSampleAsync(VoiceSampleInfo expected, Guid personId, bool paused, string reason, CancellationToken ct = default)
    {
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        try { await voice.ReviewSampleAsync(expected, personId, paused, reason, ct).ConfigureAwait(false); }
        finally { personAssignmentGate.Release(); }
        QueueHistoricalVoiceWork();
    }

    public async Task RemoveVoiceSampleAsync(Guid sampleId, CancellationToken ct = default)
    {
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        try { await voice.RemoveSampleAsync(sampleId, ct).ConfigureAwait(false); }
        finally { personAssignmentGate.Release(); }
        QueueHistoricalVoiceWork();
    }

    private async Task RematchLegacyLibraryAsync(CancellationToken ct)
    {
        var pending = store.PendingLegacyVoiceReview();
        if (pending.Count == 0) return;
        foreach (var recording in VoiceCacheRecordings().Where(r => pending.Contains(r.Id) && r.CombinedRecordingId is null))
        {
            await EnterHistoricalVoiceAssignmentGateAsync(ct).ConfigureAwait(false);
            try
            {
                if (GetRecordingVisibility(recording.Id) != RecordingVisibility.Library) continue;
                var chunks = store.GetChunks(recording.Id);
                // Unknown evidence retains the former result with a pending marker during migration.
                await MatchRecordingVoicesAsync(recording, chunks, onlyUnassigned: false, ct).ConfigureAwait(false);
                NotifyVoiceAdvisoriesChanged(recording.Id);
                Changed(recording.Id);
                await WriteAutomaticExportsAsync(recording.Id, ct).ConfigureAwait(false);
                var entries = store.GetSpeakerEmbeddings(recording.Id).ToLookup(e => e.ChunkId);
                if (chunks.Where(c => c.State == ChunkState.Completed).All(c => CachePreparationComplete(c, entries[c.Id])))
                    store.CompleteLegacyVoiceReview(recording.Id);
            }
            finally { personAssignmentGate.Release(); }
        }
    }

    // Historical decisions predate reference IDs. Revisit visible meetings one at a time.
    // The voice database remembers the dirty revision across interruption or restart.
    private async Task RematchReviewedLibraryAsync(CancellationToken ct)
    {
        var revision = await voice.PendingSampleReviewAsync(ct).ConfigureAwait(false);
        if (revision == 0) return;
        var affected = await voice.PendingSampleReviewPeopleAsync(revision, ct).ConfigureAwait(false);
        foreach (var recording in VoiceCacheRecordings().Where(r => r.CombinedRecordingId is null))
        {
            await EnterHistoricalVoiceAssignmentGateAsync(ct).ConfigureAwait(false);
            try
            {
                if (GetRecordingVisibility(recording.Id) != RecordingVisibility.Library) continue;
                var chunks = store.GetChunks(recording.Id);
                store.InvalidateVoiceMatch(recording.Id);
                await MatchRecordingVoicesAsync(recording, chunks, onlyUnassigned: false, ct, affected).ConfigureAwait(false);
            }
            finally { personAssignmentGate.Release(); }
            NotifyVoiceAdvisoriesChanged(recording.Id);
            Changed(recording.Id);
            await WriteAutomaticExportsAsync(recording.Id, ct).ConfigureAwait(false);
        }
        await voice.CompleteSampleReviewAsync(revision, ct).ConfigureAwait(false);
    }
}
