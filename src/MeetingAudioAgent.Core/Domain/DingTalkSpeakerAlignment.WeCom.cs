using System.Text.RegularExpressions;

namespace MeetingAudioAgent.Core.Domain;

internal enum MeetingPageSuggestionKind { RecoveredStart, Continuous, NeedsReview, Stereo, StereoVoice, StereoGroup, MergedSegment }

internal sealed record MeetingPageSuggestion(string Name, string Source, MeetingPageSuggestionKind Kind)
{
    internal string Status => Kind is MeetingPageSuggestionKind.NeedsReview or MeetingPageSuggestionKind.MergedSegment ? "待核对" : "推测";
    internal string DisplayName => Kind is MeetingPageSuggestionKind.NeedsReview or MeetingPageSuggestionKind.MergedSegment ? $"候选 · {Name}" : $"可能是{Name}";
}

internal static partial class DingTalkSpeakerAlignment
{
    // WeCom reuses its small-window name field for the screen owner's title.
    // Reject the entire title even when it contains a known person's exact name.
    [GeneratedRegex(@"(?:屏\s*幕|螢\s*幕|桌\s*面|会\s*议|會\s*議)\s*(?:共\s*享|分\s*享)"
        + @"|(?:共\s*享|分\s*享)\s*(?:的\s*)?(?:屏\s*幕|螢\s*幕|桌\s*面|窗\s*口|視\s*窗|画\s*面|畫\s*面|内\s*容|內\s*容|中)"
        + @"|正\s*在\s*(?:共\s*享|分\s*享|演\s*示|投\s*屏)|投\s*屏"
        + @"|\b(?:screen|desktop|window)[\s-]*shar(?:e|ing)\b|['’]s\s+(?:screen|desktop)\b"
        + @"|\b(?:is\s+sharing|shar(?:e|ing)\s+(?:(?:a|the|my|your|their|his|her)\s+)?(?:screen|desktop|window))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WeComShareTitle();

    internal static bool IsWeComShareText(string? text) => !string.IsNullOrEmpty(text) && WeComShareTitle().IsMatch(text);

    private static bool IsWeComShareFrame(DingTalkSpeakerSample sample) =>
        sample.Provider == MeetingPageProvider.WeCom && IsWeComShareText(sample.Name);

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
            if (conflict || name is null || group.Any(x => HasPageConflict(samples, x.line.StartMs!.Value,
                    x.line.EndMs!.Value, name, lane))) continue;

            foreach (var (turn, eligible, line) in group)
            {
                if (!eligible || labels.ContainsKey(line.Id)) continue;
                var start = line.StartMs!.Value;
                var end = line.EndMs!.Value;
                if (HasPageConflict(samples, start - LeadingToleranceMs, end + MeetingPageAppearanceLagMs, name, lane))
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

    private static bool HasPageConflict(IReadOnlyList<DingTalkSpeakerSample> samples, long start, long end,
        string name, AudioChannel lane, MeetingPageProvider provider = MeetingPageProvider.WeCom)
    {
        for (var i = LowerBound(samples, start); i < samples.Count && samples[i].AtMs < end; i++)
        {
            var frame = samples[i];
            if (frame.Available && (frame.Provider != provider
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
