namespace MeetingAudioAgent.Core.Domain;

// Short, verified quiet windows for each lane of the original stereo audio. Times are chunk-relative.
internal sealed record DingTalkLaneSilence(IReadOnlyList<AudioNonSpeechRange> Microphone,
    IReadOnlyList<AudioNonSpeechRange> Computer);

internal sealed record MeetingPageSpeakerLabel(string Name, MeetingPageProvider Provider, bool ReliableName)
{
    internal MeetingPageSuggestionKind? Suggestion { get; init; }
    internal MeetingNameEvidence Evidence { get; init; }
    internal long TurnStartMs { get; init; }
    internal AudioChannel Lane { get; init; }
    internal Guid? CorroboratingLineId { get; init; }
    internal bool StereoSupported { get; init; }
    internal bool ConflictingSpeaker { get; init; }
    internal MeetingNameConfidence Confidence => ConflictingSpeaker || Suggestion.HasValue ? MeetingNameConfidence.Low
        : ReliableName || CorroboratingLineId.HasValue ? MeetingNameConfidence.High
        : StereoSupported || Evidence != MeetingNameEvidence.None ? MeetingNameConfidence.Medium : MeetingNameConfidence.Low;

    internal string Source => Provider switch
    {
        MeetingPageProvider.WeCom => "企业微信会议",
        MeetingPageProvider.Feishu => "飞书会议",
        _ => DingTalkSpeakerAlignment.SourceName
    };

    internal Utterance Apply(Utterance line) => Suggestion is { } kind
        ? line with { MeetingPageSuggestion = new(Name, Source, kind) }
        : line with
        {
            MeetingPageSuggestion = null,
            DingTalkSpeakerName = Provider == MeetingPageProvider.DingTalk ? Name : null,
            MeetingPageSpeakerName = Name,
            MeetingPageSpeakerSource = Source,
            MeetingPageSpeakerReliable = ReliableName,
            MeetingPageStereoSupported = StereoSupported,
            MeetingPageConfidence = Confidence
        };
}

internal static partial class DingTalkSpeakerAlignment
{
    internal const string SourceName = "钉钉会议";
    private const int MaximumSampleGapMs = 950;
    private const int PlausibleAppearanceLagMs = 2600;
    private const int MeetingPageAppearanceLagMs = 1700;
    private const int LeadingToleranceMs = 200;
    private const int MinimumStableCueMs = 220;
    private const int MaximumTurnGapMs = 500;
    private const int MaximumSamples = 100_000;
    internal const int MinimumPageVoiceDurationMs = 3_000;
    internal const string CorroboratedOcrSuffix = ":corroborated-ocr";

    internal static IReadOnlyList<DingTalkSpeakerSample>? Normalize(IReadOnlyList<DingTalkSpeakerSample>? samples, long durationMs)
    {
        if (samples is not { Count: > 0 and <= MaximumSamples }) return null;
        var sorted = samples.Where(sample => sample is not null && sample.AtMs >= 0 && sample.AtMs <= durationMs)
            .GroupBy(sample => sample.AtMs).OrderBy(group => group.Key).Select(group =>
            {
                var first = group.First();
                // A status boundary wins even if a poll shares this timestamp.
                var until = group.Count() == 1 ? first.WrongOutputUntilMs : group.Max(sample => sample.WrongOutputUntilMs);
                if (until > group.Key && group.Key < durationMs)
                    return new DingTalkSpeakerSample(group.Key, false, null) { WrongOutputUntilMs = Math.Min(durationMs, until) };
                var name = first.Name?.Trim();
                return !first.Available || !Enum.IsDefined(first.Provider) || name is { Length: > 96 } || name?.Any(char.IsControl) == true
                    || IsWeComShareFrame(first) || group.Any(sample => sample != first)
                    ? new DingTalkSpeakerSample(group.Key, false, null)
                    : first with
                    {
                        Name = string.IsNullOrEmpty(name) ? null : name,
                        ReliableName = !string.IsNullOrEmpty(name) && first.ReliableName,
                        NameEvidence = !string.IsNullOrEmpty(name) && Enum.IsDefined(first.NameEvidence)
                            ? first.NameEvidence : MeetingNameEvidence.None,
                        LaneHint = first.LaneHint is AudioChannel.Microphone or AudioChannel.Computer ? first.LaneHint : null
                    };
            }).ToArray();
        return KeepNamesOrMismatches(sorted);
    }

