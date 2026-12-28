namespace MeetingAudioAgent.Core.Domain;

// Only a source identity check and its pre-stitch sample clock. No names or voice samples are copied.
internal sealed record MergedChunkOrigin(string ContentHash, long StartSample, string ChunkHash,
    int SampleRate, long SampleCount, AudioChannel Channel)
{
    internal static MergedChunkOrigin From(string hash, Chunk chunk) =>
        new(hash, chunk.StartSample, chunk.Sha256, chunk.SampleRate, chunk.SampleCount, chunk.Channel);
}
internal sealed record MergedPageSource(Recording Recording, IReadOnlyList<Chunk> Chunks, IReadOnlyList<Utterance> Lines);

/// <summary>
/// A continuation can preserve a short gap, truncate a long gap, or start with an untranscribed
/// source. Align each source in its own clock, then project a review-only hint via the chunk ID.
/// No recognition evidence is shared across source boundaries.
/// </summary>
internal sealed record MergedPageReview(int Available, int Mapped, IReadOnlyDictionary<Guid, MeetingPageSpeakerLabel> Labels)
{
    internal IReadOnlySet<Guid>? WrongOutput { get; init; }

    internal static MergedPageReview Build(Recording merged, IReadOnlyList<Chunk> chunks,
        IReadOnlyList<Utterance> timeline, IReadOnlyList<Utterance> visible, IReadOnlyList<MergedPageSource> sources,
        Func<MeetingPageProvider, bool> enabled, IReadOnlyDictionary<Guid, string> people, CancellationToken ct)
    {
        var labels = new Dictionary<Guid, MeetingPageSpeakerLabel>();
        var allowNames = !merged.MergedPageCandidatesRevoked && merged.Capture?.MeetingPageSpeakerLabelsRevoked != true;
        if (sources.Count == 0 || merged.SegmentRecordingIds is not { Count: >= 2 } parts || parts.Distinct().Count() != parts.Count ||
            chunks.Count == 0 || chunks.Any(c => c.RecordingId != merged.Id || c.SourceRecordingId is not { } id ||
                !parts.Contains(id) || c.SampleRate <= 0 || c.StartSample < 0 || c.SampleCount <= 0))
            return new(0, 0, labels);

        var visibleIds = visible.Select(l => l.Id).ToHashSet();
        visibleIds.ExceptWith(TranscriptSpeechProjection.OverlappingTurns(timeline));
        var byPart = chunks.ToLookup(c => c.SourceRecordingId!.Value);
        var ranges = byPart.Select(g => (Id: g.Key, Start: g.Min(c => c.StartMs), End: g.Max(c => c.StartMs + c.DurationMs))).ToArray();
        var byChunk = timeline.ToLookup(l => l.ChunkId);
        int available = 0, mapped = 0;
        HashSet<Guid>? wrongOutput = null;
        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();
            var part = source.Recording;
            if (!parts.Contains(part.Id) || part.Id == merged.Id || part.SegmentRecordingIds is { Count: > 0 } ||
                part.Capture is not { DingTalkSpeakerSamples: { Count: > 0 } samples })
                continue;
            var hasNames = allowNames && !part.Capture.MeetingPageSpeakerLabelsRevoked &&
                samples.Count > 1 && part.Capture.HasPageNames;
            var hasMismatch = samples.Any(s => s.WrongOutputUntilMs > 0);
            if (hasNames) available++;
            var useNames = hasNames && samples.Any(s => s.Available && s.Name != null && enabled(s.Provider));
            if (!useNames && !hasMismatch) continue;

            var copies = byPart[part.Id].OrderBy(c => c.Index).ToArray();
            var sourceChunks = source.Chunks.OrderBy(c => c.Index).ToArray();
            if (!MapSource(source, sourceChunks, copies, out var localChunks, out var offset)) continue;
            if (useNames) mapped++;
            var originals = source.Lines.ToDictionary(l => (l.ChunkId, l.Index));
            var sourceIds = new Dictionary<Guid, Guid>();
            var localLines = new List<Utterance>();
            var eligible = new HashSet<Guid>();
            for (int i = 0; i < copies.Length; i++)
            {
                var chunk = copies[i];
                foreach (var line in byChunk[chunk.Id])
                {
                    var local = line with { RecordingId = part.Id, StartMs = line.StartMs - offset, EndMs = line.EndMs - offset };
                    var valid = useNames && line.RecordingId == merged.Id && visibleIds.Contains(line.Id) && CanReview(line) &&
                        line.StartMs == chunk.StartMs + line.LocalStartMs && line.EndMs == chunk.StartMs + line.LocalEndMs &&
                        line.LocalEndMs <= chunk.DurationMs &&
                        !ranges.Any(r => r.Id != part.Id && r.Start < line.EndMs && r.End > line.StartMs);
                    if (valid && sourceChunks.Length > 0)
                    {
                        // Check for later corrections, rejections or a different source turn at this ordinal.
                        valid = originals.TryGetValue((sourceChunks[i].Id, line.Index), out var prior) &&
                            CanReview(prior) && prior.StartMs == local.StartMs && prior.EndMs == local.EndMs &&
                            prior.LocalStartMs == line.LocalStartMs && prior.LocalEndMs == line.LocalEndMs &&
                            prior.RawSpeakerId == line.RawSpeakerId && prior.OriginalText == line.OriginalText;
                        if (valid)
                        {
                            sourceIds.Add(line.Id, prior!.Id);
                            local = local with { MeetingSpeakerKey = prior.MeetingSpeakerKey };
                        }
                    }
                    if (valid) eligible.Add(line.Id);
                    // Ineligible turns are still barriers: omitting one could make a delayed cue unambiguous.
                    localLines.Add(valid ? local : local with { IsLocked = true, RawSpeakerId = null });
                }
            }
            if (hasMismatch)
                (wrongOutput ??= []).UnionWith(DingTalkSpeakerAlignment.WrongOutputLines(samples, localLines.OrderBy(l => l.StartMs)));
            if (!useNames) continue;
            var aligned = DingTalkSpeakerAlignment.AlignDetailed(part, localChunks, localLines, enabled, people: people);
            if (aligned.Count == 0) continue;
            // A source turn corrected after the merge may no longer be eligible for mapping.
            // Recheck its current group in the original clock before offering *any* member.
            // Ready sources have no prior transcript, only their verified sample clock.
            IReadOnlyDictionary<Guid, MeetingPageSpeakerLabel>? originalLabels = null;
            if (sourceChunks.Length > 0)
            {
                var current = TranscriptSpeechProjection.Build(part, sourceChunks, source.Lines).Visible;
                var original = DingTalkSpeakerAlignment.AlignDetailed(part, sourceChunks, current, enabled,
                    includeSuggestions: true, people: people);
                originalLabels = MeetingPageConflicts.Screen(original, sourceChunks, current, people);
            }
            foreach (var (id, label) in aligned)
            {
                if (!eligible.Contains(id) || !Strong(label)) continue;
                if (originalLabels != null && (!sourceIds.TryGetValue(id, out var prior) ||
                    !originalLabels.TryGetValue(prior, out var proof) || !Strong(proof) ||
                    proof.Name != label.Name || proof.Provider != label.Provider || proof.Lane != label.Lane)) continue;
                labels[id] = label with { Suggestion = MeetingPageSuggestionKind.MergedSegment };
            }
        }
        return new(available, mapped, labels) { WrongOutput = wrongOutput };
    }

    private static bool Strong(MeetingPageSpeakerLabel label) => !label.Suggestion.HasValue && !label.ConflictingSpeaker &&
        (label.Confidence == MeetingNameConfidence.High || label.StereoSupported);

    private static bool CanReview(Utterance line) => line is
    {
        IsLocked: false, ExplicitlyClearedIdentity: false, IdentitySource: IdentitySource.Unknown,
        PersonId: null, MeetingMatchedPersonId: null, AdvisoryPersonId: null, VerifiedMicrophonePersonId: null,
        RejectedVoicePersonIds: not { Count: > 0 }, VoiceRecheckPending: false, IsOverlapping: false,
        RecognitionWarning: null, TimingWarning: null, PossibleStereoEchoOfUtteranceId: null,
        FoldedEchoReference: null, LocalStartMs: >= 0
    } && line.LocalEndMs > line.LocalStartMs;

    private static bool MapSource(MergedPageSource source, Chunk[] original, Chunk[] copies, out Chunk[] local, out long offset)
    {
        offset = 0;
        local = new Chunk[copies.Length];
        var part = source.Recording;
        if (part.ContentHash is not { Length: > 0 } hash || copies.Length == 0 ||
            copies.Any(c => c.State != ChunkState.Completed)) return false;
        // Old merges can only use a verified, complete set of original chunks. Never guess the
        // offset from wall-clock time, or assume the first decoded sample was at zero.
        if (original.Length > 0 ? original.Length != copies.Length || part.State != RecordingState.Completed
            : part.State != RecordingState.Ready || source.Lines.Count > 0) return false;
        for (int i = 0; i < copies.Length; i++)
        {
            var chunk = copies[i];
            if (chunk.MergedOrigin is { } origin && (origin.ContentHash != hash || origin.ChunkHash != chunk.Sha256 ||
                origin.SampleRate != chunk.SampleRate || origin.SampleCount != chunk.SampleCount || origin.Channel != chunk.Channel))
                return false;
            var start = chunk.MergedOrigin?.StartSample;
            if (original.Length > 0)
            {
                var prior = original[i];
                if (prior.RecordingId != part.Id || prior.State != ChunkState.Completed ||
                    prior.Channel != chunk.Channel || prior.SampleRate != chunk.SampleRate ||
                    prior.SampleCount != chunk.SampleCount || prior.Sha256 != chunk.Sha256 ||
                    start.HasValue && start != prior.StartSample) return false;
                start = prior.StartSample;
            }
            if (start is not >= 0 || start > chunk.StartSample) return false;
            local[i] = chunk with { RecordingId = part.Id, StartSample = start.Value };
            var delta = chunk.StartMs - local[i].StartMs;
            if (i != 0 && offset != delta) return false;
            offset = delta;
        }
        return true;
    }
}
