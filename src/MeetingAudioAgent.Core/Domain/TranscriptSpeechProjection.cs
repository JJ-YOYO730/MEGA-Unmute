using MeetingAudioAgent.Core.Contracts;

namespace MeetingAudioAgent.Core.Domain;

internal sealed record TranscriptSpeechView(IReadOnlyList<Utterance> Visible, IReadOnlyList<Utterance> All,
    IReadOnlyList<AudioNonSpeechRange> NonSpeechRanges, string? Note, bool MicrophoneFilterApplied,
    IReadOnlyDictionary<Guid, MicrophoneReviewState> MicrophoneReview, string? MicrophoneFilterSafetyReason);

internal static class TranscriptSpeechProjection
{
    internal const float MicrophoneSelfFloor = 0.30f;
    // A low speaker-scope score alone needs at least as much speech on this turn as the 3 s evidence minimum.
    private const long MinimumLowScoreTurnMs = 3000;
    private const double MaximumHiddenVoiceFraction = 0.50;

    public static IReadOnlyDictionary<Guid, int> NumberUnclusteredSpeakers(IReadOnlyList<Utterance> ordered)
    {
        var numbers = new Dictionary<Guid, int>();
        var byScope = new Dictionary<string, int>(StringComparer.Ordinal);
        var used = new HashSet<int>();
        foreach (var line in ordered)
        {
            if (line.MeetingSpeakerNumber is not { } number || TranscriptSpeechFilter.ChunkSpeakerKey(line) is not { } scope)
                continue;
            byScope.TryAdd(scope, number);
            used.Add(number);
        }

        var next = 1;
        foreach (var line in ordered)
        {
            if (line.MeetingSpeakerNumber.HasValue || TranscriptSpeechFilter.ChunkSpeakerKey(line) is not { } scope) continue;
            if (!byScope.TryGetValue(scope, out var number))
            {
                while (used.Contains(next)) next++;
                number = next++;
                byScope.Add(scope, number);
            }
            numbers.Add(line.Id, number);
        }
        return numbers;
    }

