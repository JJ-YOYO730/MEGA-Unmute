using System.Security.Cryptography;
using System.Text.Json;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core;

public sealed record SpeakerReviewCard(Guid UtteranceId, string Speaker, long StartMs, long EndMs)
{
    public int LineCount { get; init; }
    public string NoiseScopeToken { get; init; } = "";
}

public sealed partial class AgentEngine
{
    private const long SpeakerReviewPreviewMs = 5000;
    private sealed record SpeakerReviewGroup(SpeakerReviewCard Card, Utterance[] Lines);

    public IReadOnlyList<SpeakerReviewCard> GetSpeakerReviewCards(Guid recordingId) =>
        GetSpeakerReviewCards(recordingId, includeAll: false);

    public IReadOnlyList<SpeakerReviewCard> GetSpeakerReviewCards(Guid recordingId, bool includeAll)
    {
        var groups = BuildSpeakerReviewGroups(recordingId);
        return (includeAll ? groups : groups.Take(5)).Select(group => group.Card).ToArray();
    }

    public async Task<PersonAssignmentResult> ConfirmSpeakerReviewAsync(Guid recordingId, Guid utteranceId, Guid? personId,
        string? newName = null, CancellationToken ct = default)
    {
        var creatingPerson = !string.IsNullOrWhiteSpace(newName);
        if (personId.HasValue == creatingPerson)
            throw new ArgumentException("请选择一个人物或填写新姓名。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        ct = linked.Token;
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var group = BuildSpeakerReviewGroups(recordingId).FirstOrDefault(group => group.Card.UtteranceId == utteranceId)
                ?? throw new InvalidOperationException("发言人的状态已更新，请刷新认人卡。");
            var people = await voice.GetPersonsAsync(ct).ConfigureAwait(false);
            if (personId.HasValue && !people.Any(person => person.Id == personId))
                throw new InvalidOperationException("所选人物已变更，请重新选择。");
            var confirmed = personId ?? (await voice.CreatePersonAsync(newName!.Trim(), ct).ConfigureAwait(false)).Id;
            var source = group.Lines.Single(line => line.Id == group.Card.UtteranceId);
            var start = source.LocalStartMs!.Value;
            var clip = new Contracts.TimeRange(start, start + group.Card.EndMs - group.Card.StartMs);
            return await SaveConfirmedPersonAssignmentAsync(recordingId, group.Lines, confirmed, isLocked: true, learnVoice: true, ct,
                new Dictionary<Guid, Contracts.TimeRange> { [source.Id] = clip }, "speaker-card-preview")
                .ConfigureAwait(false);
        }
        finally { personAssignmentGate.Release(); }
    }

    public async Task<int> MarkSpeakerReviewNoiseAsync(Guid recordingId, Guid utteranceId, string expectedScopeToken,
        CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        ct = linked.Token;
        int count;
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var group = BuildSpeakerReviewGroups(recordingId).FirstOrDefault(group => group.Card.UtteranceId == utteranceId)
                ?? throw new InvalidOperationException("发言人的状态已更新，请刷新认人卡。");
            if (!string.Equals(group.Card.NoiseScopeToken, expectedScopeToken, StringComparison.Ordinal))
                throw new InvalidOperationException("发言人的范围已更新，请刷新认人卡。");
            var ids = group.Lines.Select(line => line.Id).ToHashSet();
            if (!store.SaveMeetingNoise(recordingId, ids))
                throw new InvalidOperationException("发言人的状态已更新，请刷新认人卡。");
            count = ids.Count;
        }
        finally { personAssignmentGate.Release(); }
        await PublishMeetingNoiseChangeAsync(recordingId, reconcileSources: true, ct).ConfigureAwait(false);
        return count;
    }

    private IReadOnlyList<SpeakerReviewGroup> BuildSpeakerReviewGroups(Guid recordingId)
    {
        if (store.FindRecording(recordingId) is not { } recording) return [];
        EnsureRecordingVisible(recordingId);
        if (recording.State != RecordingState.Completed || recording.AudioRetiredAtUtc.HasValue) return [];
        var chunks = store.GetChunks(recordingId);
        var (raw, exclusions) = store.ReadTranscriptSpeech(recordingId);
        var projection = TranscriptSpeechProjection.Build(recording, chunks, raw);
        var visibleLines = new TranscriptSpeechFilter(exclusions).Visible(projection.Visible);
        var pageLabels = GetMeetingPageLabels(recording, chunks, visibleLines, projection.Visible);
        var visible = visibleLines.Where(line => !pageLabels.ContainsKey(line.Id)).Select(line => line.Id).ToHashSet();
        var byChunk = raw.ToLookup(line => line.ChunkId);
        var available = chunks.Where(chunk => chunk.State == ChunkState.Completed && chunk.Sha256.Length == 64
            && File.Exists(chunk.WavPath)).ToDictionary(chunk => chunk.Id);
        var numbered = TranscriptSpeechProjection.NumberUnclusteredSpeakers(projection.All);
        var cards = new List<SpeakerReviewGroup>();
        foreach (var group in raw.GroupBy(line => line.MeetingSpeakerKey ?? TranscriptSpeechFilter.ChunkSpeakerKey(line)))
        {
            if (group.Key is null || group.Any(line => !PersonIdentitySuggestions.IsUnnamed(line))) continue;
            var lines = group.Where(line => visible.Contains(line.Id) && !line.IsOverlapping).ToArray();
            var clip = lines.Where(line => line.StartMs is >= 0 && line.EndMs > line.StartMs
                    && line.RecognitionWarning is null && available.ContainsKey(line.ChunkId))
                .OrderByDescending(line => Math.Min(SpeakerReviewPreviewMs, (line.EndMs - line.StartMs)!.Value))
                .ThenBy(line => line.StartMs)
                .FirstOrDefault(line => EnrollmentRanges([line], byChunk[line.ChunkId].ToArray(), raw, available[line.ChunkId]).Count > 0);
            if (clip is null) continue;
            var key = clip.MeetingSpeakerNumber ?? numbered.GetValueOrDefault(clip.Id);
            var speaker = key > 0 ? $"说话人 {key}" : $"片段 {available[clip.ChunkId].Index + 1} · 说话人 {clip.RawSpeakerId}";
            cards.Add(new(new(clip.Id, speaker, clip.StartMs!.Value,
                Math.Min(clip.EndMs!.Value, clip.StartMs.Value + SpeakerReviewPreviewMs))
            {
                LineCount = lines.Length,
                NoiseScopeToken = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(lines.Select(line => line.Id).Order())))
            }, lines));
        }
        return cards.OrderByDescending(group => group.Card.EndMs - group.Card.StartMs).ThenBy(group => group.Card.StartMs).ToArray();
    }
}
