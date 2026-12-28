namespace MeetingAudioAgent.Core.Domain;

internal static partial class DingTalkSpeakerAlignment
{
    private sealed record StereoHit(Utterance Line, string Name, MeetingPageProvider Provider,
        long First, long Last, bool Trusted, bool Switched, bool VoiceAgrees);

    // Unlike the onset path, this path can start in the middle of a long utterance.
    // One continuously visible name is one observation, even across sentence boundaries.
    private static void AddStereoLabels(Guid recordingId, IReadOnlyDictionary<Guid, Chunk> chunks,
        Utterance[] lines, IReadOnlyList<DingTalkSpeakerSample> samples, Dictionary<Guid, MeetingPageSpeakerLabel> labels,
        Func<MeetingPageProvider, bool>? enabled, IReadOnlyDictionary<Guid, string>? people, bool suggestions,
        IReadOnlySet<Guid> wrongOutput)
    {
        var hits = new List<StereoHit>();
        var remoteLines = new HashSet<Guid>();
        var localNames = samples.Where(f => f.Available && f.LaneHint == AudioChannel.Microphone && f.Name != null)
            .Select(f => f.Name!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (people != null)
            foreach (var c in chunks.Values)
                if (c.MicrophoneSelfPersonId is { } self && people.TryGetValue(self, out var n)) localNames.Add(n);
        // Some floating windows hold the local user's name after a turn.
        // Two named microphone turns can veto it, but never supply another identity.
        if (people != null)
            foreach (var person in lines.Where(l => !l.IsOverlapping && l.PersonId.HasValue &&
                         chunks.GetValueOrDefault(l.ChunkId)?.MeetingStereoActivity is { } activity &&
                         l.LocalStartMs is long a && l.LocalEndMs is long b && b - a >= 1500 &&
                         MeetingStereo.LocalDominates(activity, a, b)).GroupBy(l => l.PersonId!.Value))
                if (person.Count() >= 2 && people.TryGetValue(person.Key, out var local)) localNames.Add(local);
        long previousEnd = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            long start = line.StartMs!.Value, end = line.EndMs!.Value;
            bool overlap = line.IsOverlapping || previousEnd > start || i + 1 < lines.Length && lines[i + 1].StartMs < end;
            previousEnd = Math.Max(previousEnd, end);
            if (wrongOutput.Contains(line.Id) || labels.ContainsKey(line.Id) || line.IdentitySource != IdentitySource.Unknown ||
                line.IsLocked || line.ExplicitlyClearedIdentity || line.PersonId.HasValue || line.MeetingMatchedPersonId.HasValue ||
                line.VoiceRecheckPending || line.RecognitionWarning != null || line.RejectedVoicePersonIds is { Count: > 0 } ||
                line.VerifiedMicrophonePersonId.HasValue || line.PossibleStereoEchoOfUtteranceId.HasValue ||
                line.FoldedEchoReference.HasValue || !chunks.TryGetValue(line.ChunkId, out var chunk) ||
                chunk.RecordingId != recordingId || chunk.SourceRecordingId is { } source && source != recordingId ||
                chunk.Channel == AudioChannel.Microphone || chunk.MeetingStereoActivity is not { } bins ||
                line.LocalStartMs != start - chunk.StartMs || line.LocalEndMs != end - chunk.StartMs ||
                start < chunk.StartMs || end > chunk.StartMs + chunk.DurationMs) continue;

            if (overlap)
            {
                // A separated principal range may support a matching voice *hint* only.
                if (!suggestions || !line.IsOverlapping || !line.AdvisoryPersonId.HasValue ||
                    line.PrincipalSpeakerRanges is not [{ StartMs: long a, EndMs: long b, IsOverlapping: false }] ||
                    a < line.LocalStartMs || b > line.LocalEndMs || b - a < 3000) continue;
                start = chunk.StartMs + a;
                end = chunk.StartMs + b;
                if (lines.Any(other => other.Id != line.Id && other.StartMs < end && other.EndMs > start)) continue;
            }
            if (!MeetingStereo.RemoteDominates(bins, start - chunk.StartMs, end - chunk.StartMs)) continue;
            if (suggestions && !overlap && !line.AdvisoryPersonId.HasValue && end - start >= 1500)
                remoteLines.Add(line.Id);
            var hit = ObserveRemote(line, samples, start, end, chunk.StartMs, bins);
            if (hit == null || enabled?.Invoke(hit.Provider) == false || localNames.Contains(hit.Name)) continue;
            if (line.AdvisoryPersonId is { } person)
            {
                if (people == null || !people.TryGetValue(person, out var name) ||
                    !string.Equals(name, hit.Name, StringComparison.OrdinalIgnoreCase) ||
                    people.Values.Count(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) != 1) continue;
                hit = hit with { VoiceAgrees = true };
            }
            hits.Add(hit);
        }

        // Never spread an identity to an unobserved sentence. A second, independent
        // observation must come from the same local ASR speaker and meeting cluster.
        var speakers = lines.ToLookup(l => (l.ChunkId, l.RawSpeakerId, l.MeetingSpeakerKey));
        foreach (var group in hits.GroupBy(h => (h.Line.ChunkId, h.Line.RawSpeakerId, h.Line.MeetingSpeakerKey,
                     Single: h.Line.RawSpeakerId is not { Length: > 0 } || h.Line.MeetingSpeakerKey is not { Length: > 0 }
                         ? h.Line.Id : Guid.Empty)))
        {
            var first = group.First();
            if (group.Any(h => h.Provider != first.Provider || h.Name != first.Name)) continue;
            var members = speakers[(group.Key.ChunkId, group.Key.RawSpeakerId, group.Key.MeetingSpeakerKey)];
            if (group.Key.Single == Guid.Empty && members.Any(l => (l.PersonId ?? l.MeetingMatchedPersonId ?? l.AdvisoryPersonId) is { } id &&
                         people?.GetValueOrDefault(id) != first.Name ||
                     labels.TryGetValue(l.Id, out var known) && known.Name != first.Name ||
                     l.RejectedVoicePersonIds?.Any(p => people?.GetValueOrDefault(p) == first.Name) == true)) continue;
            var independent = group.Where(h => !h.Line.IsOverlapping).ToArray();
            var repeated = independent.Length > 1 &&
                HasInterveningChange(samples, independent[0].Last, independent[^1].First, first);
            var anchored = repeated && independent.Any(h => h.Switched || h.Trusted);
            foreach (var hit in group)
            {
                long span = hit.Last - hit.First;
                bool sustained = span >= 2000 && span * 3 >= hit.Line.EndMs - hit.Line.StartMs;
                // Preserve the voice candidate's confirm/reject controls, including on overlap.
                bool direct = !hit.Line.IsOverlapping && !hit.VoiceAgrees && anchored &&
                    (hit.Trusted || hit.Switched) && sustained;
                if (!direct && (!suggestions || !(hit.VoiceAgrees || anchored || hit.Switched && sustained))) continue;
                labels[hit.Line.Id] = new(hit.Name, hit.Provider, false)
                {
                    Lane = AudioChannel.Computer, TurnStartMs = hit.First,
                    StereoSupported = true,
                    Suggestion = direct ? null : hit.VoiceAgrees ? MeetingPageSuggestionKind.StereoVoice : MeetingPageSuggestionKind.Stereo
                };
            }
            // Only a review hint, never a minutes identity. No cross-chunk propagation,
            // no neighbouring group, and never infer through a conflicting on-screen name.
            if (!suggestions || !anchored || !independent.Any(h =>
                labels.TryGetValue(h.Line.Id, out var l) && l.Suggestion == null)) continue;
            foreach (var line in members)
            {
                if (!remoteLines.Contains(line.Id) || labels.ContainsKey(line.Id) ||
                    line.EndMs < independent[0].First - 30000 || line.StartMs > independent[^1].Last + 30000 ||
                    HasPageConflict(samples, line.StartMs!.Value - LeadingToleranceMs,
                        line.EndMs!.Value + LeadingToleranceMs, first.Name, AudioChannel.Computer, first.Provider)) continue;
                labels[line.Id] = new(first.Name, first.Provider, false)
                {
                    Lane = AudioChannel.Computer, Suggestion = MeetingPageSuggestionKind.StereoGroup
                };
            }
        }
    }