    public static TranscriptSpeechView Build(Recording recording, IReadOnlyList<Chunk> chunks, IReadOnlyList<Utterance> raw)
    {
        var byId = chunks.ToDictionary(chunk => chunk.Id);
        Chunk? ChunkFor(Utterance line) => byId.GetValueOrDefault(line.ChunkId);
        var segments = chunks.GroupBy(chunk => chunk.SourceRecordingId ?? recording.Id).ToArray();
        var nonSpeech = AudioNonSpeechRanges.Join(segments.SelectMany(CombineLanes));
        var all = chunks.Any(chunk => chunk.Channel != AudioChannel.Mixed)
            ? raw.OrderBy(line => line.StartMs ?? ChunkFor(line)?.StartMs ?? long.MaxValue)
                .ThenBy(line => ChunkFor(line)?.Index ?? int.MaxValue).ThenBy(line => line.Index).ToArray()
            : raw.OrderBy(line => ChunkFor(line)?.Index ?? int.MaxValue).ThenBy(line => line.Index).ToArray();
        var speech = all.Where(line => !FallsInsideQuietAudio(line, ChunkFor(line))).ToArray();
        var speechByChunk = speech.ToLookup(line => line.ChunkId);
        var review = new Dictionary<Guid, MicrophoneReviewState>();
        var foldedEchoes = new HashSet<Guid>();
        var notes = new List<string>();
        if (recording.SpeechProcessingNote is { } note) notes.Add(note);

        var applied = false;
        string? safetyReason = null;
        var filterNotes = new List<string>();
        var speakerScopes = new Lazy<ILookup<string?, Utterance>>(() => all.ToLookup(TranscriptSpeechFilter.ChunkSpeakerKey));
        var switchedOff = recording.MicrophoneSelfOnlyRequested == false
            && chunks.Any(chunk => chunk.Channel == AudioChannel.Microphone);
        if (switchedOff) notes.Add("已关闭本场麦克风过滤，显示两路完整转写。");
        foreach (var segment in switchedOff ? Array.Empty<IGrouping<Guid, Chunk>>() : segments)
        {
            var microphone = segment.Where(chunk => chunk.Channel == AudioChannel.Microphone).ToArray();
            var computer = segment.Where(chunk => chunk.Channel == AudioChannel.Computer).ToArray();
            if (microphone.Length == 0) continue;
            var complete = computer.Length > 0 && segment.All(chunk => chunk.State == ChunkState.Completed);
            var self = complete && microphone.All(chunk => chunk.MicrophoneSelfPersonId == microphone[0].MicrophoneSelfPersonId)
                ? microphone[0].MicrophoneSelfPersonId : null;
            var micLines = microphone.SelectMany(chunk => speechByChunk[chunk.Id]).ToArray();
            var remoteLines = computer.SelectMany(chunk => speechByChunk[chunk.Id]).ToArray();
            var remote = remoteLines.Select(line => line.Id).ToHashSet();
            var remoteById = remoteLines.ToDictionary(line => line.Id);
            var overlaps = new Lazy<HashSet<Guid>>(() => OverlappingTurns(micLines.Concat(remoteLines)));
            var hidden = new List<Utterance>();
            bool CanHideOnLowScore(Utterance line) => !overlaps.Value.Contains(line.Id)
                && HasScoredTurn(line, byId[line.ChunkId], speakerScopes.Value);
            var hasEvidence = false;
            foreach (var line in micLines)
            {
                var manualEcho = line.ManualEchoOfUtteranceId is { } manual && remoteById.TryGetValue(manual, out var target)
                    && IsManualEchoPair(line, byId[line.ChunkId], target, byId[target.ChunkId]);
                if (complete && CanHide(line) && (manualEcho || line.IsVerifiedWeakEcho
                    && line.ConfirmedEchoOfUtteranceId is { } reference && remote.Contains(reference)))
                {
                    review.Add(line.Id, MicrophoneReviewState.Hidden);
                    foldedEchoes.Add(line.Id);
                    hasEvidence = true;
                }
                else if (line.PossibleStereoEchoOfUtteranceId is null && self is { } person
                    && ShouldHide(line, person, remote, CanHideOnLowScore))
                {
                    review.Add(line.Id, MicrophoneReviewState.Hidden);
                    hidden.Add(line);
                    hasEvidence = true;
                }
                else if (self is { } id && IsSelf(line, id)) hasEvidence = true;
                else if (line.ManualPersonId is null) review.Add(line.Id, MicrophoneReviewState.Unconfirmed);
            }
            if (hidden.Count > 0)
            {
                var quiet = AudioNonSpeechRanges.Join(AtRecordingTime(microphone).Select(range => range with { Kind = AudioNonSpeechKind.NearSilence }));
                if (VoicedDuration(hidden, quiet) > MaximumHiddenVoiceFraction * VoicedDuration(micLines.Where(line => !foldedEchoes.Contains(line.Id)), quiet))
                    safetyReason = "拟按麦克风过滤规则隐藏的发言时长超过一半，已保留这些发言。";
            }
            if (!complete) notes.Add("两路转写尚未完成。已收到的内容可在本机核对，两路完成后再归档。");
            else if (!hasEvidence) filterNotes.Add("本次未应用麦克风过滤，因为无法核实本人发言。已保留按原时间合并的两路转写。");
            else filterNotes.Add("已按原时间合并两路发言，未确认的麦克风发言已保留。");
            applied |= hasEvidence;
        }
        if (safetyReason is null) notes.AddRange(filterNotes);
        else
        {
            foreach (var id in review.Keys.Where(id => !foldedEchoes.Contains(id)).ToArray()) review[id] = MicrophoneReviewState.Unconfirmed;
            notes.Add(safetyReason);
            applied = foldedEchoes.Count > 0;
        }
        if (foldedEchoes.Count > 0) notes.Add($"已折叠 {foldedEchoes.Count} 条麦克风回声，可在「核对麦克风」试听和恢复。");
        if (speech.Length != all.Length)
            notes.Add("已从会话中排除长段静音或稳定背景声内的识别结果。原始时间和完整转写保留。");
        else if (nonSpeech.Count > 0 && speech.Length == 0)
            notes.Add("已识别长段静音或稳定背景声。暂无可用于纪要的发言。");

        var visible = review.Count == 0 ? speech : speech.Where(line => review.GetValueOrDefault(line.Id) != MicrophoneReviewState.Hidden).ToArray();
        return new(visible, all, nonSpeech,
            notes.Count == 0 ? null : string.Join(" ", notes.Distinct(StringComparer.Ordinal)), applied, review, safetyReason);
    }

    internal static bool FallsInsideQuietAudio(Utterance line, Chunk? chunk) =>
        line.EditedText is null && line.ManualPersonId is null && line.TimingWarning is null
        && !line.IsOverlapping && line.LocalStartMs is { } start && line.LocalEndMs is { } end && end > start
        && chunk?.NonSpeechRanges?.Any(range => start >= range.StartMs && end <= range.EndMs) == true;

    internal static bool IsManualEchoPair(Utterance mic, Chunk left, Utterance playback, Chunk right) =>
        mic.ChunkId == left.Id && playback.ChunkId == right.Id && left.Channel == AudioChannel.Microphone && right.Channel == AudioChannel.Computer
        && mic.RecordingId == playback.RecordingId && left.RecordingId == mic.RecordingId && right.RecordingId == mic.RecordingId
        && left.SourceRecordingId == right.SourceRecordingId && left.StartSample == right.StartSample && left.SampleCount == right.SampleCount
        && left.SampleRate == 16_000 && right.SampleRate == left.SampleRate && left.State == ChunkState.Completed && right.State == ChunkState.Completed
        && mic.TimingWarning is null && playback.TimingWarning is null && mic.LocalStartMs >= 0 && playback.LocalStartMs >= 0
        && mic.LocalEndMs <= left.DurationMs && playback.LocalEndMs <= right.DurationMs
        && mic.LocalEndMs > mic.LocalStartMs && playback.LocalEndMs > playback.LocalStartMs
        && mic.LocalStartMs < playback.LocalEndMs && playback.LocalStartMs < mic.LocalEndMs;

