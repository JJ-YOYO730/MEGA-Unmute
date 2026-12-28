using System.Security.Cryptography;
using System.Text;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    public async Task<IReadOnlyList<RecordingContinuation>> GetContinuationSuggestionsAsync(CancellationToken ct = default)
    {
        var listing = store.GetLibraryListing(ct);
        var included = listing.SelectMany(item => item.Metadata.SegmentRecordingIds ?? []).ToHashSet();
        var candidates = new List<RecordingContinuations.Part>();
        foreach (var (recording, sources) in listing)
        {
            ct.ThrowIfCancellationRequested();
            if (included.Contains(recording.Id) || recording.SegmentRecordingIds is not null
                || recording.State is not (RecordingState.Ready or RecordingState.Completed) || recording.ContentHash is null)
                continue;
            if (sources.FirstOrDefault() is { } source
                && RecordingContinuations.Identify(recording, source.Path, settings.MeetingsTimeZoneId) is { } part)
                candidates.Add(part);
        }

        var suggestions = new List<RecordingContinuation>();
        foreach (var folder in candidates.GroupBy(part => part.Directory, StringComparer.OrdinalIgnoreCase))
        {
            var ordered = folder.OrderBy(part => part.StartUtc).ToArray();
            for (var i = 1; i < ordered.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var first = ordered[i - 1];
                var second = ordered[i];
                if (!RecordingContinuations.PlausibleTitles(first, second)) continue;
                if (second.Recording.State == RecordingState.Ready && !File.Exists(second.Recording.SnapshotPath)) continue;
                var length = await SnapshotDurationAsync(first.Recording, ct).ConfigureAwait(false);
                if (length is not { } duration) continue;
                var secondDuration = RecordingContinuations.SameRecorderRestart(first, second)
                    ? await SnapshotDurationAsync(second.Recording, ct).ConfigureAwait(false) : null;
                if (RecordingContinuations.CheckGap(first, second, duration, secondDuration) is { } suggestion)
                    suggestions.Add(suggestion);
            }
        }
        return suggestions.OrderByDescending(suggestion => suggestion.SecondStartUtc).ToArray();
    }

    public async Task<RecordingSummary> CombineContinuationAsync(RecordingContinuation suggestion, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, ct);
        ct = linked.Token;
        await scanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ids = new[] { suggestion.FirstId, suggestion.SecondId };
            var existing = store.GetLibraryRecordings().FirstOrDefault(recording => recording.SegmentRecordingIds?.SequenceEqual(ids) == true);
            if (existing is not null) return Summary(existing);
            var current = (await GetContinuationSuggestionsAsync(ct).ConfigureAwait(false))
                .FirstOrDefault(next => next.FirstId == ids[0] && next.SecondId == ids[1]);
            if (current is null || current.FirstStartUtc != suggestion.FirstStartUtc || current.SecondStartUtc != suggestion.SecondStartUtc)
                throw new InvalidOperationException("录音状态或时间已变化，请刷新后重新核对续录建议。");

            return await StitchRecordingsAsync(ids.Select(store.GetRecording).ToArray(),
                [current.FirstStartUtc, current.SecondStartUtc], current, ct).ConfigureAwait(false);
        }
        finally { scanGate.Release(); }
    }

    public IReadOnlyList<Guid> GetManualMergeOrder(IReadOnlyList<Guid> recordingIds) =>
        OrderedMergeParts(recordingIds).Select(part => part.Recording.Id).ToArray();

    public async Task<RecordingSummary> CombineRecordingsAsync(IReadOnlyList<Guid> recordingIds, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, ct);
        ct = linked.Token;
        await scanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var all = store.GetRecordings();
            var excluded = store.GetRecordingExclusions();
            var ordered = OrderedMergeParts(recordingIds, all.Where(recording => !excluded.ContainsKey(recording.Id)).ToArray());
            var parts = ordered.Select(part => part.Recording).ToArray();
            var ids = parts.Select(part => part.Id).ToArray();
            var matching = all.Where(recording => recording.SegmentRecordingIds?.SequenceEqual(ids) == true).ToArray();
            if (matching.FirstOrDefault(recording => !excluded.ContainsKey(recording.Id)) is { } existing) return Summary(existing);
            if (matching.Length > 0) throw new InvalidOperationException("这组录音已有合并会议，请在回收站或已筛除录音中恢复后查看。");
            return await StitchRecordingsAsync(parts, ordered.Select(part => part.ClockStart).ToArray(), null, ct).ConfigureAwait(false);
        }
        finally { scanGate.Release(); }
    }

    private sealed record MergePart(Recording Recording, DateTimeOffset? ClockStart, DateTimeOffset? SortTime);

    private MergePart[] OrderedMergeParts(IReadOnlyList<Guid> recordingIds, IReadOnlyList<Recording>? libraryRows = null)
    {
        ArgumentNullException.ThrowIfNull(recordingIds);
        var ids = recordingIds.Distinct().ToArray();
        if (ids.Length < 2) throw new InvalidOperationException("请至少选择两条不同的录音。");
        var library = (libraryRows ?? store.GetLibraryRecordings()).ToDictionary(part => part.Id);
        var parts = new List<MergePart>(ids.Length);
        foreach (var id in ids)
        {
            if (!library.TryGetValue(id, out var part)) throw new InvalidOperationException("所选录音已不在录音库中，请刷新后重试。");
            if (part.SegmentRecordingIds is not null) throw new InvalidOperationException($"「{part.Name}」已是合并录音，请选择原始分段。");
            if (part.ContentHash is null || part.State is not (RecordingState.Ready or RecordingState.Completed))
                throw new InvalidOperationException($"「{part.Name}」尚未就绪。仅可合并待转写或已完成的录音。");
            var start = part.Capture?.StartedAt ?? MeetingTime.FilenameStartUtc(part.Name, settings.MeetingsTimeZoneId);
            if (start is null)
            {
                var sources = store.GetSources(id);
                start = sources.Select(source => MeetingTime.FilenameStartUtc(Path.GetFileName(source.Path), settings.MeetingsTimeZoneId))
                    .FirstOrDefault(time => time.HasValue);
            }
            parts.Add(new(part, start, start ?? part.CreatedAt));
        }
        // OrderBy is stable, preserving selection order for equal or missing dates.
        return parts.OrderBy(part => !part.SortTime.HasValue).ThenBy(part => part.SortTime).ToArray();
    }

    private static long ManualOffset(int index, IReadOnlyList<Recording> parts, IReadOnlyList<DateTimeOffset?> starts,
        IReadOnlyList<long> decodedDurations, long runningEndMs)
    {
        if (index == 0 || starts[0] is not { } first || starts[index] is not { } next || starts[index - 1] is not { } previous)
            return runningEndMs;
        var gapMs = parts[index - 1].Capture is { } capture ? (next - capture.EndedAt).TotalMilliseconds
            : (next - previous).TotalMilliseconds - decodedDurations[index - 1];
        return gapMs is >= 0 and <= 120_000
            ? Math.Max(runningEndMs, (long)(next - first).TotalMilliseconds) : runningEndMs;
    }

    private async Task<RecordingSummary> StitchRecordingsAsync(IReadOnlyList<Recording> parts, IReadOnlyList<DateTimeOffset?> starts,
        RecordingContinuation? suggestion, CancellationToken ct)
    {
        var combinedId = Guid.NewGuid();
        var configuration = CurrentConfiguration();
        var ids = parts.Select(part => part.Id).ToArray();
        var chunks = new List<Chunk>();
        var preparationNotes = new HashSet<string>(StringComparer.Ordinal);
        var transcriptChunks = new Dictionary<Guid, (Guid DestinationId, long OffsetMs)>();
        var decodedDurations = new long[parts.Count];
        var inputs = new List<MergeInput>(parts.Count);
        long runningEndMs = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var part = parts[i];
            var completed = part.State == RecordingState.Completed;
            IReadOnlyList<Chunk> originalChunks;
            var savedChunks = store.GetChunks(part.Id);
            SourceVersion? verified = null;
            if (completed)
            {
                originalChunks = savedChunks;
                if (originalChunks.Count == 0 || originalChunks.Any(chunk => chunk.State != ChunkState.Completed))
                    throw new InvalidOperationException("已完成转写的片段记录不完整，暂时无法合并。");
            }
            else
            {
                verified = store.GetSources(part.Id).FirstOrDefault(SourceSnapshot.Verify);
                if (part.State != RecordingState.Ready || verified is null)
                    throw new InvalidOperationException("待转写片段的源文件已变化或仍在写入，请重新导入后核对。");
                // Use the source's own cache namespace. A local decode interrupted before the
                // transactional insert can be safely prepared again with no orphaned meeting.
                part = await ConfigureSpeechPreparationAsync(part with
                {
                    ConfigVersion = configuration.Version, ProcessingConfigJson = configuration.Json
                }, ct).ConfigureAwait(false);
                originalChunks = await audio.PrepareAsync(part, ct).ConfigureAwait(false);
                if (originalChunks.Count == 0) throw new InvalidDataException("待转写片段没有可用音频。");
                if (part.MicrophoneSelfPersonId.HasValue && originalChunks.All(chunk => chunk.Channel == AudioChannel.Mixed))
                    part = UseMixedTranscript(part, "音频未提供可分离的双声道");
            }
            if (part.SpeechProcessingNote is { } note) preparationNotes.Add(note);
            inputs.Add(new(parts[i], savedChunks, verified));
            var offsetMs = suggestion is not null && i == 1
                ? (long)(suggestion.SecondStartUtc - suggestion.FirstStartUtc).TotalMilliseconds
                : ManualOffset(i, parts, starts, decodedDurations, runningEndMs);
            foreach (var source in originalChunks.OrderBy(chunk => chunk.Index))
            {
                var chunkId = Guid.NewGuid();
                if (completed) transcriptChunks.Add(source.Id, (chunkId, offsetMs));
                chunks.Add(source with
                {
                    Id = chunkId,
                    RecordingId = combinedId,
                    Index = chunks.Count,
                    ConfigVersion = configuration.Version,
                    StartSample = checked(source.StartSample + (offsetMs * source.SampleRate + (suggestion is null ? 999 : 0)) / 1000),
                    Error = null,
                    SourceRecordingId = part.Id,
                    // Save the source clock, never copy participant names. A Ready part may have no saved chunks.
                    MergedOrigin = part.Capture?.DingTalkSpeakerSamples is { Count: > 1 } or [{ WrongOutputUntilMs: > 0 }]
                        && part.ContentHash is { } hashOfPart
                        ? MergedChunkOrigin.From(hashOfPart, source) : null
                });
                runningEndMs = Math.Max(runningEndMs, DecodedEndMs(chunks[^1]));
            }
            decodedDurations[i] = suggestion is null ? originalChunks.Max(DecodedEndMs)
                : originalChunks.Max(chunk => chunk.StartMs + chunk.DurationMs);
        }

        if (suggestion is not null && !RecordingContinuations.MatchesDurations(suggestion, decodedDurations[0], decodedDurations[1]))
            throw new InvalidOperationException("解码后的时长与续录间隔不符，请分别处理这两条录音。");

        var stem = Path.GetFileNameWithoutExtension(parts[0].Name);
        var hashInput = (suggestion is null ? "manual-merge:" : "continuation:")
            + string.Join(':', ids.Select(id => id.ToString("N")));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashInput)));
        var state = chunks.All(chunk => chunk.State == ChunkState.Completed) ? RecordingState.Completed : RecordingState.Ready;
        var combined = new Recording(combinedId, stem + "（合并录音）" + Path.GetExtension(parts[0].Name), "merged-" + hash,
            null, configuration.Version, state, DurationMs: suggestion is null ? runningEndMs : chunks.Max(chunk => chunk.StartMs + chunk.DurationMs),
            ProcessingConfigJson: configuration.Json)
        {
            SegmentRecordingIds = ids,
            Capture = CombinedCapture(parts),
            RecordingFilterChecked = parts.All(part => part.RecordingFilterChecked || part.State == RecordingState.Completed),
            SpeechProcessingNote = preparationNotes.Count == 0 ? null : string.Join(" ", preparationNotes)
        };
        ct.ThrowIfCancellationRequested();
        var saved = store.SaveCombinedRecording(combined, chunks, transcriptChunks, inputs);
        if (saved.Id != combined.Id) return Summary(saved);
        NotifyVoiceAdvisoriesChanged(combined.Id);
        if (enableHistoricalVoiceBackfill && state == RecordingState.Completed) QueueHistoricalVoiceWork();
        Changed(combined.Id);
        if (state == RecordingState.Completed) await WriteAutomaticExportsAsync(combined.Id, ct).ConfigureAwait(false);
        return Summary(combined, chunks);
    }

    private static long DecodedEndMs(Chunk chunk) =>
        checked(((chunk.StartSample + chunk.SampleCount) * 1000 + chunk.SampleRate - 1) / chunk.SampleRate);

    private static CaptureMetadata? CombinedCapture(IReadOnlyList<Recording> parts)
    {
        if (parts[0].Capture is not { } first || parts.Any(part => part.Capture is null
            || !StringComparer.OrdinalIgnoreCase.Equals(first.ArchiveRoot, part.Capture.ArchiveRoot))) return null;
        return new(first.ArchiveRoot, first.Title + "（合并录音）", parts.Min(part => part.Capture!.StartedAt),
            parts.Max(part => part.Capture!.EndedAt), parts.Any(part => part.Capture!.Interrupted));
    }
}