    // When every name was rejected keep only anonymous device intervals. They
    // still veto group suggestions but cannot supply a name or a learning sample.
    internal static IReadOnlyList<DingTalkSpeakerSample>? KeepNamesOrMismatches(IReadOnlyList<DingTalkSpeakerSample> samples)
    {
        if (samples.Any(s => s.Name is not null)) return samples;
        var intervals = samples.Where(s => s.WrongOutputUntilMs > s.AtMs)
            .Select(s => new DingTalkSpeakerSample(s.AtMs, false, null) { WrongOutputUntilMs = s.WrongOutputUntilMs })
            .ToArray();
        return intervals.Length > 0 ? intervals : null;
    }

    internal static IReadOnlyDictionary<Guid, string> Align(Recording recording, IReadOnlyList<Chunk> chunks,
        IReadOnlyList<Utterance> lines) => AlignDetailed(recording, chunks, lines)
        .ToDictionary(pair => pair.Key, pair => pair.Value.Name);

    internal static bool HasResolvedVoice(Utterance line) => line.PersonId.HasValue && !line.VoiceRecheckPending;

    internal static IReadOnlyDictionary<Guid, MeetingPageSpeakerLabel> AlignDetailed(Recording recording,
        IReadOnlyList<Chunk> chunks, IReadOnlyList<Utterance> lines, Func<MeetingPageProvider, bool>? enabled = null,
        bool learning = false, bool includeSuggestions = false, IReadOnlyDictionary<Guid, string>? people = null)
    {
        var result = new Dictionary<Guid, MeetingPageSpeakerLabel>();
        // Only align an original capture. MergedPageReview maps source clocks for explicit review
        // and keeps those hints out of normal attribution and enrollment.
        if (recording.SegmentRecordingIds is { Count: > 0 }
            || recording.Capture is not { MeetingPageSpeakerLabelsRevoked: false, DingTalkSpeakerSamples: { Count: > 1 } samples })
            return result;

        // Older recordings may contain reliable-looking share titles that predate Normalize's filter.
        // Keep their timestamps as gaps. A visible blank could incorrectly arm the next onset.
        if (samples.Any(IsWeComShareFrame))
            samples = samples.Select(sample => IsWeComShareFrame(sample)
                ? new DingTalkSpeakerSample(sample.AtMs, false, null) : sample).ToArray();

        var byChunk = chunks.ToDictionary(chunk => chunk.Id);
        var timed = lines.Where(line => line.TimingWarning is null && line.StartMs is >= 0 && line.EndMs > line.StartMs)
            .OrderBy(line => line.StartMs).ThenBy(line => line.EndMs).ToArray();
        var wrongOutput = WrongOutputLines(samples, timed);
        var turns = BuildTurns(recording.Id, byChunk, timed, wrongOutput);
        var (cues, visible) = ReadCues(samples);
        // Only the transcript opts in. Suggestions never enter corroboration or the learning path.
        var suggest = includeSuggestions && !learning && enabled?.Invoke(MeetingPageProvider.WeCom) != false
            && samples.Any(s => s.Available && s.Provider == MeetingPageProvider.WeCom && s.ReliableName);
        var lateStarts = new Dictionary<Turn, Cue>();
        var proposals = new Dictionary<Turn, List<Cue>>();
        var first = 0;
        foreach (var cue in cues)
        {
            if (enabled?.Invoke(cue.Label.Provider) == false || cue.LaneConflict) continue;
            while (first < turns.Count && turns[first].Start < cue.Start - PlausibleAppearanceLagMs) first++;
            Turn? possible = null;
            var ambiguous = false;
            for (var i = first; i < turns.Count && turns[i].Start <= cue.Start + LeadingToleranceMs; i++)
            {
                var current = turns[i];
                if (current.Start < cue.Start - cue.AppearanceLagMs) continue;
                // A cue that might be a delayed report of a preceding short turn is not proof of the next speaker.
                if (possible is not null)
                {
                    ambiguous = true;
                    break;
                }
                possible = current;
            }
            if (ambiguous || possible is null || possible.Lane is null
                || cue.LaneHint is { } laneHint && laneHint != possible.Lane
                || Overlap(possible.Start, possible.End, cue.Start, cue.End) < MinimumStableCueMs) continue;
            if (possible.Start < cue.VisibleFrom)
            {
                if (suggest && CanRecoverWeComStart(possible, cue, samples))
                    lateStarts.TryAdd(possible, cue);
                continue;
            }
            if (!proposals.TryGetValue(possible, out var evidence))
                proposals.Add(possible, evidence = []);
            evidence.Add(cue);
        }

        foreach (var (turn, evidence) in proposals)
        {
            var label = evidence[0].Label;
            if (evidence.Any(cue => cue.Label.Name != label.Name || cue.Label.Provider != label.Provider)) continue;
            foreach (var line in turn.Lines)
            {
                if (line.IsLocked || line.ExplicitlyClearedIdentity || line.ManualPersonId.HasValue
                    || line.IdentitySource == IdentitySource.Manual || line.IsOverlapping || (!learning && HasResolvedVoice(line))) continue;
                var start = line.StartMs!.Value;
                var end = line.EndMs!.Value;
                var supporting = evidence.Where(cue => start >= cue.Start - cue.AppearanceLagMs && end <= cue.End + LeadingToleranceMs).ToArray();
                if (supporting.Length == 0 || !visible.Any(span => span.Provider == label.Provider && span.Start <= start && span.End >= end)
                    || HasConflictingSample(samples, start, end, label))
                    continue;
                var source = supporting[0].Label.Evidence;
                result.Add(line.Id, label with
                {
                    ReliableName = supporting.All(cue => cue.Label.ReliableName),
                    Evidence = supporting.All(cue => cue.Label.Evidence == source) ? source : MeetingNameEvidence.None,
                    TurnStartMs = turn.Start,
                    Lane = turn.Lane!.Value
                });
            }
        }
        CorroborateNames(timed, result);
        if (suggest) AddWeComSuggestions(result, turns, lateStarts, samples);
        // Relative levels can corroborate a displayed name, never an enrolment.
        if (!learning && MeetingStereo.HasRelevantPage(recording) && chunks.Any(c => c.MeetingStereoActivity != null))
            AddStereoLabels(recording.Id, byChunk, timed, samples, result, enabled, people, includeSuggestions, wrongOutput);
        return result;
    }

