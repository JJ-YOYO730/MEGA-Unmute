using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    public event EventHandler<AgentStateChangedEventArgs>? VoiceAdvisoriesChanged;

    private void NotifyVoiceAdvisoriesChanged(Guid? recordingId)
    {
        if (VoiceAdvisoriesChanged is not { } handlers) return;
        var args = new AgentStateChangedEventArgs(recordingId);
        foreach (EventHandler<AgentStateChangedEventArgs> handler in handlers.GetInvocationList())
            try { handler(this, args); }
            catch (Exception) { /* Notification cannot invalidate a committed identity decision. */ }
    }

    public async Task<IReadOnlyList<VoiceAdvisory>> GetRecentVoiceAdvisoriesAsync(DateTimeOffset since, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var lines = store.GetRecentVoiceAdvisoryLines(since.ToUnixTimeMilliseconds());
        if (lines.Count == 0) return [];
        var names = await GetMeetingPersonNamesAsync(ct).ConfigureAwait(false);
        var results = new List<VoiceAdvisory>();
        foreach (var group in lines.GroupBy(line => line.RecordingId))
        {
            ct.ThrowIfCancellationRequested();
            var recording = store.FindRecording(group.Key);
            if (recording is null || recording.CombinedRecordingId is not null) continue;
            var visible = EffectiveAdvisories(recording, group.ToArray(), store.GetSpeakerExclusions(recording.Id));
            foreach (var candidate in visible.Where(line => line.AdvisoryPersonId is { } id && names.ContainsKey(id)
                    && line.VoiceAdvisedAtUnixMs.HasValue && line.TimingWarning is null && line.StartMs >= 0 && line.EndMs > line.StartMs)
                .GroupBy(line => (Key: AdvisorySpeakerKey(line), PersonId: line.AdvisoryPersonId!.Value)))
            {
                var first = candidate.OrderBy(line => line.VoiceAdvisedAtUnixMs).ThenBy(line => line.StartMs).ThenBy(line => line.Id).First();
                var clip = first.IsOverlapping ? first.PrincipalSpeakerRanges?.OrderByDescending(range => range.EndMs - range.StartMs).FirstOrDefault() : null;
                var offset = first.StartMs - first.LocalStartMs;
                results.Add(new(recording.Id, recording.Name, first.Id, candidate.Key.PersonId, names[candidate.Key.PersonId],
                    candidate.Key.Key, first.DisplayText, (offset + clip?.StartMs) ?? first.StartMs, (offset + clip?.EndMs) ?? first.EndMs, DateTimeOffset.FromUnixTimeMilliseconds(first.VoiceAdvisedAtUnixMs!.Value)));
            }
        }
        return results.OrderBy(item => item.SuggestedAtUtc).ThenBy(item => item.RecordingId).ThenBy(item => item.StartMs).ToArray();
    }

    public Task<bool> ResolveVoiceAdvisoryAsync(Guid recordingId, Guid utteranceId, Guid expectedPersonId,
        bool accept, CancellationToken ct = default, bool learnVoice = true) =>
        ResolveAdvisoryAsync(recordingId, utteranceId, expectedPersonId, accept, ct, learnVoice, singleLine: false);

    // The inline transcript action is deliberately narrower than the group action. A
    // confirmation identifies this turn only, without training or changing other turns.
    internal Task<bool> ResolveSingleAdvisoryAsync(Guid recordingId, Guid utteranceId, Guid expectedPersonId,
        bool accept, CancellationToken ct = default) =>
        ResolveAdvisoryAsync(recordingId, utteranceId, expectedPersonId, accept, ct, learnVoice: false, singleLine: true);

    private async Task<bool> ResolveAdvisoryAsync(Guid recordingId, Guid utteranceId, Guid expectedPersonId,
        bool accept, CancellationToken ct, bool learnVoice, bool singleLine)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        ct = linked.Token;
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var recording = store.FindRecording(recordingId);
            if (recording is null || recording.CombinedRecordingId is not null || GetRecordingVisibility(recordingId) != RecordingVisibility.Library)
                return false;
            var (raw, exclusions) = store.ReadTranscriptSpeech(recordingId);
            var visible = EffectiveAdvisories(recording, raw, exclusions);
            var current = visible.FirstOrDefault(line => line.Id == utteranceId && line.AdvisoryPersonId == expectedPersonId);
            if (current is null || !(await voice.GetPersonsAsync(ct).ConfigureAwait(false)).Any(person => person.Id == expectedPersonId))
                return false;
            var scope = AdvisorySpeakerKey(current);
            Utterance[] selected = singleLine || current.IsOverlapping ? [current] : visible.Where(line => !line.IsOverlapping &&
                line.AdvisoryPersonId == expectedPersonId && AdvisorySpeakerKey(line) == scope).ToArray();
            if (accept)
            {
                var coverage = new Dictionary<Guid, Contracts.TimeRange>();
                if (current.IsOverlapping && current.PrincipalSpeakerRanges?.OrderByDescending(range => range.EndMs - range.StartMs).FirstOrDefault() is { } principal)
                    coverage[current.Id] = principal;
                else if (!current.IsOverlapping && current.LocalEndMs > current.LocalStartMs && current.TimingWarning is null)
                    coverage[current.Id] = new(current.LocalStartMs, current.LocalEndMs);
                await SaveConfirmedPersonAssignmentAsync(recordingId, selected, expectedPersonId, isLocked: true, learnVoice, ct, coverage, "advisory-line").ConfigureAwait(false);
            }
            else if (store.RejectVoiceAdvisory(recordingId, selected.Select(line => line.Id).ToHashSet(), expectedPersonId))
            {
                NotifyVoiceAdvisoriesChanged(recordingId);
                Changed(recordingId);
                await WriteAutomaticExportsAsync(recordingId, ct).ConfigureAwait(false);
            }
            else return false;
            return true;
        }
        finally { personAssignmentGate.Release(); }
    }

    private IReadOnlyList<Utterance> EffectiveAdvisories(Recording recording, IReadOnlyList<Utterance> candidates,
        IReadOnlyList<SpeakerExclusion> exclusions)
    {
        var visible = new TranscriptSpeechFilter(exclusions).Visible(candidates)
            .Where(line => line.AdvisoryPersonId.HasValue && PersonIdentitySuggestions.IsUnnamed(line) && (!line.IsOverlapping || line.PrincipalSpeakerRanges is { Count: > 0 })).ToArray();
        if (visible.Length == 0) return [];
        var chunks = store.GetChunks(recording.Id);
        if (chunks.Any(chunk => chunk.Channel != AudioChannel.Mixed))
        {
            var effective = TranscriptSpeechProjection.Build(recording, chunks, store.GetUtterances(recording.Id)).Visible
                .Select(line => line.Id).ToHashSet();
            return visible.Where(line => effective.Contains(line.Id)).ToArray();
        }

        var byId = chunks.ToDictionary(chunk => chunk.Id);
        return visible.Where(line => byId.TryGetValue(line.ChunkId, out var chunk) && chunk.State == ChunkState.Completed
            && !TranscriptSpeechProjection.FallsInsideQuietAudio(line, chunk)).ToArray();
    }

    private static string AdvisorySpeakerKey(Utterance line) => line.IsOverlapping ? $"line:{line.Id:N}"
        : line.MeetingSpeakerKey ?? TranscriptSpeechFilter.ChunkSpeakerKey(line) ?? $"line:{line.Id:N}";
}
