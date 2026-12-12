using System.Security.Cryptography;
using System.Text;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    internal Task<IReadOnlyList<PersonProfile>> GetMeetingPeopleAsync(CancellationToken ct) => voice.GetPersonsAsync(ct);

    private readonly bool enableHistoricalVoiceBackfill;
    private readonly Func<bool>? isVoiceWorkIdle;
    private readonly object historicalVoiceGate = new();
    private Task? historicalVoiceWork;
    private bool voiceWorkRunning;
    private bool voiceWorkPending;
    private bool historicalVoicePreparationPending;
    internal Task HistoricalVoiceWork { get { lock (historicalVoiceGate) return historicalVoiceWork ?? Task.CompletedTask; } }

    private void QueueHistoricalVoiceWork(bool prepareHistoricalCache = false)
    {
        if (voice is not IMeetingVoiceService || lifetime.IsCancellationRequested) return;
        lock (historicalVoiceGate)
        {
            if (lifetime.IsCancellationRequested) return;
            voiceWorkPending = true;
            historicalVoicePreparationPending |= prepareHistoricalCache;
            if (voiceWorkRunning) return;
            voiceWorkRunning = true;
            historicalVoiceWork = Task.Run(() => RunHistoricalVoiceWorkAsync(lifetime.Token));
        }
    }

    private async Task RunHistoricalVoiceWorkAsync(CancellationToken ct)
    {
        while (true)
        {
            bool prepare;
            lock (historicalVoiceGate)
            {
                if (!voiceWorkPending || ct.IsCancellationRequested)
                {
                    voiceWorkRunning = false;
                    return;
                }
                voiceWorkPending = false;
                prepare = historicalVoicePreparationPending;
                historicalVoicePreparationPending = false;
            }

            try
            {
                if (prepare)
                {
                    // Let the desktop open and the capture controller initialize before migrating old WAVs.
                    if (isVoiceWorkIdle is not null) await Task.Delay(TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
                    await BackfillVoiceProfilesAsync(ct).ConfigureAwait(false);
                    await PrepareHistoricalVoiceCacheAsync(ct).ConfigureAwait(false);
                    await RematchLegacyLibraryAsync(ct).ConfigureAwait(false);
                }
                await RematchReviewedLibraryAsync(ct).ConfigureAwait(false);
                await MatchPreviouslyUnknownAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { Changed(message: "历史录音人物匹配暂未完成：" + ex.Message); }
        }
    }

    private async Task WaitForVoiceWorkWindowAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        while (!VoiceWorkCanRun())
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
    }

    private bool VoiceWorkCanRun() => !asrInFlight && isVoiceWorkIdle?.Invoke() != false;

    private async Task EnterHistoricalVoiceAssignmentGateAsync(CancellationToken ct)
    {
        while (true)
        {
            await WaitForVoiceWorkWindowAsync(ct).ConfigureAwait(false);
            await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
            if (VoiceWorkCanRun()) return;
            personAssignmentGate.Release();
        }
    }

    private async Task BackfillVoiceProfilesAsync(CancellationToken ct)
    {
        await WaitForVoiceWorkWindowAsync(ct).ConfigureAwait(false);
        var people = (await voice.GetPersonsAsync(ct).ConfigureAwait(false)).Select(person => person.Id).ToHashSet();
        if (people.Count == 0) return;
        var added = 0;
        var deferred = 0;
        foreach (var recording in VoiceCacheRecordings().Where(recording => recording.SegmentRecordingIds is not { Count: > 0 }))
        {
            await WaitForVoiceWorkWindowAsync(ct).ConfigureAwait(false);
            var manualChunks = store.GetUtterances(recording.Id).Where(line => line.IdentitySource == IdentitySource.Manual
                && line.ManualPersonId is { } id && people.Contains(id) && line.LocalEndMs - line.LocalStartMs >= MinimumEnrollmentMs)
                .Select(line => line.ChunkId).ToHashSet();
            if (manualChunks.Count == 0) continue;
            foreach (var chunk in store.GetChunks(recording.Id).Where(chunk => chunk.State == ChunkState.Completed
                && chunk.Sha256.Length == 64 && manualChunks.Contains(chunk.Id)))
            {
                await EnterHistoricalVoiceAssignmentGateAsync(ct).ConfigureAwait(false);
                try
                {
                    if (GetRecordingVisibility(recording.Id) != RecordingVisibility.Library) continue;
                    var (raw, exclusions) = store.ReadTranscriptSpeech(recording.Id);
                    var all = raw.Where(line => line.ChunkId == chunk.Id).ToArray();
                    var confirmed = new TranscriptSpeechFilter(exclusions).Visible(all)
                        .Where(line => line.IdentitySource == IdentitySource.Manual && line.ManualPersonId is { } id && people.Contains(id));
                    foreach (var group in confirmed.GroupBy(line => line.ManualPersonId!.Value))
                    {
                        var ranges = EnrollmentRanges(group, all, raw, chunk);
                        if (ranges.Count == 0) continue;
                        try
                        {
                            if (await voice.BackfillConfirmedSampleAsync(new(group.Key, recording.Id, chunk.Id, chunk.WavPath, ranges, UserConfirmed: true)
                                { FromAssignment = true, ExpectedSourceSha256 = chunk.Sha256, Components = EnrollmentComponents(group, chunk, all, raw) }, ct).ConfigureAwait(false)) added++;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException) { deferred++; }
                    }
                }
                finally { personAssignmentGate.Release(); }
            }
        }
        if (added > 0 || deferred > 0)
            Changed(message: $"历史人物档案新增 {added} 个本机样本。" +
                (deferred > 0 ? $" 另有 {deferred} 组暂无法读取音频或提取声音，下次启动会重试。" : ""));
    }

    /// <summary>Quiet speech is now level-matched before analysis; scopes it used to reject are extracted once more.</summary>
    internal const string QuietSpeechMigration = "quiet-speech-gain-v1";

    private async Task PrepareHistoricalVoiceCacheAsync(CancellationToken ct)
    {
        if (voice is IMeetingVoiceService && store.VoiceMigrationPending(QuietSpeechMigration))
        {
            // Only chunks whose processing audio still exists; others keep their markers instead of turning into "missing input".
            var ready = VoiceCacheRecordings().SelectMany(recording => store.GetChunks(recording.Id))
                .Where(chunk => chunk.State == ChunkState.Completed && File.Exists(chunk.WavPath)).Select(chunk => chunk.Id).ToArray();
            store.ResetFailedVoiceInputs(ready, QuietSpeechMigration);
        }
        // This one-time local migration is independent of re-matching. Modern chunks are cached
        // as part of ordinary transcription, while their verified processing WAV is available.
        foreach (var recording in VoiceCacheRecordings().OrderBy(recording => recording.SegmentRecordingIds is { Count: > 0 }))
        {
            await WaitForVoiceWorkWindowAsync(ct).ConfigureAwait(false);
            await PrepareRecordingVoiceCacheAsync(recording.Id, ct).ConfigureAwait(false);
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    private async Task PrepareRecordingVoiceCacheAsync(Guid id, CancellationToken ct, bool deferToIdle = true)
    {
        var cache = store.GetSpeakerEmbeddings(id).ToLookup(entry => entry.ChunkId);
        ILookup<Guid, Utterance>? lines = null;
        foreach (var chunk in store.GetChunks(id).Where(chunk => chunk.State == ChunkState.Completed))
        {
            if (CachePreparationComplete(chunk, cache[chunk.Id])) continue;
            if (deferToIdle) await WaitForVoiceWorkWindowAsync(ct).ConfigureAwait(false);
            lines ??= store.GetUtterances(id).ToLookup(line => line.ChunkId);
            await CacheChunkVoicesAsync(chunk, lines[chunk.Id].ToArray(), cache[chunk.Id], ct, deferToIdle).ConfigureAwait(false);
        }
    }

    private IEnumerable<Recording> VoiceCacheRecordings() => store.GetLibraryRecordings()
        .Where(recording => recording.State is RecordingState.Completed or RecordingState.Partial);

    private async Task<bool> RematchConfirmedMeetingAsync(Guid id, CancellationToken ct)
    {
        if (store.FindRecording(id) is not { } recording || GetRecordingVisibility(id) != RecordingVisibility.Library)
            return false;
        await PrepareRecordingVoiceCacheAsync(id, ct, deferToIdle: false).ConfigureAwait(false);
        return await MatchRecordingVoicesAsync(recording, store.GetChunks(id), onlyUnassigned: true, ct,
            preserveSpeakerGroups: true).ConfigureAwait(false);
    }

    private async Task MatchPreviouslyUnknownAsync(CancellationToken ct)
    {
        if (voice is not IMeetingVoiceService meetingVoice) return;
        await WaitForVoiceWorkWindowAsync(ct).ConfigureAwait(false);
        var profiles = new List<string>();
        foreach (var person in (await voice.GetPersonsAsync(ct).ConfigureAwait(false)).Where(person => person.SampleCount > 0))
            profiles.AddRange((await voice.GetSamplesAsync(person.Id, ct).ConfigureAwait(false)).Where(sample => !sample.IsPaused).Select(sample => $"{person.Id:N}/{sample.Id:N}"));
        var revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"meeting-voice-v5/{OverlapPaddingMs}|" + meetingVoice.EmbeddingVersion + "|" + string.Join(',', profiles.Order(StringComparer.Ordinal)))));
        var completed = store.GetVoiceMatchCheckpoints(revision);
        foreach (var recording in VoiceCacheRecordings().Where(recording => recording.CombinedRecordingId is null))
        {
            if (recording.RetranscribeWithSeparateChannels.HasValue && store.GetChunks(recording.Id)
                    .Any(chunk => chunk.State == ChunkState.Completed && !completed.Contains(chunk.Id)))
                await PrepareRecordingVoiceCacheAsync(recording.Id, ct).ConfigureAwait(false);
            var changed = false;
            await EnterHistoricalVoiceAssignmentGateAsync(ct).ConfigureAwait(false);
            try
            {
                if (GetRecordingVisibility(recording.Id) != RecordingVisibility.Library) continue;
                var chunks = store.GetChunks(recording.Id);
                var ids = chunks.Where(chunk => chunk.State == ChunkState.Completed).Select(chunk => chunk.Id).ToArray();
                if (ids.All(completed.Contains)) continue;
                changed = await MatchRecordingVoicesAsync(recording, chunks, onlyUnassigned: true, ct).ConfigureAwait(false);
                var cache = store.GetSpeakerEmbeddings(recording.Id).ToLookup(entry => entry.ChunkId);
                store.SaveVoiceMatchCheckpoints(chunks.Where(chunk => chunk.State == ChunkState.Completed
                    && CachePreparationComplete(chunk, cache[chunk.Id])).Select(chunk => chunk.Id).ToArray(), revision);
            }
            finally { personAssignmentGate.Release(); }
            if (changed)
            {
                NotifyVoiceAdvisoriesChanged(recording.Id);
                Changed(recording.Id);
                await WriteAutomaticExportsAsync(recording.Id, ct).ConfigureAwait(false);
            }
            // Release the DB and assignment gate between meetings so user actions and capture can proceed.
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    private async Task CacheChunkVoicesAsync(Chunk chunk, IReadOnlyList<Utterance> lines, IEnumerable<CachedSpeakerEmbedding> cached,
        CancellationToken ct, bool deferToIdle = false)
    {
        if (voice is not IMeetingVoiceService meetingVoice || chunk.Sha256.Length != 64) return;
        var existing = cached.ToDictionary(entry => entry.Speaker, StringComparer.Ordinal);
        if (CachePreparationComplete(chunk, existing.Values)) return;
        var pending = new Dictionary<string, (VoiceMatchRequest Request, string Version)>(StringComparer.Ordinal);
        foreach (var scope in lines.Where(line => !string.IsNullOrWhiteSpace(line.RawSpeakerId)).GroupBy(line => line.RawSpeakerId!))
        {
            var ranges = MatchingRanges(scope, lines, chunk);
            if (ranges.Count == 0) continue;
            var clusteringOnly = ShortMatchingRanges(ranges);
            var version = ScopeInputVersion(meetingVoice, chunk, ranges, clusteringOnly);
            if (existing.TryGetValue(scope.Key, out var prior) && prior.InputVersion == version) continue;
            pending.Add(scope.Key, (new(chunk.RecordingId, chunk.Id, chunk.WavPath, scope.Key, ranges)
                { ExpectedSourceSha256 = chunk.Sha256, ClusteringOnly = clusteringOnly }, version));
        }
        foreach (var line in lines.Where(item => item.IsOverlapping))
        {
            foreach (var part in CleanOverlapSlices(line, lines, chunk, OverlapPaddingMs))
            {
                var key = part.CacheKey;
                var version = part.Version(meetingVoice, chunk);
                if (existing.TryGetValue(key, out var prior) && prior.InputVersion == version) continue;
                pending.Add(key, (new(chunk.RecordingId, chunk.Id, chunk.WavPath, key, [part.Range])
                    { ExpectedSourceSha256 = chunk.Sha256, OverlapDurationMs = part.OverlapMs }, version));
            }
        }
        try
        {
            var entries = new List<CachedSpeakerEmbedding>();
            if (pending.Count > 0 && chunk.SourceRecordingId is { } source)
            {
                var prior = store.GetSpeakerEmbeddings(source).ToLookup(entry => (entry.Speaker, entry.InputVersion));
                foreach (var (speaker, (_, version)) in pending.ToArray())
                {
                    var reused = prior[(speaker, version)].FirstOrDefault();
                    if (reused is null) continue;
                    entries.Add(reused with { ChunkId = chunk.Id });
                    pending.Remove(speaker);
                }
            }
            if (deferToIdle && pending.Count > 0) await WaitForVoiceWorkWindowAsync(ct).ConfigureAwait(false);
            var extracted = pending.Count == 0 ? [] : await meetingVoice.ExtractChunkEmbeddingsAsync(
                pending.Values.Select(entry => entry.Request).ToArray(), ct).ConfigureAwait(false);
            entries.AddRange(extracted.Select(scope => new CachedSpeakerEmbedding(chunk.Id, scope.SpeakerScopeKey,
                pending[scope.SpeakerScopeKey].Version, scope.Embedding)));
            if (extracted.Count == pending.Count) entries.Add(new(chunk.Id, "", CachePreparationVersion(meetingVoice, chunk), null));
            store.SaveSpeakerEmbeddings(entries);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Changed(chunk.RecordingId, "本地人物声音向量暂未保存：" + ex.Message);
        }
    }

    private bool CachePreparationComplete(Chunk chunk, IEnumerable<CachedSpeakerEmbedding> entries) =>
        voice is IMeetingVoiceService meetingVoice && entries.Any(entry => entry.Speaker.Length == 0 &&
            entry.InputVersion == CachePreparationVersion(meetingVoice, chunk));

    private string CachePreparationVersion(IMeetingVoiceService voice, Chunk chunk) =>
        $"{voice.EmbeddingVersion}/{chunk.Sha256.ToUpperInvariant()}/scope-ranges-v3/{OverlapPaddingMs}";

    private static bool ShortMatchingRanges(IReadOnlyList<TimeRange> ranges) =>
        ranges.Count != 0 && !ranges.Any(range => range.EndMs - range.StartMs >= MinimumEnrollmentMs);

    private static string ScopeInputVersion(IMeetingVoiceService voice, Chunk chunk, IReadOnlyList<TimeRange> ranges, bool clusteringOnly) =>
        VoiceMatchRequest.EmbeddingInputVersion(
            clusteringOnly ? voice.EmbeddingVersion + "/clustering-only-v1" : voice.EmbeddingVersion, chunk.Sha256, ranges);

    private async Task<bool> MatchRecordingVoicesAsync(Recording recording, IReadOnlyList<Chunk> chunks, bool onlyUnassigned,
        CancellationToken ct, IReadOnlySet<Guid>? affected = null, bool preserveSpeakerGroups = false)
    {
        if (voice is not IMeetingVoiceService meetingVoice) return false;
        var (raw, exclusions) = store.ReadTranscriptSpeech(recording.Id);
        var byChunk = chunks.Where(chunk => chunk.State == ChunkState.Completed).ToDictionary(chunk => chunk.Id);
        var rawByChunk = raw.ToLookup(line => line.ChunkId);
        var speech = new TranscriptSpeechFilter(exclusions).Visible(raw)
            .Where(line => byChunk.TryGetValue(line.ChunkId, out var chunk) && !TranscriptSpeechProjection.FallsInsideQuietAudio(line, chunk));
        var groups = speech.Where(line => TranscriptSpeechFilter.ChunkSpeakerKey(line) is not null)
            .OrderBy(line => line.StartMs ?? byChunk[line.ChunkId].StartMs).ThenBy(line => byChunk[line.ChunkId].Index)
            .ThenBy(line => line.Index).GroupBy(line => TranscriptSpeechFilter.ChunkSpeakerKey(line)!, StringComparer.Ordinal).ToArray();
        if (groups.Length == 0)
            return affected is not null && store.ApplyMeetingVoiceDecisions(recording.Id, new Dictionary<Guid, MeetingVoiceDecision>(),
                onlyUnassigned, libraryClock.GetUtcNow(), affected);
        var cache = store.GetSpeakerEmbeddings(recording.Id).ToDictionary(entry => (entry.ChunkId, entry.Speaker));
        var rangesByScope = new Dictionary<string, IReadOnlyList<TimeRange>>(StringComparer.Ordinal);
        // The vector is computed from at most 60 s of a scope's clean speech, but the name it yields applies to all of it.
        var coverageByScope = new Dictionary<string, IReadOnlyList<TimeRange>>(StringComparer.Ordinal);
        var missingScopeInputs = new HashSet<string>(StringComparer.Ordinal);
        var inputs = groups.Select(group =>
        {
            var first = group.First();
            var chunk = byChunk[first.ChunkId];
            var scope = rawByChunk[chunk.Id].Where(line => line.RawSpeakerId == first.RawSpeakerId).ToArray();
            var ranges = MatchingRanges(scope, rawByChunk[chunk.Id], chunk);
            rangesByScope.Add(group.Key, ranges);
            coverageByScope.Add(group.Key, CoverageRanges(scope, rawByChunk[chunk.Id], chunk));
            var clusteringOnly = ShortMatchingRanges(ranges);
            var prepared = cache.TryGetValue((chunk.Id, first.RawSpeakerId!), out var entry) && entry.InputVersion ==
                ScopeInputVersion(meetingVoice, chunk, ranges, clusteringOnly);
            if (!prepared && ranges.Count > 0) missingScopeInputs.Add(group.Key);
            var vector = prepared ? entry!.Embedding : null;
            var names = group.Where(line => !line.ExcludesGroupInheritedAudio)
                .Select(line => onlyUnassigned ? line.PersonId : line.ManualPersonId).OfType<Guid>().Distinct().ToArray();
            return new VoiceScopeEmbedding(group.Key, chunk.Id, vector)
            {
                RecordingId = chunk.SourceRecordingId ?? chunk.RecordingId,
                ConfirmedPersonId = names.Length == 1 ? names[0] : null,
                CanCluster = names.Length <= 1,
                ClusteringOnly = clusteringOnly,
                IsConfirmedMeetingAnchor = vector is not null && !clusteringOnly && names.Length == 1
                    && IsMeetingAnchor(names[0], group, scope, ranges),
                MicrophoneSelfPersonId = chunk.Channel == AudioChannel.Microphone ? chunk.MicrophoneSelfPersonId : null
            };
        }).ToArray();
        var principalMatches = await MatchOverlapSlicesAsync(groups.SelectMany(group => group).Where(line => line.IsOverlapping),
            byChunk, rawByChunk, cache, meetingVoice, ct).ConfigureAwait(false);
        if (preserveSpeakerGroups && principalMatches.Count == 0 && inputs.All(scope => scope.Embedding is null)) return false;
        var groupsWithoutAudio = groups.Zip(inputs)
            .Where(pair => pair.Second.Embedding is null)
            .SelectMany(pair => pair.First.Where(line => line.MeetingSpeakerKey is not null).Select(line => line.MeetingSpeakerKey!))
            .ToHashSet(StringComparer.Ordinal);

        var classifications = await meetingVoice.MatchCachedMeetingAsync(inputs, ct).ConfigureAwait(false);
        if (classifications.Count != groups.Length) throw new InvalidOperationException("本地人物向量的发言人范围不一致。");
        var rejected = groups.Zip(classifications).SelectMany(pair => pair.First.SelectMany(line =>
            (line.RejectedVoicePersonIds ?? []).Select(person => (pair.Second.ClusterKey, Person: person)))).ToHashSet();
        var decisions = new Dictionary<Guid, MeetingVoiceDecision>();
        var speakers = new Dictionary<string, int>(StringComparer.Ordinal);
        var usedNumbers = new HashSet<int>();
        bool KeepGroup(Utterance line) => line.MeetingSpeakerKey is { } key
            && (preserveSpeakerGroups || groupsWithoutAudio.Contains(key));
        // Old links lacking audio remain valid. Reserve their numbers before assigning new ones.
        foreach (var line in groups.SelectMany(group => group).Where(KeepGroup))
            if (line.MeetingSpeakerNumber is { } existing && !speakers.ContainsKey(line.MeetingSpeakerKey!) && usedNumbers.Add(existing))
                speakers.Add(line.MeetingSpeakerKey!, existing);
        var nextNumber = 1;
        foreach (var (group, classification) in groups.Zip(classifications))
        {
            if (!string.Equals(group.Key, classification.SpeakerScopeKey, StringComparison.Ordinal))
                throw new InvalidOperationException("本地人物向量的发言人范围不一致。");
            var match = classification.Match;
            if ((match.PersonId ?? match.AdvisoryPersonId) is { } candidate && rejected.Contains((classification.ClusterKey, candidate)))
                match = match with { PersonId = null, AdvisoryPersonId = null };
            var ranges = rangesByScope[group.Key];
            var (verified, selfScore) = classification.MicrophoneScopeMatch is { } local
                ? MicrophoneVoiceEvidence(byChunk[group.First().ChunkId], ranges, local, settings) : default;
            if (verified != match.PersonId) verified = null;
            foreach (var line in group)
            {
                var speakerKey = KeepGroup(line) ? line.MeetingSpeakerKey! : "meeting:" + classification.ClusterKey;
                if (!speakers.TryGetValue(speakerKey, out var speakerNumber))
                {
                    while (!usedNumbers.Add(nextNumber)) nextNumber++;
                    speakers.Add(speakerKey, speakerNumber = nextNumber++);
                }
                if (line.IsOverlapping)
                {
                    var chunk = byChunk[line.ChunkId];
                    var missingSlice = CleanOverlapSlices(line, rawByChunk[chunk.Id], chunk, OverlapPaddingMs).Any(slice =>
                        !cache.TryGetValue((chunk.Id, slice.CacheKey), out var stored) || stored.InputVersion != slice.Version(meetingVoice, chunk));
                    var supported = principalMatches.GetValueOrDefault(line.Id);
                    var identity = supported.Match?.PersonId ?? supported.Match?.AdvisoryPersonId;
                    if (identity is not null && (rejected.Contains((classification.ClusterKey, identity.Value))
                        || group.Any(other => other.ManualPersonId is { } known && known != identity)))
                        supported = default;
                    decisions.Add(line.Id, new(speakerKey, speakerNumber, supported.Match?.PersonId,
                        supported.Match?.AdvisoryPersonId, null) { PrincipalRanges = supported.Ranges, Evidence = supported.Match?.Evidence,
                            MissingInput = missingSlice, MeetingMatchedPersonId = match.PersonId });
                    continue;
                }
                if (line.RecognitionWarning is not null || !CoveredByVoiceRanges(line, coverageByScope[group.Key]))
                {
                    decisions.Add(line.Id, new(speakerKey, speakerNumber, null, null, null));
                    continue;
                }
                var covered = selfScore.HasValue;
                decisions.Add(line.Id, new(speakerKey, speakerNumber, match.PersonId, match.AdvisoryPersonId,
                    covered ? verified : null, covered ? selfScore : null) { Evidence = match.Evidence, MissingInput = missingScopeInputs.Contains(group.Key) });
            }
        }
        return store.ApplyMeetingVoiceDecisions(recording.Id, decisions, onlyUnassigned, libraryClock.GetUtcNow(), affected);
    }

    private const long MinimumEnrollmentMs = 2500;

    private static bool IsUnrestoredWeakEcho(Utterance line) => line.FoldedEchoReference.HasValue && !line.MicrophoneFilterRestored;

    private IReadOnlyList<TimeRange> EnrollmentRanges(IEnumerable<Utterance> selected, IReadOnlyList<Utterance> chunkLines,
        IReadOnlyList<Utterance> recordingLines, Chunk chunk)
    {
        var qualified = new List<Utterance>();
        foreach (var line in selected.Where(line => !line.ExcludesGroupInheritedAudio && !line.VoiceEnrollmentSuppressed && !IsUnrestoredWeakEcho(line)))
        {
            if (chunk.Channel != AudioChannel.Mixed && recordingLines.Any(other =>
                other.ChunkId != chunk.Id && other.StartMs < line.EndMs && line.StartMs < other.EndMs)) continue;
            var candidates = line.IsOverlapping && line.VoiceEnrollmentStartMs.HasValue && line.VoiceEnrollmentEndMs.HasValue
                ? CleanOverlapSlices(line, chunkLines, chunk, OverlapPaddingMs).Select(part => part.Range)
                : IsSingleVoice(line, chunkLines, chunk) ? [new TimeRange(line.LocalStartMs, line.LocalEndMs)] : [];
            foreach (var range in candidates)
            {
                var start = Math.Max(range.StartMs!.Value, line.VoiceEnrollmentStartMs ?? 0);
                var end = Math.Min(range.EndMs!.Value, line.VoiceEnrollmentEndMs ?? chunk.DurationMs);
                if (end - start >= (line.IsOverlapping ? 5000 : MinimumEnrollmentMs))
                    qualified.Add(line with { LocalStartMs = start, LocalEndMs = end, IsOverlapping = false });
            }
        }
        return ConfirmedVoiceRanges(qualified, chunk.DurationMs);
    }

    /// <summary>
    /// The lines a scope's name applies to, without the 60 s scoring limit of <see cref="MatchingRanges"/>. A sentence that
    /// only briefly overlaps another voice is still mostly this speaker, so it takes the scope's name as a whole.
    /// </summary>
    private static IReadOnlyList<TimeRange> CoverageRanges(IEnumerable<Utterance> group, IEnumerable<Utterance> chunkLines, Chunk chunk) =>
        MatchingRanges(group, chunkLines, chunk).Count == 0 ? []
            : ConfirmedVoiceRanges(group.Where(line => IsSingleVoice(line, chunkLines, chunk, useManualLabels: false)
                || BriefOverlapPieces(line, chunkLines, chunk).Count > 0), chunk.DurationMs);

    private const long BriefOverlapLimitMs = 1500;
    private const double BriefOverlapShare = 0.3;
    private const int BriefOverlapPaddingMs = 300;

    /// <summary>
    /// Clean parts of a sentence that shares at most 1.5 s (and under 30%) with other speech. The shared part and a short
    /// margin are cut out so the voice vector hears only this speaker. Empty for anything else.
    /// </summary>
    internal static IReadOnlyList<Utterance> BriefOverlapPieces(Utterance line, IEnumerable<Utterance> chunkLines, Chunk chunk)
    {
        if (!HasReliableVoiceRange(line, chunk.DurationMs) || string.IsNullOrWhiteSpace(line.RawSpeakerId)
            || chunk.NonSpeechRanges?.Any(range => line.LocalStartMs >= range.StartMs && line.LocalEndMs <= range.EndMs) == true) return [];
        long start = line.LocalStartMs!.Value, end = line.LocalEndMs!.Value;
        var shared = new List<(long Start, long End)>();
        foreach (var other in chunkLines)
        {
            if (other.Id == line.Id || !(other.LocalStartMs < end && start < other.LocalEndMs)) continue;
            if (other.TimingWarning is not null) return [];
            shared.Add((Math.Max(start, other.LocalStartMs!.Value), Math.Min(end, other.LocalEndMs!.Value)));
        }
        if (shared.Count == 0) return [];
        long sharedMs = 0, cursor = start;
        foreach (var (from, to) in shared.OrderBy(span => span.Start))
        {
            sharedMs += Math.Max(0, to - Math.Max(cursor, from));
            cursor = Math.Max(cursor, to);
        }
        if (sharedMs > BriefOverlapLimitMs || sharedMs > (end - start) * BriefOverlapShare) return [];
        var cut = shared.Select(span => (Start: span.Start - BriefOverlapPaddingMs, End: span.End + BriefOverlapPaddingMs))
            .Concat((chunk.NonSpeechRanges ?? []).Select(quiet => (Start: quiet.StartMs, End: quiet.EndMs)))
            .Where(span => span.End > start && span.Start < end).OrderBy(span => span.Start);
        var pieces = new List<Utterance>();
        cursor = start;
        foreach (var span in cut)
        {
            Add(cursor, Math.Min(end, span.Start));
            cursor = Math.Max(cursor, span.End);
        }
        Add(cursor, end);
        return pieces;

        void Add(long from, long to)
        {
            if (to - from >= VoiceMatchRequest.MinimumClusteringMs) pieces.Add(line with { LocalStartMs = from, LocalEndMs = to });
        }
    }

    private static IReadOnlyList<TimeRange> MatchingRanges(IEnumerable<Utterance> group, IEnumerable<Utterance> chunkLines, Chunk chunk)
    {
        var voiced = group.SelectMany(line => IsSingleVoice(line, chunkLines, chunk, useManualLabels: false)
            ? [line] : BriefOverlapPieces(line, chunkLines, chunk));
        var ranges = ConfirmedVoiceRanges(voiced, chunk.DurationMs);
        var remaining = (long)VoiceMatchRequest.MaximumScoredVoiceMs;
        var scored = new List<TimeRange>();
        foreach (var range in ranges)
        {
            if (remaining == 0) break;
            var start = range.StartMs!.Value;
            var duration = Math.Min(remaining, range.EndMs!.Value - start);
            scored.Add(new(start, start + duration));
            remaining -= duration;
        }
        return scored.Any(range => range.EndMs - range.StartMs >= VoiceMatchRequest.MinimumClusteringMs) ? scored : [];
    }

    private static bool IsMeetingAnchor(Guid person, IEnumerable<Utterance> visible, IReadOnlyList<Utterance> raw,
        IReadOnlyList<TimeRange> ranges)
    {
        if (!visible.Any(line => line.ManualPersonId == person && !line.IsOverlapping
            && line.TimingWarning is null && line.RecognitionWarning is null && !IsUnrestoredWeakEcho(line)
            && line.LocalStartMs is { } start && line.LocalEndMs is { } end
            && ranges.Any(range => Math.Min(Math.Min(line.VoiceEnrollmentEndMs ?? end, end), range.EndMs!.Value)
                - Math.Max(Math.Max(line.VoiceEnrollmentStartMs ?? start, start), range.StartMs!.Value) >= MinimumEnrollmentMs))) return false;
        var confirmedScope = visible.Select(line => line.Id).ToHashSet();
        // The cached scope may contain other sentences besides the one just confirmed.
        return !raw.Any(line => !line.IsOverlapping && line.TimingWarning is null
            && ranges.Any(range => range.StartMs < line.LocalEndMs && line.LocalStartMs < range.EndMs)
            && (!confirmedScope.Contains(line.Id) || line.RecognitionWarning is not null || IsUnrestoredWeakEcho(line)
                || line.ExplicitlyClearedIdentity || line.ManualPersonId is { } other && other != person));
    }

    private static bool IsSingleVoice(Utterance line, IEnumerable<Utterance> chunkLines, Chunk chunk, bool useManualLabels = true) =>
        HasReliableVoiceRange(line, chunk.DurationMs) && chunk.NonSpeechRanges?.Any(range =>
            line.LocalStartMs >= range.StartMs && line.LocalEndMs <= range.EndMs) != true &&
        !chunkLines.Any(other => other.Id != line.Id && other.LocalStartMs < line.LocalEndMs && line.LocalStartMs < other.LocalEndMs &&
            (other.IsOverlapping || other.RawSpeakerId != line.RawSpeakerId ||
                (useManualLabels && other.ManualPersonId is { } confirmed && confirmed != line.ManualPersonId)));
}