    internal static bool CanLearnFrom(Utterance line, bool direct = false) =>
        (direct || line.PersonId is null) &&
        line is { IsOverlapping: false, RecognitionWarning: null, AdvisoryPersonId: null,
            VoiceRecheckPending: false, VoiceEnrollmentSuppressed: false, PossibleStereoEchoOfUtteranceId: null,
            FoldedEchoReference: null, RejectedVoicePersonIds: not { Count: > 0 } }
        && line.LocalEndMs - line.LocalStartMs >= MinimumPageVoiceDurationMs;

    private static void CorroborateNames(Utterance[] lines, Dictionary<Guid, MeetingPageSpeakerLabel> labels)
    {
        // Multiple frames, OCR scales and sentences from one turn are never independent votes.
        var named = lines.Where(line => labels.ContainsKey(line.Id)).ToArray();
        var ambiguousKeys = named.GroupBy(TranscriptSpeechFilter.Key)
            .Where(group => group.Key is not null && group.Select(line => labels[line.Id].Name).Distinct().Skip(1).Any())
            .Select(group => group.Key).ToHashSet();
        foreach (var group in named.GroupBy(line => labels[line.Id].Name, StringComparer.OrdinalIgnoreCase))
        {
            // Before meeting clustering, raw speaker IDs are comparable only within their own chunk.
            if (group.Any(line => labels[line.Id].Name != group.Key || ambiguousKeys.Contains(TranscriptSpeechFilter.Key(line)))
                || group.Select(line => (labels[line.Id].Provider, labels[line.Id].Lane)).Distinct().Skip(1).Any()
                || group.Select(line => line.MeetingSpeakerKey).OfType<string>().Distinct().Skip(1).Any()
                || group.GroupBy(line => line.ChunkId).Any(part => part.Any(line => line.MeetingSpeakerKey is null)
                    && part.Select(line => line.RawSpeakerId).OfType<string>().Distinct().Skip(1).Any()))
            {
                foreach (var line in group) labels[line.Id] = labels[line.Id] with { ConflictingSpeaker = true };
                continue;
            }
            var candidates = group.Where(line => CanLearnFrom(line) && labels[line.Id].Evidence != MeetingNameEvidence.None)
                .OrderByDescending(line => line.LocalEndMs - line.LocalStartMs).ToArray();
            // Two longest distinct turns per source suffice to find the best other turn for any line.
            var witnesses = candidates.DistinctBy(line => (labels[line.Id].Evidence, labels[line.Id].TurnStartMs))
                .GroupBy(line => labels[line.Id].Evidence).SelectMany(part => part.Take(2)).ToArray();
            foreach (var line in candidates)
            {
                var label = labels[line.Id];
                var other = witnesses.FirstOrDefault(candidate =>
                {
                    var proof = labels[candidate.Id];
                    return proof.TurnStartMs != label.TurnStartMs &&
                        (label.Evidence == MeetingNameEvidence.OcrWithDirectName
                        || proof.Evidence == MeetingNameEvidence.OcrWithDirectName
                        || label.Provider == MeetingPageProvider.DingTalk &&
                            (label.Evidence, proof.Evidence) is (MeetingNameEvidence.CaptionOcr, MeetingNameEvidence.CardOcr)
                                or (MeetingNameEvidence.CardOcr, MeetingNameEvidence.CaptionOcr));
                });
                if (other is not null) labels[line.Id] = label with { CorroboratingLineId = other.Id };
            }
        }
    }

