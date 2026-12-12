namespace MeetingAudioAgent.Core.Domain;

internal enum MeetingPageSuggestionKind { RecoveredStart, Continuous, NeedsReview }

internal sealed record MeetingPageSuggestion(string Name, string Source, MeetingPageSuggestionKind Kind)
{
    internal string Status => Kind == MeetingPageSuggestionKind.NeedsReview ? "待核对" : "推测";
    internal string DisplayName => Kind == MeetingPageSuggestionKind.NeedsReview ? $"候选 · {Name}" : $"可能是{Name}";
}

internal static partial class DingTalkSpeakerAlignment
{
    private const int MaximumLateStartMs = 400;
    private const int MaximumEdgeGapMs = 650;
    private const int MinimumNamedTailMs = 600;

    // A recovered window must explicitly show a blank state before the name appears.
    // The caller already checked turn uniqueness, onset lag, lane and overlap.
    private static bool CanRecoverWeComStart(Turn turn, Cue cue, IReadOnlyList<DingTalkSpeakerSample> samples)
    {
        if (cue.Label is not { Provider: MeetingPageProvider.WeCom, ReliableName: true }
            || turn.Lines.Count != 1 || cue.VisibleFrom - turn.Start > MaximumLateStartMs
            || cue.End < turn.End || turn.End - cue.Start < MinimumNamedTailMs) return false;

        int blank = 0, named = 0;
        for (var i = LowerBound(samples, turn.Start); i < samples.Count && samples[i].AtMs < turn.End; i++)
        {
            var sample = samples[i];
            if (sample.AtMs < cue.VisibleFrom)
            {
                if (sample.Available) return false;
                continue;
            }
            if (!sample.Available || sample.Provider != MeetingPageProvider.WeCom) return false;
            if (sample.AtMs < cue.Start && sample.Name is null) blank++;
            else if (sample.AtMs >= cue.Start && sample.ReliableName && sample.Name == cue.Label.Name) named++;
            else return false;
        }
        return blank >= 2 && named >= 2;
    }

    private static bool CanSuggest(Utterance line) => line is
    {
        IdentitySource: IdentitySource.Unknown, PersonId: null, AdvisoryPersonId: null, MeetingMatchedPersonId: null,
        IsLocked: false, ExplicitlyClearedIdentity: false, VoiceRecheckPending: false, IsOverlapping: false,
        RecognitionWarning: null, TimingWarning: null, PossibleStereoEchoOfUtteranceId: null,
        FoldedEchoReference: null, RejectedVoicePersonIds: not { Count: > 0 },
        RawSpeakerId.Length: > 0, MeetingSpeakerKey.Length: > 0
    };

    private static bool SameSpeaker(Utterance a, Utterance b) => a.ChunkId == b.ChunkId
        && a.RawSpeakerId == b.RawSpeakerId && a.MeetingSpeakerKey == b.MeetingSpeakerKey;

    private static bool NearSpeakerChange(List<Turn> turns, int index)
    {
        static bool Changed(Turn a, Turn b) => a.Lane != b.Lane || !SameSpeaker(a.Lines[^1], b.Lines[0]);
        var current = turns[index];
        return index > 0 && current.Start - turns[index - 1].End <= PlausibleAppearanceLagMs
                && Changed(turns[index - 1], current)
            || index + 1 < turns.Count && turns[index + 1].Start - current.End <= MeetingPageAppearanceLagMs
                && Changed(current, turns[index + 1]);
    }