    private static bool HasInterveningChange(IReadOnlyList<DingTalkSpeakerSample> samples, long from, long to, StereoHit hit)
    {
        for (int i = LowerBound(samples, from) + 1; i < samples.Count && samples[i].AtMs < to; i++)
            if (samples[i] is { Available: true, Name: { } name } other &&
                other.Provider == hit.Provider && name != hit.Name && !IsWeComShareText(name) &&
                samples[i - 1] is { Available: true } previous && previous.Provider == other.Provider &&
                previous.Name == name && other.AtMs - previous.AtMs is >= MinimumStableCueMs and <= MaximumSampleGapMs)
                return true;
        return false;
    }

    private static StereoHit? ObserveRemote(Utterance line, IReadOnlyList<DingTalkSpeakerSample> samples,
        long start, long end, long offset, byte[] bins)
    {
        StereoHit? best = null;
        DingTalkSpeakerSample? first = null, prior = null;
        string? name = null;
        MeetingPageProvider? provider = null;
        bool trusted = false, switched = false;
        int count = 0;
        for (int i = LowerBound(samples, start); i < samples.Count && samples[i].AtMs < end; i++)
        {
            var f = samples[i];
            if (!f.Available || f.Name is null) { first = null; continue; }
            if (f.Provider is not (MeetingPageProvider.WeCom or MeetingPageProvider.Feishu) ||
                IsWeComShareText(f.Name) || f.LaneHint == AudioChannel.Microphone ||
                name != null && (name != f.Name || f.Provider != provider)) return null;
            name = f.Name;
            provider = f.Provider;
            if (first is null || f.AtMs - prior!.AtMs > MaximumSampleGapMs)
            {
                first = f;
                trusted = true;
                // An on-screen name already present on entry is not a switch. Also
                // handle a genuine change shortly before the sentence began.
                int onset = i;
                while (onset > 0 && samples[onset - 1] is { Available: true } last &&
                    last.Provider == provider && last.Name == name &&
                    samples[onset].AtMs - last.AtMs <= MaximumSampleGapMs &&
                    f.AtMs - last.AtMs <= PlausibleAppearanceLagMs) onset--;
                switched = onset > 0 && samples[onset - 1] is { Available: true } before &&
                    before.Provider == provider && before.Name != name &&
                    samples[onset].AtMs - before.AtMs <= MaximumSampleGapMs;
                count = 0;
            }
            prior = f;
            trusted &= f.ReliableName;
            switched &= f.LaneHint == AudioChannel.Computer;
            if (++count < 3 || f.AtMs - first.AtMs < 1200 ||
                best != null && f.AtMs - first.AtMs <= best.Last - best.First) continue;
            best = new(line, name, f.Provider, first.AtMs, f.AtMs, trusted, switched, false);
        }
        return best != null && MeetingStereo.RemoteDominates(bins, best.First - offset, best.Last - offset)
            ? best : null;
    }
}