    private static bool HasConflictingSample(IReadOnlyList<DingTalkSpeakerSample> samples, long start, long end, MeetingPageSpeakerLabel label)
    {
        for (var i = LowerBound(samples, start); i < samples.Count && samples[i].AtMs < end; i++)
            if (samples[i] is { Available: true, Name: { } observed } sample
                && (observed != label.Name || sample.Provider != label.Provider)) return true;
        return false;
    }

    private static int LowerBound(IReadOnlyList<DingTalkSpeakerSample> samples, long start)
    {
        var left = 0;
        var right = samples.Count;
        while (left < right)
        {
            var center = left + (right - left) / 2;
            if (samples[center].AtMs < start) left = center + 1;
            else right = center;
        }
        return left;
    }

    // Both inputs are chronological. A known output mismatch invalidates the whole
    // sentence, even if its clean prefix or principal range is long enough on its own.
    // Advance by interval end so a sentence between two page polls is also covered.
    internal static HashSet<Guid> WrongOutputLines(IReadOnlyList<DingTalkSpeakerSample> samples, IEnumerable<Utterance> ordered)
    {
        var excluded = new HashSet<Guid>();
        int i = 0;
        foreach (var line in ordered)
        {
            if (line.StartMs is not long start || line.EndMs is not long end || start < 0 || end <= start) continue;
            while (i < samples.Count && samples[i].WrongOutputUntilMs <= start) i++;
            if (i == samples.Count) break;
            if (samples[i].AtMs < end) excluded.Add(line.Id);
        }
        return excluded;
    }

