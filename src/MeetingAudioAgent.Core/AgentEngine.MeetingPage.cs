using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    private int meetingPageLearningEnabled;

    public void SetMeetingPageSpeakerLearningEnabled(bool enabled, bool writeEnabled = false) =>
        Volatile.Write(ref meetingPageLearningEnabled, !enabled ? 0 : writeEnabled ? 2 : 1);

    public async Task<int> RevokeMeetingPageSpeakerLabelsAsync(Guid recordingId, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        ct = linked.Token;
        int count;
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var recording = GetTranscriptRecording(recordingId);
            if (recording.SegmentRecordingIds is { Count: > 0 })
            {
                if (recording.MergedPageCandidatesRevoked) return 0;
                var review = await ReadTranscriptAsync(recording, ct, reviewSpeakers: true).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!store.RevokeMeetingPageSpeakerLabels(recordingId)) return 0;
                // These hints have never been enrolled or exported, and the originals are independent.
                Changed(recordingId);
                return review.Utterances.Count(l => l.MeetingPageSuggestion?.Kind == MeetingPageSuggestionKind.MergedSegment);
            }
            var (raw, exclusions) = store.ReadTranscriptSpeech(recordingId);
            var chunks = store.GetChunks(recordingId);
            var projection = TranscriptSpeechProjection.Build(recording, chunks, raw);
            var visible = new TranscriptSpeechFilter(exclusions).Visible(projection.Visible);
            count = GetMeetingPageLabels(recording, chunks, visible, projection.Visible, includeSuggestions: true,
                people: await GetMeetingPersonNamesAsync(ct).ConfigureAwait(false)).Count;
            if (recording.Capture is null) return 0;
            if (voice is IMeetingPageVoiceEnrollment enrollment)
                await enrollment.RevokeMeetingPageSamplesAsync(recordingId, ct).ConfigureAwait(false);
            store.RevokeMeetingPageSpeakerLabels(recordingId);
        }
        finally { personAssignmentGate.Release(); }
        // A retry may finish the recording database update after voice samples were paused.
        if (voice is IMeetingPageVoiceEnrollment) QueueHistoricalVoiceWork();
        NotifyVoiceAdvisoriesChanged(recordingId);
        Changed(recordingId);
        await WriteAutomaticExportsAsync(recordingId, ct).ConfigureAwait(false);
        return count;
    }

    internal async Task TryEnrollMeetingPageVoicesAsync(Guid recordingId, CancellationToken ct)
    {
        if (Volatile.Read(ref meetingPageLearningEnabled) == 0 || recoveringSavedResponses ||
            voice is not IMeetingPageVoiceEnrollment enrollment) return;

        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        var enrolled = false;
        try
        {
            if (Volatile.Read(ref meetingPageLearningEnabled) == 0 ||
                store.FindRecording(recordingId) is not { State: RecordingState.Completed, AudioRetiredAtUtc: null } recording ||
                recording.Capture is not { MeetingPageSpeakerLabelsRevoked: false, DingTalkSpeakerSamples: { Count: > 1 } } ||
                recording.SegmentRecordingIds is { Count: > 0 } || (!DingTalkSpeakerLabelsEnabled && !MeetingPageSpeakerLabelsEnabled) ||
                GetRecordingVisibility(recordingId) != RecordingVisibility.Library) return;
            var chunks = store.GetChunks(recordingId);
            var (raw, exclusions) = store.ReadTranscriptSpeech(recordingId);
            var projection = TranscriptSpeechProjection.Build(recording, chunks, raw);
            var visible = new TranscriptSpeechFilter(exclusions).Visible(projection.Visible);
            // Re-read the original window evidence even when a voice already names a line.
            // Never use that voice to supply a missing page name.
            var people = await GetMeetingPersonNamesAsync(ct).ConfigureAwait(false);
            var labels = GetMeetingPageLabels(recording, chunks, visible, projection.Visible, learning: true, people: people);
            var mode = Volatile.Read(ref meetingPageLearningEnabled);
            var byChunk = chunks.Where(chunk => chunk.State == ChunkState.Completed && chunk.Sha256.Length == 64
                && (chunk.SourceRecordingId is null || chunk.SourceRecordingId == recordingId)).ToDictionary(chunk => chunk.Id);
            var rawByChunk = raw.ToLookup(line => line.ChunkId);
            var eligible = visible.Where(line => labels.TryGetValue(line.Id, out var label)
                && label.Confidence == MeetingNameConfidence.High && DingTalkSpeakerAlignment.CanLearnFrom(line, label.ReliableName)
                && byChunk.ContainsKey(line.ChunkId)).ToDictionary(line => line.Id);

            VoiceEnrollmentRequest? Request(Utterance line)
            {
                var chunk = byChunk[line.ChunkId];
                var label = labels[line.Id];
                var basis = "meeting-page:" + label.Provider + (label.ReliableName ? "" : DingTalkSpeakerAlignment.CorroboratedOcrSuffix);
                var components = EnrollmentComponents([line], chunk, rawByChunk[chunk.Id].ToArray(), raw)
                    .Where(part => part.EndMs - part.StartMs >= DingTalkSpeakerAlignment.MinimumPageVoiceDurationMs)
                    .Select(part => part with { ConfirmationBasis = basis }).ToArray();
                if (components.Length == 0) return null;
                var ranges = components.Select(part => new TimeRange(part.StartMs, part.EndMs)).ToArray();
                return new(Guid.Empty, recordingId, chunk.Id, chunk.WavPath, ranges, UserConfirmed: false)
                {
                    FromAssignment = true, Components = components, ExpectedSourceSha256 = chunk.Sha256
                };
            }

            foreach (var group in eligible.Values.GroupBy(line => labels[line.Id].Name, StringComparer.OrdinalIgnoreCase))
            {
                if (mode == 0 || mode != Volatile.Read(ref meetingPageLearningEnabled)) return;
                // Give a clear 5–10 second turn priority over a long, potentially mixed segment.
                var ordered = group.OrderByDescending(line => labels[line.Id].ReliableName)
                    .ThenByDescending(line => line.LocalEndMs - line.LocalStartMs is >= 5000 and <= 10000)
                    .ThenByDescending(line => line.LocalEndMs - line.LocalStartMs)
                    .DistinctBy(line => labels[line.Id].TurnStartMs).ToArray();
                var line = ordered[0];
                if (Request(line) is not { } request) continue;
                var label = labels[line.Id];
                var other = label.ReliableName
                    ? ordered.Skip(1).FirstOrDefault(turn => labels[turn.Id].ReliableName)
                    : label.CorroboratingLineId is { } id ? eligible.GetValueOrDefault(id) : null;
                var expected = group.Select(turn => turn.PersonId).OfType<Guid>().Distinct().ToArray();
                if (expected.Length > 1) continue;
                // Make exactly one decision per name. Never shop for another pair on failure.
                enrolled |= await enrollment.EvaluateMeetingPageAsync(new(label.Name, request,
                    other is null ? null : Request(other), expected.Length == 1 ? expected[0] : null,
                    recording.Capture.StartedAt, recording.Capture.EndedAt, mode == 2)
                {
                    StillEnabled = () => mode == Volatile.Read(ref meetingPageLearningEnabled),
                    ReportConflict = () => Changed(recordingId, (mode == 1 ? "模拟判断 · " : "") +
                        "会议姓名与声音冲突，请到「人物 → 声纹学习记录」核对。")
                }, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Changed(recordingId, "会议页面姓名已保留，自动建档未全部完成：" + ex.Message);
        }
        finally
        {
            personAssignmentGate.Release();
            if (enrolled)
            {
                QueueHistoricalVoiceWork();
                Changed(recordingId, "已更新本机声纹学习记录，可在「人物」查看。");
            }
        }
    }
}
