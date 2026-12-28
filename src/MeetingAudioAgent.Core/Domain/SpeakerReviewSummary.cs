namespace MeetingAudioAgent.Core.Domain;

internal enum SpeakerReviewKind { Manual, Voice, Inherited, Page, Candidate, Conflict, Unknown }
internal sealed record SpeakerReviewMatch(Guid? PersonId, string Name, string Reason);

// All fields live only on the current review document. In particular, a suggested choice
// below is never written back, submitted to the model or used as a voice enrollment.
internal sealed record SpeakerReviewSummary(string Evidence, string? Detail, IReadOnlySet<Guid> Conflicts,
    IReadOnlyDictionary<Guid, SpeakerReviewMatch> Matches)
{
    internal SpeakerReviewKind Kind(Utterance line) => line switch
    {
        { ManualPersonId: not null } => SpeakerReviewKind.Manual,
        _ when Conflicts.Contains(line.Id) => SpeakerReviewKind.Conflict,
        { MeetingPageSpeakerName: not null } => SpeakerReviewKind.Page,
        { VoiceRecheckPending: true } => SpeakerReviewKind.Unknown,
        { IdentitySource: IdentitySource.GroupInherited, PersonId: not null } => SpeakerReviewKind.Inherited,
        { PersonId: not null } => SpeakerReviewKind.Voice,
        _ when Matches.ContainsKey(line.Id) || line.MeetingPageSuggestion != null ||
            line.AdvisoryPersonId.HasValue => SpeakerReviewKind.Candidate,
        _ => SpeakerReviewKind.Unknown
    };

    internal static SpeakerReviewSummary Build(Recording recording, IReadOnlyList<Chunk> chunks,
        IReadOnlyList<Utterance> lines, IReadOnlyDictionary<Guid, string> people,
        IReadOnlySet<Guid> conflicts, bool dingTalk, bool others, MergedPageReview? merged)
    {
        var evidence = ExplainPage(recording, chunks, lines, dingTalk, others, merged);
        var notes = new List<string>();
        if (conflicts.Count > 0) notes.Add("姓名与声道、分组或已核对的人物信息冲突，已跳过相关页面标注。");
        if (lines.Any(l => l.VoiceRecheckPending)) notes.Add("部分发言的声纹还在等待重新比对。");
        if (lines.Any(l => l.IsOverlapping && l.PersonId == null))
            notes.Add("多人同时发言的句子需要回听核对。");
        if (lines.Count > 0 && people.Count == 0) notes.Add("本机还没有人物档案，可在标记时新建。");
        var wrongOutput = merged?.WrongOutput;
        if (recording.Capture?.DingTalkSpeakerSamples is { } frames && frames.Any(s => s.WrongOutputUntilMs > 0))
            wrongOutput = DingTalkSpeakerAlignment.WrongOutputLines(frames, lines.OrderBy(l => l.StartMs));
        if (wrongOutput is { Count: > 0 }) notes.Add("部分发言期间录音设备与会议输出不一致，已跳过相关页面姓名和同组推荐。");
        return new(evidence, notes.Count == 0 ? null : string.Join(" ", notes), conflicts,
            Recommend(chunks, lines, people, conflicts, wrongOutput));
    }

    private static string ExplainPage(Recording recording, IReadOnlyList<Chunk> chunks, IReadOnlyList<Utterance> lines,
        bool dingTalk, bool others, MergedPageReview? merged)
    {
        if (recording.MergedPageCandidatesRevoked || recording.Capture?.MeetingPageSpeakerLabelsRevoked == true)
            return "本场已撤销页面姓名标注。";
        if (recording.SegmentRecordingIds is { Count: > 0 } parts)
        {
            if (!dingTalk && !others) return "当前已关闭会议页面标注，未使用原分段姓名。";
            if (merged is not { Available: > 0 }) return "合并录音缺少可用的原分段姓名记录。已移除或已撤销的来源不会参与核对。";
            if (merged.Mapped == 0) return "原分段的姓名来源未启用，或时间和音频无法核实，已跳过页面候选。";
            return $"已核对 {merged.Mapped}/{parts.Count} 个原分段的姓名与时间。合并录音中的页面姓名仅供核对，不进入纪要或自动学习。";
        }
        if (recording.Capture is null) return "未找到本场的会议页面采集信息，可通过声纹或人工核对发言人。";
        if (!recording.Capture.HasPageNames && recording.Capture.DingTalkSpeakerSamples?.Any(s => s.WrongOutputUntilMs > 0) == true)
            return "检测到会议输出设备不匹配，未保留可用于标注的页面姓名。";
        if (recording.Capture.DingTalkSpeakerSamples is not { Count: > 1 } frames)
        {
            var reason = recording.Capture.SpeakerPageIssue switch
            {
                PageSamplingIssue.DisabledAtStop => "录音结束时，会议页面标注已关闭。",
                PageSamplingIssue.NoReader => "本场未接入会议页面。请确认录音时已检测到钉钉、企业微信或飞书会议。",
                PageSamplingIssue.NoObservation => "录音结束前未完成一次有效的页面读取。",
                PageSamplingIssue.WindowUnavailable => "未能读取会议窗口。下次录音时请保持会议页面可见。",
                PageSamplingIssue.NoName => "会议页面可读，但没有识别到发言人姓名。",
                PageSamplingIssue.Filtered => "读到了姓名，但未通过发言状态、时间或声道核对。",
                _ when recording.Capture.DingTalkSpeakerSamples?.Count == 1 => "只有一次会议页面记录，无法确认发言时段。",
                _ => "未保存足够的会议页面姓名记录。录音时的开关状态或窗口可读性无法从现有记录判断。"
            };
            return dingTalk || others ? reason : reason + " 当前已关闭会议页面标注。";
        }
        if (!dingTalk && !others) return "当前已关闭会议页面标注。可在「设置 → 录音」中开启。";
        var providers = frames.Where(f => f.Available && f.Name != null &&
            (f.Provider == MeetingPageProvider.DingTalk ? dingTalk : others)).Select(f => f.Provider).Distinct().Select(p => p switch
        {
            MeetingPageProvider.DingTalk => "钉钉", MeetingPageProvider.WeCom => "企业微信",
            MeetingPageProvider.Feishu => "飞书", _ => "会议"
        }).ToArray();
        if (providers.Length == 0) return "已启用的平台没有可用姓名记录，请核对录音设置。";
        var prefix = $"已读取{string.Join("、", providers)}的页面姓名。";
        if (lines.Count == 0) return prefix + "当前没有可核对的转写。";
        if (lines.All(l => l.PersonId.HasValue || l.IsLocked || l.ExplicitlyClearedIdentity))
            return prefix + "已有归属、锁定或手动清空的发言会保留原状态。";
        if (chunks.All(c => c.MeetingStereoActivity is null && c.DingTalkLaneSilence is null))
            return prefix + "缺少可验证的声道信息，无法将姓名分配到具体发言。";
        return prefix + (lines.Any(l => l.MeetingPageSpeakerName != null || l.MeetingPageSuggestion != null)
            ? "页面姓名按本场的发言时间与声道匹配，候选需试听核对。"
            : "未找到时间、声道和姓名同时吻合的发言。");
    }

    private static bool Eligible(Utterance line) => line is
    {
        IdentitySource: IdentitySource.Unknown, PersonId: null, IsLocked: false, ExplicitlyClearedIdentity: false,
        VoiceRecheckPending: false, IsOverlapping: false, TimingWarning: null, RecognitionWarning: null,
        VerifiedMicrophonePersonId: null, MeetingMatchedPersonId: null, FoldedEchoReference: null,
        PossibleStereoEchoOfUtteranceId: null, RejectedVoicePersonIds: not { Count: > 0 },
        MeetingPageSpeakerName: null, StartMs: >= 0
    } && line.EndMs > line.StartMs;

    private static Dictionary<Guid, SpeakerReviewMatch> Recommend(IReadOnlyList<Chunk> chunks,
        IReadOnlyList<Utterance> lines, IReadOnlyDictionary<Guid, string> people, IReadOnlySet<Guid> conflicts,
        IReadOnlySet<Guid>? wrongOutput)
    {
        var result = new Dictionary<Guid, SpeakerReviewMatch>();
        if (!lines.Any(l => l.ManualPersonId.HasValue || l.MeetingPageSuggestion != null || l.AdvisoryPersonId.HasValue))
            return result;
        var overlaps = TranscriptSpeechProjection.OverlappingTurns(lines);
        var names = people.ToLookup(x => x.Value.Trim(), x => x.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            if (!Eligible(line) || conflicts.Contains(line.Id) || overlaps.Contains(line.Id)) continue;
            if (line.MeetingPageSuggestion is { } page)
            {
                var ids = names[page.Name.Trim()].Take(2).ToArray();
                if (ids.Length > 1 || page.Name.Length is 0 or > 80 ||
                    line.AdvisoryPersonId is { } hint && (ids.Length != 1 || ids[0] != hint)) continue;
                result[line.Id] = new(ids.Length == 1 ? ids[0] : null, page.Name, page.Source + "候选");
            }
            else if (line.AdvisoryPersonId is { } id && people.TryGetValue(id, out var name) && names[name.Trim()].Count() == 1)
                result[line.Id] = new(id, name, "声纹候选");
        }

        if (!lines.Any(l => l.ManualPersonId != null)) return result;
        var byChunk = chunks.ToDictionary(c => c.Id);
        var groups = lines.Where(l => !string.IsNullOrWhiteSpace(l.MeetingSpeakerKey))
            .GroupBy(l => MeetingPageConflicts.GroupKey(l, byChunk));
        foreach (var group in groups)
        {
            if (group.Key.Meeting == null || group.FirstOrDefault(l => l.ManualPersonId.HasValue)?.ManualPersonId is not { } id)
                continue;
            if (!people.TryGetValue(id, out var name) || names[name.Trim()].Count() != 1 ||
                group.Any(l => conflicts.Contains(l.Id) || l.PersonId is { } p && p != id ||
                    l.VerifiedMicrophonePersonId is { } v && v != id || l.AdvisoryPersonId is { } a && a != id ||
                    l.MeetingMatchedPersonId is { } m && m != id || l.RejectedVoicePersonIds?.Contains(id) == true ||
                    (l.MeetingPageSpeakerName ?? l.MeetingPageSuggestion?.Name) is { } n &&
                    !string.Equals(n.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var line in group) result.Remove(line.Id);
                continue;
            }
            // Contradictions anywhere in the meeting group block the hint. Positive evidence
            // must still be a nearby clean confirmation of this exact local ASR speaker.
            foreach (var local in group.Where(l => !string.IsNullOrWhiteSpace(l.RawSpeakerId)).GroupBy(l => (l.ChunkId, l.RawSpeakerId)))
            {
                var confirmed = local.Where(l => wrongOutput?.Contains(l.Id) != true &&
                    l is { IdentitySource: IdentitySource.Manual, ManualPersonId: not null,
                    IsOverlapping: false, TimingWarning: null, RecognitionWarning: null, StartMs: >= 0,
                    PossibleStereoEchoOfUtteranceId: null, FoldedEchoReference: null, VoiceRecheckPending: false } &&
                    l.EndMs > l.StartMs && !overlaps.Contains(l.Id)).OrderBy(l => l.StartMs).ToArray();
                if (confirmed.Length == 0) continue;
                int next = 0;
                foreach (var line in local.Where(l => Eligible(l) && !overlaps.Contains(l.Id) &&
                    wrongOutput?.Contains(l.Id) != true).OrderBy(l => l.StartMs))
                {
                    while (next < confirmed.Length && confirmed[next].EndMs < line.StartMs - 30000) next++;
                    if (next < confirmed.Length && confirmed[next].StartMs <= line.EndMs + 30000 &&
                        line.MeetingPageSuggestion == null && line.AdvisoryPersonId == null)
                        result.TryAdd(line.Id, new(id, name, "同片段、同声音组的邻近发言已人工确认"));
                }
            }
        }
        return result;
    }
}