    private static List<Turn> BuildTurns(Guid recordingId, IReadOnlyDictionary<Guid, Chunk> chunks, Utterance[] lines,
        IReadOnlySet<Guid> wrongOutput)
    {
        var turns = new List<Turn>();
        long previousEnd = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var start = line.StartMs!.Value;
            var end = line.EndMs!.Value;
            var overlaps = line.IsOverlapping || previousEnd > start || i + 1 < lines.Length && lines[i + 1].StartMs < end;
            previousEnd = Math.Max(previousEnd, end);
            var chunk = chunks.GetValueOrDefault(line.ChunkId);
            // Keep rejected turns as barriers against delayed cues and speaker transitions.
            var lane = overlaps || wrongOutput.Contains(line.Id) || chunk is null ||
                chunk.SourceRecordingId is { } source && source != recordingId
                ? null : ExclusiveLane(line, chunk);
            var last = turns.Count == 0 ? null : turns[^1];
            if (lane is not null && last?.Lane == lane && last.Lines[^1].ChunkId == line.ChunkId
                && line.RawSpeakerId is { Length: > 0 } raw && last.Lines[^1].RawSpeakerId == raw
                && start - last.End is >= 0 and <= MaximumTurnGapMs)
            {
                last.End = end;
                last.Lines.Add(line);
            }
            else turns.Add(new(start, end, lane, [line]));
        }
        return turns;
    }

    private static AudioChannel? ExclusiveLane(Utterance line, Chunk chunk)
    {
        if (chunk.DingTalkLaneSilence is not { } evidence
            || line.LocalStartMs is not { } start || line.LocalEndMs is not { } end
            || start < 0 || end <= start || end > chunk.DurationMs) return null;
        var microphoneQuiet = evidence.Microphone.Any(range => range.StartMs <= start && range.EndMs >= end);
        var computerQuiet = evidence.Computer.Any(range => range.StartMs <= start && range.EndMs >= end);
        if (microphoneQuiet && !computerQuiet && chunk.Channel != AudioChannel.Microphone) return AudioChannel.Computer;
        if (computerQuiet && !microphoneQuiet && chunk.Channel != AudioChannel.Computer) return AudioChannel.Microphone;
        return null;
    }

    private static (List<Cue> Cues, List<VisibleSpan> Visible) ReadCues(IReadOnlyList<DingTalkSpeakerSample> samples)
    {
        var cues = new List<Cue>();
        var visible = new List<VisibleSpan>();
        DingTalkSpeakerSample? previous = null, beforePrevious = null;
        long? visibleFrom = null;
        long? cueStart = null;
        var reliable = false;
        var evidence = MeetingNameEvidence.None;
        var laneConflict = false;
        AudioChannel? lane = null;
        foreach (var sample in samples)
        {
            var continuous = sample.Available && previous is { Available: true }
                && sample.Provider == previous.Provider && sample.AtMs - previous.AtMs <= MaximumSampleGapMs;
            if (!continuous || sample.Name != previous?.Name)
            {
                CloseCue();
                if (!continuous)
                {
                    CloseWindow();
                    if (sample.Available) visibleFrom = sample.AtMs;
                }
                // A name already visible when first opening a window may belong to earlier audio.
                // Wait for a transition from a known earlier state before treating it as an onset.
                // A single blank reading between identical WeCom names can be a flicker.
                // It must not start a new turn or become independent voice-learning evidence.
                var flicker = sample.Provider == MeetingPageProvider.WeCom && previous is { Name: null }
                    && beforePrevious is { Available: true, Provider: MeetingPageProvider.WeCom }
                    && beforePrevious.Name == sample.Name && previous.AtMs - beforePrevious.AtMs <= MaximumSampleGapMs;
                if (continuous && sample.Name is not null && !flicker)
                {
                    cueStart = sample.AtMs;
                    reliable = sample.ReliableName;
                    evidence = sample.NameEvidence;
                    laneConflict = false;
                    lane = sample.LaneHint;
                }
            }
            else if (cueStart.HasValue)
            {
                reliable &= sample.ReliableName;
                if (evidence != sample.NameEvidence) evidence = MeetingNameEvidence.None;
                if (lane.HasValue && sample.LaneHint.HasValue && lane != sample.LaneHint) laneConflict = true;
                lane ??= sample.LaneHint;
            }
            beforePrevious = previous;
            previous = sample;
        }
        CloseCue();
        CloseWindow();
        return (cues, visible);

        void CloseCue()
        {
            if (cueStart is { } start && visibleFrom is { } from && previous?.Name is { } name
                && previous.AtMs - start >= MinimumStableCueMs)
                cues.Add(new(start, previous.AtMs, from, new(name, previous.Provider, reliable) { Evidence = evidence }, lane, laneConflict));
            cueStart = null;
        }

        void CloseWindow()
        {
            if (visibleFrom is { } from && previous is { Available: true } seen)
                visible.Add(new(from, seen.AtMs, seen.Provider));
            visibleFrom = null;
        }
    }

    private static long Overlap(long a, long b, long c, long d) => Math.Min(b, d) - Math.Max(a, c);

    private sealed record Cue(long Start, long End, long VisibleFrom, MeetingPageSpeakerLabel Label,
        AudioChannel? LaneHint, bool LaneConflict)
    {
        internal int AppearanceLagMs => Label.Provider == MeetingPageProvider.DingTalk
            ? PlausibleAppearanceLagMs : MeetingPageAppearanceLagMs;
    }

    private sealed record VisibleSpan(long Start, long End, MeetingPageProvider Provider);
    private sealed class Turn(long start, long end, AudioChannel? lane, List<Utterance> lines)
    {
        internal long Start { get; } = start;
        internal long End { get; set; } = end;
        internal AudioChannel? Lane { get; } = lane;
        internal List<Utterance> Lines { get; } = lines;
    }
}