    private static void AddWeComSuggestions(Dictionary<Guid, MeetingPageSpeakerLabel> labels, List<Turn> turns,
        Dictionary<Turn, Cue> lateStarts, IReadOnlyList<DingTalkSpeakerSample> samples)
    {
        // Keep the two lanes separate even if the same account appears on both devices.
        // Freeze the direct evidence before considering any continuous-name suggestions.
        var groups = turns.Select((turn, index) => (turn, index))
            .Where(x => x.turn.Lane.HasValue)
            .Select(x => (x.turn, Eligible: !NearSpeakerChange(turns, x.index)
                && x.turn.Lines.All(line => CanSuggest(line) && SameSpeaker(x.turn.Lines[0], line))))
            .SelectMany(x => x.turn.Lines.Select(line => (x.turn, x.Eligible, line)))
            .GroupBy(x => (x.turn.Lane, x.line.ChunkId, x.line.RawSpeakerId, x.line.MeetingSpeakerKey));
        foreach (var group in groups)
        {
            var lane = group.Key.Lane!.Value;
            string? name = null;
            bool direct = false, conflict = false;
            foreach (var (turn, eligible, line) in group)
            {
                if (!eligible) continue;
                string observed;
                if (labels.TryGetValue(line.Id, out var label))
                {
                    if (label is not { Provider: MeetingPageProvider.WeCom, ReliableName: true,
                        Confidence: MeetingNameConfidence.High, Suggestion: null }) continue;
                    observed = label.Name;
                    direct = true;
                }
                else if (lateStarts.TryGetValue(turn, out var cue))
                    observed = cue.Label.Name;
                else continue;
                if (name is not null && name != observed) { conflict = true; break; }
                name = observed;
            }
            if (conflict || name is null || group.Any(x => HasWeComConflict(samples, x.line.StartMs!.Value,
                    x.line.EndMs!.Value, name, lane))) continue;

            foreach (var (turn, eligible, line) in group)
            {
                if (!eligible || labels.ContainsKey(line.Id)) continue;
                var start = line.StartMs!.Value;
                var end = line.EndMs!.Value;
                if (HasWeComConflict(samples, start - LeadingToleranceMs, end + MeetingPageAppearanceLagMs, name, lane))
                    continue;
                MeetingPageSuggestionKind kind;
                if (lateStarts.ContainsKey(turn)) kind = MeetingPageSuggestionKind.RecoveredStart;
                else if (HasStableWeComName(samples, start, end, name))
                    kind = direct ? MeetingPageSuggestionKind.Continuous : MeetingPageSuggestionKind.NeedsReview;
                else continue;
                labels.Add(line.Id, new(name, MeetingPageProvider.WeCom, false)
                {
                    TurnStartMs = turn.Start, Lane = lane, Suggestion = kind
                });
            }
        }
    }

    private static bool HasWeComConflict(IReadOnlyList<DingTalkSpeakerSample> samples, long start, long end,
        string name, AudioChannel lane)
    {
        for (var i = LowerBound(samples, start); i < samples.Count && samples[i].AtMs < end; i++)
        {
            var frame = samples[i];
            if (frame.Available && (frame.Provider != MeetingPageProvider.WeCom
                || frame.Name is { } other && other != name || frame.LaneHint is { } hint && hint != lane)) return true;
        }
        return false;
    }

    // At least 80% of readings must name this speaker and span 60% of the line.
    // A single interior gap is allowed, but a visible empty field explicitly ends the hint.
    private static bool HasStableWeComName(IReadOnlyList<DingTalkSpeakerSample> samples, long start, long end, string name)
    {
        int count = 0, missing = 0;
        long first = 0, last = 0;
        bool gap = false;
        for (var i = LowerBound(samples, start); i < samples.Count && samples[i].AtMs < end; i++)
        {
            var frame = samples[i];
            if (!frame.Available)
            {
                if (count == 0 || ++missing > 1) return false;
                gap = true;
                continue;
            }
            if (!frame.ReliableName || frame.Name != name || frame.Provider != MeetingPageProvider.WeCom) return false;
            if (count == 0) first = frame.AtMs;
            else if (frame.AtMs - last > MaximumSampleGapMs) return false;
            gap = false;
            count++;
            last = frame.AtMs;
        }
        return !gap && count >= 3 && count * 5 >= (count + missing) * 4
            && first - start <= MaximumEdgeGapMs && end - last <= MaximumEdgeGapMs
            && (last - first) * 5 >= (end - start) * 3;
    }
}
