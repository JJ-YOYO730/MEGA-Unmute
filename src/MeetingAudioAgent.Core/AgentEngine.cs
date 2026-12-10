using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Export;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Meetings.Storage;
using Microsoft.Data.Sqlite;
namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine : IAsyncDisposable
{
    private readonly AppPaths paths;
    private readonly AppSettings settings;
    private readonly SqliteRepository store;
    private readonly IAudioService audio;
    private readonly IAsrClient asr;
    private readonly IVoiceService voice;
    private readonly RecordingIntake intake;
    private readonly bool useCaptureExportRoot;
    private readonly SemaphoreSlim scanGate = new(1, 1);
    private readonly SemaphoreSlim personAssignmentGate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly AsrRequestPacer asrPacer;
    private Task? runner;
    private volatile bool paused;
    private bool disposed;
    public AgentEngine(AppPaths paths, AppSettings settings, SqliteRepository store, IAudioService audio, IAsrClient asr, IVoiceService voice, TimeProvider? timeProvider = null,
        bool enableHistoricalVoiceBackfill = false, IRecordingSpeechDetector? recordingSpeechDetector = null,
        bool maintainRecordingRetention = true, Action<string>? recycleAudio = null, Func<bool>? isVoiceWorkIdle = null,
        bool useCaptureExportRoot = true)
    {
        this.paths = paths; this.settings = settings; this.store = store; this.audio = audio; this.asr = asr; this.voice = voice;
        asrPacer = new(settings); intake = new(paths, settings, timeProvider);
        this.enableHistoricalVoiceBackfill = enableHistoricalVoiceBackfill;
        this.isVoiceWorkIdle = isVoiceWorkIdle;
        this.useCaptureExportRoot = useCaptureExportRoot;
        this.recordingSpeechDetector = recordingSpeechDetector;
        libraryClock = timeProvider ?? TimeProvider.System;
        this.maintainRecordingRetention = maintainRecordingRetention;
        this.recycleAudio = recycleAudio ?? WindowsAudioRecycleBin.Move;
    }
    public event EventHandler<AgentStateChangedEventArgs>? StateChanged;
    public bool IsPaused => paused;
    private void Changed(Guid? id = null, string? message = null)
    {
        WakePump();
        var args = new AgentStateChangedEventArgs(id, message);
        if (StateChanged is { } handlers) foreach (EventHandler<AgentStateChangedEventArgs> handler in handlers.GetInvocationList()) try { handler(this, args); } catch (Exception) {/* A UI subscriber cannot invalidate a persisted checkpoint. */}
    }
    public async Task InitializeAsync(CancellationToken ct = default, bool startScanner = true)
    {
        if (runner is not null) return;
        store.Initialize(); paths.EnsureDirectories();
        recoveringSavedResponses = true;
        try { await RecoverAsrRequestsAsync(ct); }
        finally { recoveringSavedResponses = false; }
        foreach (var recording in store.GetLibraryRecordings().Where(r => r.State == RecordingState.Preprocessing)) store.SaveRecording(recording with { State = RecordingState.Queued });
        runner = Task.Run(RunAsync);
        if (startScanner) StartScanner();
        Changed();
        if (enableHistoricalVoiceBackfill) QueueHistoricalVoiceWork(prepareHistoricalCache: true);
    }
    public Task<IReadOnlyList<RecordingSummary>> GetRecordingsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var minutesPending = meetingsForLibrary?.ProcessingMeetingIds();
        return Task.FromResult<IReadOnlyList<RecordingSummary>>(store.GetLibraryRecordings()
            .Select(recording => Summary(recording, minutesPending: minutesPending)).ToArray());
    }
    public async Task<IReadOnlyList<MeetingSourceSnapshot>> GetMeetingSourceSnapshotsAsync(CancellationToken ct = default)
        => GetMeetingSourceSnapshots(await GetMeetingPersonNamesAsync(ct).ConfigureAwait(false), ct);

    internal async Task<IReadOnlyDictionary<Guid, string>> GetMeetingPersonNamesAsync(CancellationToken ct)
        => (await voice.GetPersonsAsync(ct).ConfigureAwait(false)).ToDictionary(person => person.Id, person => person.Name);

    internal IReadOnlyList<MeetingSourceSnapshot> GetMeetingSourceSnapshots(IReadOnlyDictionary<Guid, string> names, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var snapshots = store.GetRecordingTranscriptSnapshots();
        return snapshots.Select(snapshot => new MeetingSourceSnapshot(snapshot, names)).ToArray();
    }
    private RecordingSummary Summary(Recording r, IReadOnlyList<Chunk>? chunks = null,
        RecordingExclusion? exclusion = null, IReadOnlySet<Guid>? minutesPending = null)
    {
        chunks ??= store.GetChunks(r.Id);
        var sources = store.GetSources(r.Id);
        var source = sources.FirstOrDefault();
        var modified = r.SegmentRecordingIds is { Count: > 0 } parts
            ? parts.SelectMany(store.GetSources).Select(item => (DateTimeOffset?)item.LastWriteUtc).Max()
            : source?.LastWriteUtc;
        var completed = chunks.Count(c => c.State == ChunkState.Completed);
        return new RecordingSummary(r.Id, r.Name, r.State, source?.Path, r.SnapshotPath, r.DurationMs,
            completed, chunks.Count, r.Error, r.ContentHash)
        {
            Visibility = exclusion?.Visibility ?? RecordingVisibility.Library,
            ExcludedAtUtc = exclusion?.SinceUtc, FilterReason = exclusion?.FilterReason,
            AudioWasRecycled = exclusion?.Audio.Any(item => item.Moved) == true,
            IsImported = r.SegmentRecordingIds is { Count: > 0 } ids
                ? ids.Select(store.GetRecording).Any(part => store.GetSources(part.Id).Any(item => !IsManagedSource(part, item)))
                : sources.Count == 0 ? r.Capture is null : sources.Any(item => !IsManagedSource(r, item)),
            DeletionBlockReason = DeletionBlockReason(r, chunks, minutesPending),
            SegmentCount = r.SegmentRecordingIds?.Count ?? 0, SegmentRecordingIds = r.SegmentRecordingIds, CombinedRecordingId = r.CombinedRecordingId,
            CanRetryFailed = exclusion is null && r.CombinedRecordingId is null
                && (r.State is RecordingState.Partial or RecordingState.Failed)
                && (chunks.Any(IsRetryableFailure) || r.State == RecordingState.Failed && chunks.Count == 0),
            CanRetranscribe = exclusion is null && CanRetranscribeRecording(r),
            SourceModifiedUtc = modified > DateTimeOffset.MinValue ? modified : null, Progress = GetAudioProgress(r, chunks, completed),
            ChannelLayout = r.ChannelLayout, MicrophoneSelfOnlyRequested = r.MicrophoneSelfOnlyRequested ?? settings.KeepOnlySelfOnMicrophone,
            CanConfigureMicrophoneFilter = CanConfigureRecordingMicrophoneFilter(r, chunks),
            CanToggleMicrophoneFilter = CanToggleRecordingMicrophoneFilter(r, chunks),
            CanRecheckStereoEcho = CanRecheckStereoEcho(r, chunks),
            CanRetranscribeByChannel = CanRetranscribeByChannel(r, chunks), AudioRetiredAtUtc = r.AudioRetiredAtUtc, SpeechProcessingNote = r.SpeechProcessingNote,
            RetranscriptionBlockReason = RetranscriptionBlockReason(r, chunks, sources, minutesPending),
            UsesSeparateChannels = chunks.Any(chunk => chunk.Channel != AudioChannel.Mixed),
            ProcessingReviewKey = ProcessingReviewKey(r, chunks)
        };
    }

    private static string? ProcessingReviewKey(Recording recording, IReadOnlyList<Chunk> chunks)
    {
        if (recording.State is not (RecordingState.Failed or RecordingState.Partial or RecordingState.Uncertain or RecordingState.SourceChanged))
            return null;
        if (recording.State == RecordingState.SourceChanged || chunks.Count == 0)
            return FormattableString.Invariant($"{recording.State}/{recording.PreparationStartedAtUtc:O}");
        var review = chunks.Where(chunk => chunk.State is ChunkState.Failed or ChunkState.ConfigurationError or ChunkState.SourceChanged
                || chunk.State == ChunkState.Uncertain && !chunk.UncertainResultKept)
            .Select(chunk => FormattableString.Invariant($"{chunk.Id:N}/{chunk.State}/{chunk.UserRetryRevision}/{chunk.AutomaticRetryCount}"))
            .ToArray();
        return review.Length == 0 ? null : string.Join(',', review);
    }

    public async Task<TranscriptDocument> GetTranscriptAsync(Guid recordingId, CancellationToken ct = default) =>
        await ReadTranscriptAsync(GetTranscriptRecording(recordingId), ct).ConfigureAwait(false);

    private async Task<TranscriptDocument> ReadTranscriptAsync(Recording recording, CancellationToken ct)
    {
        var recordingId = recording.Id;
        var people = await voice.GetPersonsAsync(ct);
        var chunks = store.GetChunks(recordingId);
        var attempts = chunks.SelectMany(chunk => store.GetAttempts(chunk.Id)).ToArray();
        var attemptCounts = attempts.GroupBy(attempt => attempt.ChunkId).ToDictionary(group => group.Key, group => group.Count());
        var (raw, exclusions) = store.ReadTranscriptSpeech(recordingId);
        var speech = new TranscriptSpeechFilter(exclusions);
        var names = people.ToDictionary(person => person.Id, person => person.Name);
        var projection = TranscriptSpeechProjection.Build(recording, chunks, raw);
        var speakerNumbers = TranscriptSpeechProjection.NumberUnclusteredSpeakers(projection.All);
        Utterance NumberSpeaker(Utterance line)
        {
            // Keep filter evidence in local storage and out of the transcript export contract.
            if (line.MicrophoneSelfScore.HasValue || line.MicrophoneFilterRestored)
                line = line with { MicrophoneSelfScore = null, MicrophoneFilterRestored = false };
            return speakerNumbers.TryGetValue(line.Id, out var number) ? line with { MeetingSpeakerNumber = number } : line;
        }
        var utterances = speech.Visible(projection.Visible).Select(NumberSpeaker).ToArray();

        var zone = settings.MeetingsTimeZoneId;
        DateTimeOffset? start;
        try
        {
            if (!new MeetingMinutesRepository(paths).TryGetMeetingStartTime(recordingId, out start))
                start = recording.Capture?.StartedAt ?? MeetingTime.FilenameStartUtc(recording.Name, zone);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            // When metadata is unavailable use relative timestamps; the saved start may have been cleared manually.
            start = null;
        }

        return new TranscriptDocument(Summary(recording, chunks, minutesPending: meetingsForLibrary?.ProcessingMeetingIds()), chunks.Select(chunk => new ChunkSummary(chunk.Id, chunk.Index, chunk.State,
            chunk.StartMs, chunk.DurationMs, chunk.WavPath, chunk.Error, attemptCounts.GetValueOrDefault(chunk.Id))
            { Channel = chunk.Channel, UncertainResultKept = chunk.UncertainResultKept }).ToArray(),
            utterances, names, attempts)
        {
            MeetingStartUtc = start, MeetingTimeZoneId = start.HasValue ? zone : null,
            Speakers = speech.Speakers(projection.Visible, chunks, names), AudioSkips = speech.Skippable(raw, chunks),
            AllUtterances = projection.All.Select(NumberSpeaker).ToArray(), NonSpeechRanges = projection.NonSpeechRanges, SpeechProcessingNote = projection.Note,
            MicrophoneFilterApplied = projection.MicrophoneFilterApplied, MicrophoneReview = projection.MicrophoneReview,
            MicrophoneFilterSafetyReason = projection.MicrophoneFilterSafetyReason
        };
    }

    public const string MissingTranscriptRecordingMessage = "该会议缺少原始录音记录，无法打开转写或试听。";

    private Recording GetTranscriptRecording(Guid recordingId)
    {
        var recording = store.FindRecording(recordingId) ?? throw new InvalidOperationException(MissingTranscriptRecordingMessage);
        EnsureRecordingVisible(recordingId);
        return recording;
    }

    private (string Json, string Version) CurrentConfiguration()
    {
        var json = JsonSerializer.Serialize(new ProcessingConfig(settings.ApiBaseUrl, settings.Workspace, settings.Model, settings.PreprocessingVersion)); return (json, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..24]);
    }
    public async Task ConfirmCompletedAsync(Guid recordingId, CancellationToken ct = default)
    {
        EnsureRecordingVisible(recordingId);
        foreach (var source in store.GetSources(recordingId)) { ct.ThrowIfCancellationRequested(); var version = await Task.Run(() => SourceSnapshot.CaptureVersion(source.Path, true), ct); store.SaveConfirmation(version); }
        await ScanAsync(ct);
    }
    public async Task EnqueueAsync(IEnumerable<Guid> recordingIds, CancellationToken ct = default)
    {
        await scanGate.WaitAsync(ct);
        try { await EnqueueInternalAsync(recordingIds, ct).ConfigureAwait(false); }
        finally { scanGate.Release(); }
    }
    private async Task EnqueueInternalAsync(IEnumerable<Guid> recordingIds, CancellationToken ct)
    {
        foreach (var id in recordingIds.Distinct())
        {
            ct.ThrowIfCancellationRequested(); var recording = store.GetRecording(id); var chunks = store.GetChunks(id);
            EnsureRecordingVisible(id);
            if (recording.CombinedRecordingId.HasValue) continue;
            if (recording.State == RecordingState.Completed || chunks.Count > 0 && chunks.All(c => c.State == ChunkState.Completed)) continue;
            if (recording.ContentHash is null || recording.SnapshotPath is null && recording.SegmentRecordingIds is not { Count: > 0 }
                || recording.State is RecordingState.WaitingStable or RecordingState.WaitingConfirmation or RecordingState.SourceChanged)
                throw new InvalidOperationException("录音尚未满足完成策略，请等待稳定或重新确认当前版本");
            if (chunks.Any(c => c.State == ChunkState.Uncertain)) throw new InvalidOperationException("存在结果不确定分片，请先逐片决定是否重发");
            if (chunks.Count == 0)
            {
                if (!await QueueScreenedRecordingAsync(recording, ct).ConfigureAwait(false)) continue;
            }
            else if (chunks.Any(c => c.State == ChunkState.Pending)) store.SaveRecording(recording with { State = RecordingState.Transcribing, Error = null });
            Changed(id);
        }
    }
    public void Pause() { paused = true; Changed(message: "队列已暂停；在途请求仍会保存响应"); }
    public void Resume() { paused = false; Changed(message: "队列已恢复"); }
    public async Task RetryChunkAsync(Guid chunkId, CancellationToken ct = default)
    {
        await scanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var chunk = store.GetChunk(chunkId);
            EnsureRecordingVisible(chunk.RecordingId);
            if (chunk.State == ChunkState.Uncertain) throw new InvalidOperationException("结果不确定必须使用明确重发决定");
            if (!IsRetryableFailure(chunk)) throw new InvalidOperationException("仅失败分片可以重试");
            QueueManualRetry(chunk);
        }
        finally { scanGate.Release(); }
    }

    private static bool IsRetryableFailure(Chunk chunk) => chunk.State is ChunkState.Failed or ChunkState.ConfigurationError;

    /// <returns>The number of Library recordings for which work was queued.</returns>
    public async Task<int> RetryFailedChunksAsync(IReadOnlyCollection<Guid> recordingIds, CancellationToken ct = default)
    {
        var queued = 0;
        await scanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var id in recordingIds.Distinct())
            {
                ct.ThrowIfCancellationRequested();
                if (store.FindRecording(id) is not { CombinedRecordingId: null } recording
                    || GetRecordingVisibility(id) != RecordingVisibility.Library) continue;

                var chunks = store.GetChunks(id);
                if (chunks.Count == 0)
                {
                    if (recording.State != RecordingState.Failed || recording.ContentHash is null || recording.SnapshotPath is null
                        || !await QueueScreenedRecordingAsync(recording, ct).ConfigureAwait(false)) continue;
                    Changed(id);
                }
                else
                {
                    var failed = chunks.Where(IsRetryableFailure).ToArray();
                    if (failed.Length == 0) continue;
                    foreach (var chunk in failed) QueueManualRetry(chunk);
                }
                queued++;
            }
            return queued;
        }
        finally { scanGate.Release(); }
    }
    public async Task ResolveUncertainAsync(Guid chunkId, bool resend, CancellationToken ct = default)
    {
        await scanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var chunk = store.GetChunk(chunkId);
            EnsureRecordingVisible(chunk.RecordingId);
            if (chunk.State != ChunkState.Uncertain) throw new InvalidOperationException("该分片并非结果不确定状态");
            if (resend) QueueManualRetry(chunk);
            else if (!chunk.UncertainResultKept)
            {
                store.SaveChunk(chunk with { UncertainResultKept = true });
                Changed(chunk.RecordingId);
            }
        }
        finally { scanGate.Release(); }
    }
    private void QueueManualRetry(Chunk chunk)
    {
        store.SaveChunk(chunk with { State = ChunkState.Pending, Error = null, NextAttemptAtUtc = null,
            AutomaticRetryCount = 0, ManualRetryRequested = true, UncertainResultKept = false,
            UserRetryRevision = chunk.UserRetryRevision + 1 });
        RefreshRecording(chunk.RecordingId);
    }
    internal void ReportScanFailure(Exception error)
    {
        System.Diagnostics.Trace.TraceError("{0}", error);
        try { File.AppendAllText(Path.Combine(paths.DataRoot, "scan-errors.log"), $"{DateTimeOffset.UtcNow:O} {error}\n"); }
        catch (Exception logError) { System.Diagnostics.Trace.TraceError("{0}", logError); }
        Changed(message: "目录检查失败：" + error.Message);
    }
    internal bool IsLibraryRelevant(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var marker = settings.CompletionMarkerSuffix;
        if (!string.IsNullOrEmpty(marker) && path.EndsWith(marker, StringComparison.OrdinalIgnoreCase)) return true;
        if (path.EndsWith(".capture.json", StringComparison.OrdinalIgnoreCase)) return true;
        var extension = Path.GetExtension(path);
        return settings.AudioExtensions.Any(audio => string.Equals(audio, extension, StringComparison.OrdinalIgnoreCase));
    }
    private async Task MatchLegacyChunkAsync(Chunk chunk, CancellationToken ct)
    {
        var utterances = store.GetUtterances(chunk.RecordingId).Where(u => u.ChunkId == chunk.Id && !u.IsLocked);
        foreach (var group in utterances.GroupBy(u => !string.IsNullOrWhiteSpace(u.RawSpeakerId) ? "speaker:" + u.RawSpeakerId : "unknown:" + u.Id))
        {
            var reliable = ConfirmedVoiceRanges(group.Where(u => !string.IsNullOrWhiteSpace(u.RawSpeakerId)
                && !TranscriptSpeechProjection.FallsInsideQuietAudio(u, chunk)), chunk.DurationMs);
            VoiceMatchResult match = new(null, null, null, "没有可靠的单人声音区间");
            await personAssignmentGate.WaitAsync(ct);
            try
            {
                if (reliable.Count > 0)
                {
                    try
                    {
                        match = await voice.MatchAsync(new(chunk.RecordingId, chunk.Id, chunk.WavPath, $"{chunk.RecordingId:N}/{chunk.Id:N}/{group.Key}", reliable)
                        { ExpectedSourceSha256 = chunk.Sha256, MicrophoneSelfPersonId = chunk.MicrophoneSelfPersonId }, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Changed(chunk.RecordingId, "本地人物匹配暂不可用：" + ex.Message);
                        continue;
                    }
                }
                if (match.RetryableFailure) continue;
                var (verified, selfScore) = MicrophoneVoiceEvidence(chunk, reliable, match, settings);
                var covered = selfScore.HasValue ? group.Where(line => CoveredByVoiceRanges(line, reliable)).Select(line => line.Id).ToHashSet() : null;
                store.ApplyVoiceMatch(group.Select(u => u.Id), match, onlyUnassigned: false, verified, selfScore, covered);
            }
            finally { personAssignmentGate.Release(); }
        }
    }
    private RecordingState RefreshRecording(Guid id)
    {
        var updated = store.RefreshRecordingState(id);
        if (!recoveringSavedResponses && enableHistoricalVoiceBackfill && (updated.State == RecordingState.Partial
            || updated.State == RecordingState.Completed && updated.RetranscribeWithSeparateChannels.HasValue))
            QueueHistoricalVoiceWork();
        Changed(id);
        return updated.State;
    }
    public Task UpdateTextAsync(Guid utteranceId, string? editedText, CancellationToken ct = default) =>
        UpdateTextsAsync([(utteranceId, editedText)], ct);

    public async Task UpdateTextsAsync(IReadOnlyList<(Guid UtteranceId, string? EditedText)> edits, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var id in store.UpdateUtteranceTexts(edits, ct))
        {
            NotifyVoiceAdvisoriesChanged(id);
            Changed(id);
            await WriteAutomaticExportsAsync(id, ct);
        }
    }
    public async Task AssignPersonAsync(IEnumerable<Guid> utteranceIds, Guid? personId, bool isLocked, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        ct = linked.Token;
        await personAssignmentGate.WaitAsync(ct);
        try
        {
            foreach (var id in store.AssignUtterancePerson(utteranceIds, personId, isLocked))
            {
                store.InvalidateVoiceMatch(id);
                NotifyVoiceAdvisoriesChanged(id);
                Changed(id);
                await WriteAutomaticExportsAsync(id, ct);
            }
        }
        finally { personAssignmentGate.Release(); }
    }
    /// <summary>Saves an explicit user confirmation before trying optional local voice enrollment.</summary>
    public async Task<PersonAssignmentResult> ConfirmPersonAssignmentAsync(Guid recordingId, IEnumerable<Guid> utteranceIds,
        Guid? personId, bool isLocked, bool learnVoice = true, CancellationToken ct = default, bool onlyUnidentified = false, TimeRange? confirmedClip = null, bool reconcileSources = false)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        ct = linked.Token;
        var ids = utteranceIds.ToHashSet();
        await personAssignmentGate.WaitAsync(ct);
        try
        {
            var selected = store.GetUtterances(recordingId).Where(line => ids.Contains(line.Id)).ToArray();
            if (selected.Length == 0 || selected.Length != ids.Count)
                throw PersonAssignmentValidationError("所选转写已变化，请刷新后重新确认人物归属。");
            if (onlyUnidentified)
            {
                if (selected.Length != 1 || personId is null || !PersonIdentitySuggestions.IsUnnamed(selected[0]) || selected[0].IsOverlapping
                    || !new TranscriptSpeechFilter(store.GetSpeakerExclusions(recordingId)).Visible(selected).Any()
                    || !(await voice.GetPersonsAsync(ct)).Any(person => person.Id == personId))
                    throw PersonAssignmentValidationError("发言的人物归属已变化。请重新核对当前句。");
            }

            if (confirmedClip is not null && (selected.Length != 1 || !learnVoice || confirmedClip.IsOverlapping ||
                confirmedClip.StartMs is not { } from || confirmedClip.EndMs is not { } to || from >= to ||
                selected[0].TimingWarning is not null || selected[0].LocalStartMs is not { } begin || from < begin ||
                selected[0].LocalEndMs is not { } end || to > end))
                throw PersonAssignmentValidationError("请选中一句，并确认该句时间范围内的清晰切片。");
            return await SaveConfirmedPersonAssignmentAsync(recordingId, selected, personId, isLocked, learnVoice, ct,
                confirmedClip is null ? null : new Dictionary<Guid, TimeRange> { [selected[0].Id] = confirmedClip },
                confirmedClip is null ? "manual-lines" : "manual-clip", reconcileSources);
        }
        finally { personAssignmentGate.Release(); }
    }

    private static readonly object PersonAssignmentValidationMarker = new();

    public static bool IsPersonAssignmentValidationError(InvalidOperationException error) =>
        error.Data.Contains(PersonAssignmentValidationMarker);

    private static InvalidOperationException PersonAssignmentValidationError(string message)
    {
        var error = new InvalidOperationException(message);
        error.Data[PersonAssignmentValidationMarker] = true;
        return error;
    }

    private async Task<PersonAssignmentResult> SaveConfirmedPersonAssignmentAsync(Guid recordingId, IReadOnlyList<Utterance> selected,
        Guid? personId, bool isLocked, bool learnVoice, CancellationToken ct,
        IReadOnlyDictionary<Guid, TimeRange>? coverage = null, string basis = "manual-lines", bool reconcileSources = false)
    {
        store.AssignUtterancePerson(selected.Select(line => line.Id), personId, isLocked, learnVoice, coverage, basis);
        store.InvalidateVoiceMatch(recordingId);
        NotifyVoiceAdvisoriesChanged(recordingId);
        var sampleCount = 0;
        string? warning = null;
        var reused = 0;
        if (learnVoice || reconcileSources)
        {
            warning = await RetireCorrectedSamplesAsync(recordingId, selected, personId, coverage, ct);
            if (learnVoice && personId is { } confirmedPerson && warning is null)
                (sampleCount, reused, warning) = await LearnConfirmedVoiceAsync(recordingId, selected, confirmedPerson, ct);
        }
        if (personId.HasValue && voice is IMeetingVoiceService)
        {
            try
            {
                // The assignment gate is already held. Keep the current meeting's work off the UI dispatcher.
                if (await Task.Run(() => RematchConfirmedMeetingAsync(recordingId, ct), ct))
                    NotifyVoiceAdvisoriesChanged(recordingId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warning ??= "人物归属已保存，本场声音匹配暂未更新。";
            }
        }
        if (learnVoice || reconcileSources || personId.HasValue) QueueHistoricalVoiceWork();
        Changed(recordingId);
        await WriteAutomaticExportsAsync(recordingId, ct);
        return new(selected.Count, sampleCount, warning) { ReusedCount = reused };
    }
    private async Task<string?> RetireCorrectedSamplesAsync(Guid recordingId, IReadOnlyList<Utterance> selected, Guid? personId,
        IReadOnlyDictionary<Guid, TimeRange>? coverage, CancellationToken ct)
    {
        var durations = store.GetChunks(recordingId).ToDictionary(chunk => chunk.Id, chunk => chunk.DurationMs);
        var addressed = selected.Where(line => coverage is null || coverage.ContainsKey(line.Id)).Select(line =>
            coverage?.GetValueOrDefault(line.Id) is { } clip ? line with { LocalStartMs = clip.StartMs, LocalEndMs = clip.EndMs } : line);
        var corrected = addressed.Where(line => durations.TryGetValue(line.ChunkId, out var duration) && line.TimingWarning is null &&
            line.LocalStartMs >= 0 && line.LocalEndMs > line.LocalStartMs && line.LocalEndMs <= duration)
            .ToLookup(line => line.ChunkId);
        if (corrected.Count == 0) return null;

        try
        {
            // A prior confirmation may already have committed a new person before sample cleanup
            // failed. Reconcile against stored sample provenance on every explicit confirmation.
            var people = await voice.GetPersonsAsync(ct);
            foreach (var other in people.Where(person => person.Id != personId && person.SampleCount > 0))
            {
                var samples = await voice.GetSamplesAsync(other.Id, ct);
                foreach (var sample in samples.Where(sample => sample.FromAssignment && sample.RecordingId == recordingId))
                {
                    if (sample.ChunkId is not { } chunkId || !corrected[chunkId].Any(line => sample.Components.Count > 0
                            ? sample.Components.Any(part => part.UtteranceId == line.Id && part.StartMs < line.LocalEndMs && line.LocalStartMs < part.EndMs)
                            : !line.IsOverlapping && sample.Ranges.Any(range => range.StartMs < line.LocalEndMs && line.LocalStartMs < range.EndMs)))
                        continue;
                    // Only the same correction may retry this rebuild after interruption. A later correction
                    // must work on the active successor and must never resurrect an already retired component.
                    var eventData = string.Join("|", corrected[chunkId].OrderBy(line => line.Id).Select(line =>
                        FormattableString.Invariant($"{line.Id:N}/{line.LocalStartMs}/{line.LocalEndMs}"))) + personId?.ToString("N");
                    var pending = VoiceSampleInfo.SourceCorrectionPending + Convert.ToHexString(
                        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(eventData)));
                    if (sample.IsPaused && sample.ReviewReason != pending) continue;
                    if (!sample.IsPaused)
                        await voice.ReviewSampleAsync(sample, sample.PersonId, true, pending, ct);
                    var suspended = sample with { IsPaused = true, ReviewReason = pending };
                    if (sample.Components.Count == 0)
                    {
                        await voice.ReviewSampleAsync(suspended, sample.PersonId, true, VoiceSampleInfo.SourceCorrectionReason, ct);
                        continue;
                    }
                    var remaining = sample.Components.SelectMany(part =>
                    {
                        var change = corrected[chunkId].FirstOrDefault(line => line.Id == part.UtteranceId);
                        if (change is null || part.StartMs >= change.LocalEndMs || change.LocalStartMs >= part.EndMs)
                            return new[] { part };
                        var untouched = new List<VoiceSampleComponent>(2);
                        if (change.LocalStartMs!.Value - part.StartMs >= MinimumEnrollmentMs)
                            untouched.Add(part with { EndMs = change.LocalStartMs.Value });
                        if (part.EndMs - change.LocalEndMs!.Value >= MinimumEnrollmentMs)
                            untouched.Add(part with { StartMs = change.LocalEndMs.Value });
                        return untouched.ToArray();
                    }).ToArray();
                    var lines = store.GetUtterances(recordingId).Where(line => line.ChunkId == chunkId).ToDictionary(line => line.Id);
                    remaining = remaining.Where(part => lines.TryGetValue(part.UtteranceId, out var line) && !line.ExcludesGroupInheritedAudio && !IsUnrestoredWeakEcho(line) &&
                        line.TimingWarning is null && (line.ManualPersonId == sample.PersonId && !line.VoiceEnrollmentSuppressed &&
                            part.StartMs >= (line.VoiceEnrollmentStartMs ?? line.LocalStartMs) &&
                            part.EndMs <= (line.VoiceEnrollmentEndMs ?? line.LocalEndMs) ||
                            coverage?.GetValueOrDefault(part.UtteranceId) is { } correctedClip &&
                            (part.EndMs <= correctedClip.StartMs || part.StartMs >= correctedClip.EndMs))).ToArray();
                    if (remaining.Length > 0)
                    {
                        var chunk = store.GetChunks(recordingId).Single(item => item.Id == chunkId);
                        await voice.RegisterConfirmedSampleAsync(new(sample.PersonId, recordingId, chunkId, chunk.WavPath,
                            remaining.Select(part => new TimeRange(part.StartMs, part.EndMs)).Distinct().OrderBy(range => range.StartMs).ToArray(), true)
                        { FromAssignment = true, Components = remaining, ExpectedSourceSha256 = chunk.Sha256, ReplacingPausedSampleId = sample.Id }, ct);
                    }
                    await voice.ReviewSampleAsync(suspended, sample.PersonId, true, VoiceSampleInfo.SourceCorrectionReason, ct);
                }
            }
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "旧声音样本暂未清理。再次确认当前归属可以重试。 " + ex.Message;
        }
    }
    private IReadOnlyList<VoiceSampleComponent> EnrollmentComponents(IEnumerable<Utterance> lines, Chunk chunk,
        IReadOnlyList<Utterance> chunkLines, IReadOnlyList<Utterance> recordingLines) =>
        lines.SelectMany(line => EnrollmentRanges([line], chunkLines, recordingLines, chunk)
            .Select(range => new VoiceSampleComponent(line.Id, chunk.SourceRecordingId ?? chunk.RecordingId, chunk.Channel.ToString(),
                chunk.StartMs, line.LocalStartMs!.Value, line.LocalEndMs!.Value, range.StartMs!.Value, range.EndMs!.Value,
                line.VoiceConfirmationBasis ?? "historical-manual", line.IsOverlapping))).ToArray();

    private async Task<(int Count, int Reused, string? Warning)> LearnConfirmedVoiceAsync(Guid recordingId, IReadOnlyList<Utterance> selection,
        Guid personId, CancellationToken ct)
    {
        var scopes = selection.Select(TranscriptSpeechFilter.ChunkSpeakerKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var explicitlySelected = selection.Select(line => line.Id).ToHashSet();
        var (raw, exclusions) = store.ReadTranscriptSpeech(recordingId);
        var all = raw.ToLookup(line => line.ChunkId);
        var confirmedByChunk = new TranscriptSpeechFilter(exclusions).Visible(raw)
            .Where(line => line.ManualPersonId == personId && line.IdentitySource == IdentitySource.Manual &&
                (explicitlySelected.Contains(line.Id) || TranscriptSpeechFilter.ChunkSpeakerKey(line) is { } scope && scopes.Contains(scope)))
            .ToLookup(line => line.ChunkId);

        var sampleCount = 0;
        string? warning = null;
        var reused = new HashSet<Guid>();
        foreach (var chunk in store.GetChunks(recordingId).Where(chunk => chunk.State == ChunkState.Completed))
        {
            var ranges = EnrollmentRanges(confirmedByChunk[chunk.Id], all[chunk.Id].ToArray(), raw, chunk);
            if (ranges.Count == 0) continue;
            try
            {
                var registration = await voice.RegisterConfirmedSampleAsync(new(personId, recordingId, chunk.Id, chunk.WavPath, ranges, UserConfirmed: true)
                {
                    FromAssignment = true,
                    Components = EnrollmentComponents(confirmedByChunk[chunk.Id], chunk, all[chunk.Id].ToArray(), raw),
                    ExpectedSourceSha256 = chunk.Sha256
                }, ct);
                reused.UnionWith(registration.ReusedSampleIds);
                if (registration.Sample.IsPaused) warning ??= "样本已暂停，请在人物页试听复核。" + registration.Sample.ReviewReason;
                else if (registration.Added) sampleCount++;
                else reused.Add(registration.Sample.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warning ??= "这次未能保存部分声音样本。 " + ex.Message;
            }
        }
        if (sampleCount == 0 && reused.Count == 0 && warning is null)
            warning = "没有时长至少 2.5 秒的清晰单人发言，可再确认同一说话人的其他片段。";
        return (sampleCount, reused.Count, warning);
    }
    internal static IReadOnlyList<TimeRange> ConfirmedVoiceRanges(IEnumerable<Utterance> lines, long chunkDurationMs)
    {
        const int maximumRanges = 256;
        var ranges = new List<TimeRange>();
        foreach (var line in lines.Where(line => HasReliableVoiceRange(line, chunkDurationMs)).OrderBy(line => line.LocalStartMs))
        {
            var start = line.LocalStartMs!.Value;
            var end = line.LocalEndMs!.Value;
            // Adjacent intervals for the manually confirmed person can share a single source range.
            if (ranges.Count > 0 && ranges[^1].EndMs is { } previousEnd && start <= previousEnd)
                ranges[^1] = ranges[^1] with { EndMs = Math.Max(previousEnd, end) };
            else if (ranges.Count < maximumRanges)
                ranges.Add(new(start, end));
            else
                break;
        }
        return ranges;
    }
    internal static bool HasReliableVoiceRange(Utterance line, long chunkDurationMs) =>
        line.TimingWarning is null && !line.IsOverlapping && line.LocalStartMs is { } start && line.LocalEndMs is { } end &&
        start >= 0 && end > start && end <= chunkDurationMs;
    public async Task RematchAsync(Guid recordingId, CancellationToken ct = default)
    {
        EnsureRecordingVisible(recordingId);
        var chunks = store.GetChunks(recordingId);
        if (voice is IMeetingVoiceService)
        {
            await personAssignmentGate.WaitAsync(ct);
            try
            {
                await PrepareRecordingVoiceCacheAsync(recordingId, ct, deferToIdle: false);
                await MatchRecordingVoicesAsync(store.GetRecording(recordingId), chunks, onlyUnassigned: false, ct);
            }
            finally { personAssignmentGate.Release(); }
            NotifyVoiceAdvisoriesChanged(recordingId);
        }
        else
        {
            foreach (var chunk in chunks.Where(chunk => chunk.State == ChunkState.Completed)) await MatchLegacyChunkAsync(chunk, ct);
        }
        Changed(recordingId);
        await WriteAutomaticExportsAsync(recordingId, ct);
    }
    public async Task MergePersonsAsync(Guid sourcePersonId, Guid targetPersonId, CancellationToken ct = default)
    {
        if (sourcePersonId == targetPersonId) throw new ArgumentException("请选择两个不同人物");
        await personAssignmentGate.WaitAsync(ct);
        try
        {
            await voice.MergePersonsAsync(sourcePersonId, targetPersonId, ct);
            UpdatePersonReferences(sourcePersonId, targetPersonId, "人物合并");
        }
        finally { personAssignmentGate.Release(); }
        QueueHistoricalVoiceWork();
        await RefreshExportsAsync(ct: ct);
    }
    public async Task DeletePersonAsync(Guid personId, CancellationToken ct = default)
    {
        await personAssignmentGate.WaitAsync(ct);
        try
        {
            await voice.DeletePersonAsync(personId, ct);
            UpdatePersonReferences(personId, null, "人物删除");
        }
        finally { personAssignmentGate.Release(); }
        QueueHistoricalVoiceWork();
        await RefreshExportsAsync(ct: ct);
    }
    private void UpdatePersonReferences(Guid source, Guid? target, string reason)
    {
        foreach (var id in store.ReplacePersonReferences(source, target, reason))
        {
            NotifyVoiceAdvisoriesChanged(id);
            Changed(id);
        }
    }
    public async Task<ExportResult> ExportAsync(Guid recordingId, ExportFormat format, string destinationPath, CancellationToken ct = default) => ExportService.Export(await GetTranscriptAsync(recordingId, ct), format, destinationPath);
    public async Task RefreshExportsAsync(Guid? recordingId = null, CancellationToken ct = default)
    {
        foreach (var recording in store.GetLibraryRecordings().Where(r => recordingId is null || r.Id == recordingId)) await WriteAutomaticExportsAsync(recording.Id, ct);
        NotifyVoiceAdvisoriesChanged(recordingId);
        Changed(recordingId);
    }
    private readonly SemaphoreSlim exportGate = new(1, 1);

    private readonly HashSet<Guid> pendingTranscriptExports = [];
    private Task? scheduledTranscriptExports;

    internal void ScheduleTranscriptExport(Guid recordingId)
    {
        lock (pendingTranscriptExports)
        {
            if (disposed) return;
            pendingTranscriptExports.Add(recordingId);
            scheduledTranscriptExports ??= Task.Run(DrainTranscriptExportsAsync);
        }
    }

    private async Task DrainTranscriptExportsAsync()
    {
        while (true)
        {
            await Task.Delay(250).ConfigureAwait(false);
            Guid[] batch;
            lock (pendingTranscriptExports)
            {
                batch = pendingTranscriptExports.ToArray();
                pendingTranscriptExports.Clear();
            }
            foreach (var id in batch)
            {
                try { await WriteAutomaticExportsAsync(id, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception error) { Changed(id, "自动导出失败，转写结果仍已保存在本机数据库：" + error.Message); }
            }
            lock (pendingTranscriptExports)
            {
                if (pendingTranscriptExports.Count > 0) continue;
                scheduledTranscriptExports = null;
                return;
            }
        }
    }

    private static Dictionary<string, string> ResponseFiles(IEnumerable<(int Index, Attempt Attempt)> attempts)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (index, attempt) in attempts)
            if (attempt.RawResponsePath is { } source)
                files[FormattableString.Invariant($"chunk-{index:D5}-attempt-{attempt.Number:D3}.json")] = source;
        return files;
    }

    private async Task PurgeTranscriptExportsAsync(Guid recordingId, CancellationToken ct)
    {
        var archive = new TranscriptExportArchive(paths.DataRoot);
        if (archive.NeedsLegacyVerification(recordingId) is not { } verifyLegacy) return;
        var chunks = store.GetChunks(recordingId);
        var responses = ResponseFiles(chunks.SelectMany(c => store.GetAttempts(c.Id).Select(a => (c.Index, a))));
        TranscriptDocument? legacy = null;
        if (verifyLegacy)
        {
            // Older private indexes only recorded the directory. Compare its files against the database
            // before purging, even though the recording has already moved to Recently Deleted.
            legacy = await ReadTranscriptAsync(store.GetRecording(recordingId), ct).ConfigureAwait(false);
            if (chunks.Any(c => c.Channel != AudioChannel.Mixed)) legacy = legacy with { Attempts = null };
        }
        archive.Purge(recordingId, responses, legacy);
    }

    private async Task WriteAutomaticExportsAsync(Guid recordingId, CancellationToken ct)
    {
        await exportGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (pendingTranscriptExports) pendingTranscriptExports.Remove(recordingId);
            if (GetRecordingVisibility(recordingId) != RecordingVisibility.Library || store.FindRecording(recordingId) is not { } recording) return;
            var document = await ReadTranscriptAsync(recording, ct).ConfigureAwait(false);
            var split = document.Chunks.Any(chunk => chunk.Channel != AudioChannel.Mixed);
            var filtered = document.Speakers.Any(s => s.IsExcluded) || document.AllUtterances.Count > document.Utterances.Count;
            var archive = new TranscriptExportArchive(paths.DataRoot);
            var indexes = document.Chunks.ToDictionary(c => c.Id, c => c.Index);
            var responses = ResponseFiles((document.Attempts ?? []).Select(a => (indexes[a.ChunkId], a)));
            if (filtered)
            {
                archive.RetireIndexedResponses(recordingId, responses);
                if (useCaptureExportRoot)
                    TranscriptExportArchive.RetireLegacyCaptureResponses(recording, paths.ResponsesDirectory, responses);
            }
            if (split && (recording.State != RecordingState.Completed || document.Chunks.Any(chunk => chunk.State != ChunkState.Completed))) return;
            if (document.Utterances.Count == 0 && !filtered) return;
            string? savedTitle = null;
            try { savedTitle = new MeetingMinutesRepository(paths).GetTranscriptExportTitle(recordingId); }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                // The transcript is still exportable when the meeting's optional title is unavailable.
            }
            var title = MeetingTitles.ForTranscriptExport(savedTitle, recording.Capture?.Title, recording.Name,
                recording.SegmentRecordingIds is { Count: > 0 });
            var localStart = MeetingTime.AtOffset(document.MeetingStartUtc, 0, document.MeetingTimeZoneId);
            var omitResponses = split || filtered;
            var outputRoot = (useCaptureExportRoot ? recording.Capture?.ResultsDirectory : null) ?? settings.OutputDirectory;
            var targetFolder = archive.Write(outputRoot, recordingId, localStart, title,
                omitResponses ? document with { Attempts = null } : document, responses, omitResponses);
            RelocateOwnedRawAudio(recording, outputRoot, targetFolder, localStart, title);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Changed(recordingId, "自动导出失败，转写结果仍已保存在本机数据库：" + ex.Message); }
        finally { exportGate.Release(); }
    }

    private void RelocateOwnedRawAudio(Recording recording, string outputRoot, string targetFolder, DateTimeOffset? localStart, string title)
    {
        if (recording.Capture is null && (recording.SegmentRecordingIds is null or { Count: 0 })) return;
        var normalizedRoot = PathPolicy.Normalize(outputRoot);
        var targetRecIds = recording.SegmentRecordingIds is { Count: > 0 } segs ? segs : [recording.Id];
        var ownedSources = new List<SourceVersion>();
        foreach (var rid in targetRecIds)
        {
            foreach (var src in store.GetSources(rid))
            {
                if (!File.Exists(src.Path)) continue;
                var normSrc = PathPolicy.Normalize(src.Path);
                if (!PathPolicy.IsWithinNormalized(normSrc, normalizedRoot)) continue;
                if (normSrc.Contains(Path.DirectorySeparatorChar + UnifiedArchiveLayout.LegacyCleanupDirectoryName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    continue;
                ownedSources.Add(src);
            }
        }
        if (ownedSources.Count == 0) return;

        Directory.CreateDirectory(targetFolder);
        for (var i = 0; i < ownedSources.Count; i++)
        {
            var src = ownedSources[i];
            var ext = Path.GetExtension(src.Path);
            var desiredName = UnifiedArchiveLayout.RawAudioFileName(localStart, title, string.IsNullOrWhiteSpace(ext) ? ".mp3" : ext,
                ownedSources.Count > 1 ? i + 1 : null);
            var desiredPath = Path.Combine(targetFolder, desiredName);
            if (StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(src.Path), Path.GetFullPath(desiredPath)))
                continue;
            if (File.Exists(desiredPath))
                continue;
            try
            {
                var oldDir = Path.GetDirectoryName(src.Path);
                File.Move(src.Path, desiredPath);
                store.UpdateSourcePath(src with { Path = desiredPath });
                if (!string.IsNullOrWhiteSpace(oldDir) && !StringComparer.OrdinalIgnoreCase.Equals(oldDir, targetFolder))
                {
                    try { Directory.Delete(oldDir, recursive: false); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    var oldWeek = Path.GetDirectoryName(oldDir);
                    if (!string.IsNullOrWhiteSpace(oldWeek) && !StringComparer.OrdinalIgnoreCase.Equals(oldWeek, normalizedRoot))
                    {
                        try { Directory.Delete(oldWeek, recursive: false); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
    public async ValueTask DisposeAsync()
    {
        Task? exports;
        lock (pendingTranscriptExports)
        {
            if (disposed) return;
            disposed = true;
            exports = scheduledTranscriptExports;
        }
        if (exports is not null) await exports.ConfigureAwait(false);
        lifetime.Cancel();
        await StopScansAsync().ConfigureAwait(false);
        if (runner is not null) await runner;
        if (preparation is not null) await preparation;
        await Task.WhenAll(active.Values.Select(work => work.Task));
        asrPacer.Dispose();
        await HistoricalVoiceWork;
        await personAssignmentGate.WaitAsync();
        personAssignmentGate.Dispose();
        await scanGate.WaitAsync();
        scanGate.Dispose(); scanExecutionGate.Dispose(); scanLifetime.Dispose(); lifetime.Dispose(); if (asr is IDisposable disposable) disposable.Dispose();
    }
}








