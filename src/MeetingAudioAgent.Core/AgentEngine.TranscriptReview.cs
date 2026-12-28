using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    // Accessed only under personAssignmentGate. A token from another engine cannot undo an assignment.
    private TranscriptReviewCommit? lastTranscriptReview;

    // One eligibility check for the review checkbox and the authoritative write. A warning
    // prevents learning from the sentence, not correcting its speaker or undoing that correction.
    internal static string? TranscriptReviewLearningReason(Utterance line) =>
        line.IsOverlapping ? "重叠发言" : line.RecognitionWarning is not null ? "需先核对" :
        line.PossibleStereoEchoOfUtteranceId != null || line.FoldedEchoReference != null ? "需先核对回声" :
        line.TimingWarning != null || line.StartMs is not >= 0 || !(line.EndMs > line.StartMs) ||
        line.LocalStartMs is not >= 0 || !(line.LocalEndMs > line.LocalStartMs) ? "时间不可靠" :
        line.LocalEndMs - line.LocalStartMs < MinimumEnrollmentMs ? "不足 2.5 秒" : null;

    /// <summary>Validates the reviewed scope again on the authoritative transcript. Learning
    /// is an explicit subset of the assignments, never an expansion to the whole speaker.</summary>
    public async Task<PersonAssignmentResult> ConfirmTranscriptReviewAsync(Guid recordingId, IReadOnlySet<Guid> selectedLines,
        TranscriptAssignmentScope scope, IReadOnlySet<Guid> expectedTargets, Guid? personId, bool isLocked,
        IReadOnlySet<Guid> learnLineIds, CancellationToken ct = default, IReadOnlyList<Utterance>? expectedLines = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        ct = linked.Token;
        var seeds = selectedLines.ToHashSet();
        var expected = expectedTargets.ToHashSet();
        var learn = learnLineIds.ToHashSet();
        if (!Enum.IsDefined(scope) || seeds.Count == 0 || expected.Count == 0 || !learn.IsSubsetOf(expected)
            || (personId is null && learn.Count > 0))
            throw PersonAssignmentValidationError("请核对选中发言、目标人物和要学习的声音范围。");
        var snapshot = expectedLines?.Where(line => expected.Contains(line.Id)).ToDictionary(line => line.Id);
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (store.FindRecording(recordingId) is not { } recording || GetRecordingVisibility(recordingId) != RecordingVisibility.Library)
                throw PersonAssignmentValidationError("录音已变化，请重新打开转写。");
            if (personId.HasValue && !(await voice.GetPersonsAsync(ct).ConfigureAwait(false)).Any(p => p.Id == personId))
                throw PersonAssignmentValidationError("人物已变化，请重新选择。");
            var (raw, exclusions) = store.ReadTranscriptSpeech(recordingId);
            var projection = TranscriptSpeechProjection.Build(recording, store.GetChunks(recordingId), raw);
            var visible = new TranscriptSpeechFilter(exclusions).Visible(projection.Visible);
            var targets = TranscriptAssignmentTargets.Resolve(visible, seeds, scope, personId);
            if (targets.Warning is not null || !expected.SetEquals(targets.Ids)
                || !expected.IsSubsetOf(visible.Select(line => line.Id)))
                throw PersonAssignmentValidationError(targets.Warning ?? "声音组或显示范围已变化，请重新核对。");
            var selected = raw.Where(line => expected.Contains(line.Id)).ToArray();
            // The public transcript omits microphone filter evidence, so do not compare this hidden score.
            if (snapshot is not null && selected.Any(line => !snapshot.TryGetValue(line.Id, out var previous)
                    || line.MeetingSpeakerKey != previous.MeetingSpeakerKey
                    || !TranscriptReviewCommit.SameIdentity(line with { MicrophoneSelfScore = null }, previous with { MicrophoneSelfScore = null })))
                throw PersonAssignmentValidationError("发言或人物归属已变化，请刷新原文后重新核对。");

            var review = new TranscriptReviewCommit(recordingId, selected, learn);
            return await SaveConfirmedPersonAssignmentAsync(recordingId, selected, personId, isLocked, learn.Count != 0, ct,
                reconcileSources: true, review: review).ConfigureAwait(false);
        }
        finally { personAssignmentGate.Release(); }
    }

    /// <summary>Undo an explicit assignment in the open session. Existing samples are never
    /// deleted or unpaused. New, unchanged active samples can be paused, not erased.</summary>
    public async Task<string?> UndoTranscriptReviewAsync(Guid recordingId, Guid undoToken, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        ct = linked.Token;
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (lastTranscriptReview is not { } action || action.Token != undoToken || action.RecordingId != recordingId)
                throw PersonAssignmentValidationError("只能撤销本次运行中最近一次人物归属。");
            if (store.FindRecording(recordingId) is null || GetRecordingVisibility(recordingId) != RecordingVisibility.Library)
                throw PersonAssignmentValidationError("录音已变化，不能撤销此次归属。");
            var people = (await voice.GetPersonsAsync(ct).ConfigureAwait(false)).Select(person => person.Id).ToHashSet();
            if (action.Before.Values.Any(line => (line.PersonId is { } owner && !people.Contains(owner))
                || (line.AdvisoryPersonId is { } candidate && !people.Contains(candidate))))
                throw PersonAssignmentValidationError("原人物档案已删除或合并，无法恢复原归属。");

            ct.ThrowIfCancellationRequested();
            store.UndoTranscriptReview(action);
            lastTranscriptReview = null;
            store.InvalidateVoiceMatch(recordingId);
            NotifyVoiceAdvisoriesChanged(recordingId);
            var warnings = new List<string>();
            if (action.PriorSamplesAffected) warnings.Add("原归属的样本已复核或重建，未自动重新启用，请到人物页核对。");
            // The identity and voice databases are separate. After the identity commit finish sample
            // cleanup despite caller cancellation. The voice store checks the expected owner and state.
            foreach (var sample in action.Added)
            {
                try
                {
                    await voice.ReviewSampleAsync(sample, sample.PersonId, true, VoiceSampleInfo.AssignmentUndoneReason,
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    const string message = "部分新增样本已变化或未能暂停，请到人物页核对。";
                    if (!warnings.Contains(message)) warnings.Add(message);
                }
            }
            QueueHistoricalVoiceWork();
            Changed(recordingId);
            await WriteAutomaticExportsAsync(recordingId, ct).ConfigureAwait(false);
            return warnings.Count == 0 ? null : string.Concat(warnings);
        }
        finally { personAssignmentGate.Release(); }
    }
}
