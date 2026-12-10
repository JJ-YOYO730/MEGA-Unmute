using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core;

public enum TranscriptAssignmentScope { SelectedLines, ChunkSpeaker, MeetingSpeaker }

public sealed record TranscriptAssignmentTargets(Guid[] Ids, int GroupCount, string? Warning = null)
{
    public static TranscriptAssignmentScope DefaultScope(Utterance line, bool multipleChunks, bool microphoneReview)
    {
        if (microphoneReview || !Eligible(line, null)) return TranscriptAssignmentScope.SelectedLines;
        if (Group(line, TranscriptAssignmentScope.MeetingSpeaker) is null) return TranscriptAssignmentScope.SelectedLines;
        return multipleChunks || TranscriptSpeechFilter.ChunkSpeakerKey(line) is null
            ? TranscriptAssignmentScope.MeetingSpeaker : TranscriptAssignmentScope.ChunkSpeaker;
    }

    public static TranscriptAssignmentTargets Resolve(IReadOnlyList<Utterance> visible, IReadOnlySet<Guid> selection,
        TranscriptAssignmentScope scope, Guid? person) => Resolve(visible, selection, scope, person, meetingNoise: false);

    public static TranscriptAssignmentTargets ResolveMeetingNoise(IReadOnlyList<Utterance> visible, IReadOnlySet<Guid> selection,
        TranscriptAssignmentScope scope) => Resolve(visible, selection, scope, person: null, meetingNoise: true);

    private static TranscriptAssignmentTargets Resolve(IReadOnlyList<Utterance> visible, IReadOnlySet<Guid> selection,
        TranscriptAssignmentScope scope, Guid? person, bool meetingNoise)
    {
        if (selection.Count == 0) return new([], 0, "请先选中一句转写文字。");
        // One explicitly selected sentence can correct a locked identity or a reviewed microphone line.
        if (!meetingNoise && scope == TranscriptAssignmentScope.SelectedLines && selection.Count == 1) return new([selection.Single()], 0);
        var anchors = visible.Where(line => selection.Contains(line.Id)).ToArray();
        if (anchors.Length != selection.Count) return new([], 0, "所选发言已隐藏或发生变化，请重新选择。");
        if (scope == TranscriptAssignmentScope.SelectedLines)
        {
            var ids = anchors.Where(line => meetingNoise || Eligible(line, person)).Select(line => line.Id).ToArray();
            return ids.Length > 0 ? new(ids, 0) : new([], 0, "所选发言需要逐句确认。");
        }
        if (!meetingNoise && scope == TranscriptAssignmentScope.MeetingSpeaker && person is null)
            return new([], 0, "请选择人物。按住 Ctrl 可选中多个声音组。");
        var groups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in anchors)
        {
            if (Group(line, scope) is not { } group) return new([], 0, "这句缺少声音组信息，请使用“选中的句子”。");
            if (!Eligible(line, person)) return new([], 0, "已锁定、人工处理或需核对的发言，请逐句确认。");
            groups.Add(group);
        }
        return new(visible.Where(line => Eligible(line, person) && Group(line, scope) is { } group && groups.Contains(group))
            .Select(line => line.Id).ToArray(), groups.Count);
    }

    private static string? Group(Utterance line, TranscriptAssignmentScope scope) =>
        scope == TranscriptAssignmentScope.MeetingSpeaker && !string.IsNullOrWhiteSpace(line.MeetingSpeakerKey)
            ? line.MeetingSpeakerKey : TranscriptSpeechFilter.ChunkSpeakerKey(line);

    private static bool Eligible(Utterance line, Guid? person) =>
        !line.IsLocked && !line.ExplicitlyClearedIdentity && !line.IsOverlapping && line.RecognitionWarning is null
        && line.ManualPersonId is null && line.IdentitySource != IdentitySource.Manual
        && (person is null || line.RejectedVoicePersonIds?.Contains(person.Value) != true);
}

public sealed partial class AgentEngine
{
    public async Task<PersonAssignmentResult> ConfirmTranscriptGroupsAsync(Guid recordingId, IReadOnlySet<Guid> selectedLines,
        TranscriptAssignmentScope scope, IReadOnlySet<Guid> expectedTargets, Guid? personId, bool isLocked, bool learnVoice,
        bool reconcileSources, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        ct = linked.Token;
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (scope == TranscriptAssignmentScope.SelectedLines && selectedLines.Count < 2)
                throw PersonAssignmentValidationError("请使用单句确认。");
            if (store.FindRecording(recordingId) is not { } recording || GetRecordingVisibility(recordingId) != RecordingVisibility.Library)
                throw PersonAssignmentValidationError("录音已变化，请重新打开转写。");
            if (personId.HasValue && !(await voice.GetPersonsAsync(ct).ConfigureAwait(false)).Any(p => p.Id == personId))
                throw PersonAssignmentValidationError("人物已变化，请重新选择。");
            var (raw, exclusions) = store.ReadTranscriptSpeech(recordingId);
            var speech = TranscriptSpeechProjection.Build(recording, store.GetChunks(recordingId), raw);
            var visible = new TranscriptSpeechFilter(exclusions).Visible(speech.Visible);
            var targets = TranscriptAssignmentTargets.Resolve(visible, selectedLines, scope, personId);
            if (targets.Warning is not null || targets.Ids.Length == 0 || !expectedTargets.SetEquals(targets.Ids))
                throw PersonAssignmentValidationError(targets.Warning ?? "声音组已变化，请重新确认作用范围。");
            var selected = raw.Where(line => expectedTargets.Contains(line.Id)).ToArray();
            return await SaveConfirmedPersonAssignmentAsync(recordingId, selected, personId, isLocked, learnVoice, ct, null,
                "manual-lines", reconcileSources).ConfigureAwait(false);
        }
        finally { personAssignmentGate.Release(); }
    }
}