    internal static bool CanEditEchoDecision(Utterance line) => !line.IsLocked && !line.ExplicitlyClearedIdentity
        && line.ManualPersonId is null && line.EditedText is null;

    private static bool CanHide(Utterance line) => !line.MicrophoneFilterRestored && CanEditEchoDecision(line);

    private static bool ShouldHide(Utterance line, Guid self, HashSet<Guid> computer, Func<Utterance, bool> canHideOnLowScore) =>
        CanHide(line)
        && (line.ConfirmedEchoOfUtteranceId is { } echo && computer.Contains(echo)
            || !line.IsOverlapping && line.TimingWarning is null && line.SuggestedPersonId != self
            && line.MicrophoneSelfScore is { } score && float.IsFinite(score)
            && (score < MicrophoneSelfFloor && canHideOnLowScore(line) || line.VerifiedMicrophonePersonId is { } other
                && other != self && line.SuggestedPersonId == other && line.RejectedVoicePersonIds?.Contains(other) != true));

    internal static bool IsSelf(Utterance line, Guid self) => line.ManualPersonId is { } manual ? manual == self
        : line.VerifiedMicrophonePersonId == self && line.SuggestedPersonId == self;

    private static bool HasScoredTurn(Utterance line, Chunk chunk, ILookup<string?, Utterance> speakerScopes)
    {
        // Stored scores prove coverage by a requested range. Older transcripts can include ranges beyond the model's input cap.
        if (!AgentEngine.HasReliableVoiceRange(line, chunk.DurationMs) ||
            line.LocalEndMs - line.LocalStartMs < MinimumLowScoreTurnMs || !(line.EndMs > line.StartMs) ||
            TranscriptSpeechFilter.ChunkSpeakerKey(line) is not { } scope) return false;
        var ranges = AgentEngine.ConfirmedVoiceRanges(speakerScopes[scope], chunk.DurationMs);
        var priorMs = ranges.Where(range => range.EndMs <= line.LocalStartMs).Sum(range => range.EndMs - range.StartMs);
        return ranges.Any(range => line.LocalStartMs >= range.StartMs && line.LocalEndMs <= range.EndMs
            && priorMs + line.LocalEndMs - range.StartMs <= VoiceMatchRequest.MaximumScoredVoiceMs);
    }

    internal static HashSet<Guid> OverlappingTurns(IEnumerable<Utterance> lines)
    {
        var overlapping = new HashSet<Guid>();
        Utterance? furthest = null;
        foreach (var line in lines.Where(line => line.EndMs > line.StartMs).OrderBy(line => line.StartMs))
        {
            if (furthest is not null && line.StartMs < furthest.EndMs)
            {
                overlapping.Add(furthest.Id);
                overlapping.Add(line.Id);
            }
            if (furthest is null || line.EndMs > furthest.EndMs) furthest = line;
        }
        return overlapping;
    }

    private static long VoicedDuration(IEnumerable<Utterance> lines, IReadOnlyList<AudioNonSpeechRange> quiet)
    {
        var union = AudioNonSpeechRanges.Join(lines.Where(line => line.EndMs > line.StartMs)
            .Select(line => new AudioNonSpeechRange(line.StartMs!.Value, line.EndMs!.Value, AudioNonSpeechKind.NearSilence)));
        return union.Sum(range => range.EndMs - range.StartMs)
            - AudioNonSpeechRanges.Intersect(union, quiet).Sum(range => range.EndMs - range.StartMs);
    }

    private static IReadOnlyList<AudioNonSpeechRange> AtRecordingTime(IEnumerable<Chunk> lane) =>
        AudioNonSpeechRanges.Join(lane.SelectMany(chunk => (chunk.NonSpeechRanges ?? []).Select(range =>
            range with { StartMs = range.StartMs + chunk.StartMs, EndMs = range.EndMs + chunk.StartMs })));

    private static IReadOnlyList<AudioNonSpeechRange> CombineLanes(IEnumerable<Chunk> segment)
    {
        var tracks = segment.ToLookup(chunk => chunk.Channel);
        var mixed = AtRecordingTime(tracks[AudioChannel.Mixed]);
        var microphone = AtRecordingTime(tracks[AudioChannel.Microphone]);
        var computer = AtRecordingTime(tracks[AudioChannel.Computer]);
        return AudioNonSpeechRanges.Join(mixed.Concat(AudioNonSpeechRanges.Intersect(microphone, computer)));
    }
}
