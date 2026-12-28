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
    private int dingTalkSpeakerLabelsEnabled;
    private int meetingPageSpeakerLabelsEnabled;
    private bool disposed;
    public AgentEngine(AppPaths paths, AppSettings settings, SqliteRepository store, IAudioService audio, IAsrClient asr, IVoiceService voice, TimeProvider? timeProvider = null,
        bool enableHistoricalVoiceBackfill = false, IRecordingSpeechDetector? recordingSpeechDetector = null,
        bool maintainRecordingRetention = true, Action<string>? recycleAudio = null, Func<bool>? isVoiceWorkIdle = null,
        bool useCaptureExportRoot = true)
    {
        this.paths = paths; this.settings = settings; this.store = store; this.audio = audio; this.asr = asr; this.voice = voice;
        asrPacer = new(settings); intake = new(paths, settings, timeProvider);
        intakeCache = new(paths.DatabasePath);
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
    private bool CanAutoTranscribe => settings.AutoProcessNewRecordings
        && (asr is not DashScopeClient client || client.IsConfigured);
    internal bool DingTalkSpeakerLabelsEnabled => Volatile.Read(ref dingTalkSpeakerLabelsEnabled) != 0;
    internal bool MeetingPageSpeakerLabelsEnabled => Volatile.Read(ref meetingPageSpeakerLabelsEnabled) != 0;

    public void SetDingTalkSpeakerLabelsEnabled(bool enabled)
    {
        var value = enabled ? 1 : 0;
        if (Interlocked.Exchange(ref dingTalkSpeakerLabelsEnabled, value) != value) Changed();
    }

    public void SetMeetingPageSpeakerLabelsEnabled(bool enabled)
    {
        var value = enabled ? 1 : 0;
        if (Interlocked.Exchange(ref meetingPageSpeakerLabelsEnabled, value) != value) Changed();
    }

    internal IReadOnlyDictionary<Guid, MeetingPageSpeakerLabel> GetMeetingPageLabels(Recording recording,
        IReadOnlyList<Chunk> chunks, IReadOnlyList<Utterance> lines, IReadOnlyList<Utterance>? timingContext = null,
        bool learning = false, bool includeSuggestions = false, IReadOnlyDictionary<Guid, string>? people = null,
        ISet<Guid>? conflicts = null)
    {
        var dingTalk = DingTalkSpeakerLabelsEnabled;
        var otherProviders = MeetingPageSpeakerLabelsEnabled;
        if ((!dingTalk && !otherProviders) || lines.Count == 0
            || recording.Capture is not { MeetingPageSpeakerLabelsRevoked: false, DingTalkSpeakerSamples: { Count: > 1 } }
            || recording.SegmentRecordingIds is { Count: > 0 })
            return new Dictionary<Guid, MeetingPageSpeakerLabel>();

        // Keep excluded speakers' utterances as timing barriers. Removing a competing turn
        // could otherwise make an ambiguous cue look attributable to a remaining speaker.
        timingContext ??= TranscriptSpeechProjection.Build(recording, chunks, store.GetUtterances(recording.Id)).Visible;
        var visibleIds = lines.Select(line => line.Id).ToHashSet();
        var timeline = lines.Concat(timingContext.Where(line => !visibleIds.Contains(line.Id))
            .Select(line => line with { IsLocked = true, RawSpeakerId = null })).ToArray();
        var labels = DingTalkSpeakerAlignment.AlignDetailed(recording, chunks, timeline,
            provider => provider == MeetingPageProvider.DingTalk ? dingTalk : otherProviders, learning, includeSuggestions, people);
        // Screen before any caller can apply a page name. Only the interactive review collects
        // the rejected IDs, but exports, minutes and sample evaluation must honor the same veto.
        return MeetingPageConflicts.Screen(labels, chunks, lines, people, conflicts);
    }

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
        ReconcileAudioMoves(ct);
        recoveringSavedResponses = true;
        try { await RecoverAsrRequestsAsync(ct); }
        finally { recoveringSavedResponses = false; }
        foreach (var recording in store.GetRecoveryRecordings(RecordingState.Preprocessing)) store.SaveRecording(recording with { State = RecordingState.Queued });
        runner = Task.Run(RunAsync);
        if (startScanner) StartScanner();
        Changed();
        if (enableHistoricalVoiceBackfill) QueueHistoricalVoiceWork(prepareHistoricalCache: true);
    }
    public Task<IReadOnlyList<RecordingSummary>> GetRecordingsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var minutesPending = meetingsForLibrary?.ProcessingMeetingIds();
        return Task.FromResult(store.GetLibrarySummaries((recording, chunks, listing) =>
            Summary(recording, chunks, minutesPending: minutesPending, listing: listing), ct));
    }
    public async Task<IReadOnlyList<MeetingSourceSnapshot>> GetMeetingSourceSnapshotsAsync(CancellationToken ct = default)
        => GetMeetingSourceSnapshots(await GetMeetingPersonNamesAsync(ct).ConfigureAwait(false), ct);

    internal async Task<IReadOnlyDictionary<Guid, string>> GetMeetingPersonNamesAsync(CancellationToken ct)
        => (await voice.GetPersonsAsync(ct).ConfigureAwait(false)).ToDictionary(person => person.Id, person => person.Name);

    internal IReadOnlyList<MeetingSourceSnapshot> GetMeetingSourceSnapshots(IReadOnlyDictionary<Guid, string> names,
        CancellationToken ct, Guid? recordingId = null, IReadOnlyCollection<Guid>? selection = null,
        bool forMinutesImport = false)
    {
        ct.ThrowIfCancellationRequested();
        var snapshots = store.GetRecordingTranscriptSnapshots(recordingId, selection, forMinutesImport, ct);
        return snapshots.Select(snapshot =>
        {
            ct.ThrowIfCancellationRequested();
            var recording = snapshot.Recording;
            if (recording.Capture is { } capture &&
                (capture.DingTalkSpeakerSamples != null || capture.SpeakerPageIssue != PageSamplingIssue.Unknown))
            {
                var lines = snapshot.Utterances;
                var labels = GetMeetingPageLabels(recording, snapshot.Chunks, lines, snapshot.MeetingPageAttributionTimeline, people: names);
                if (labels.Count > 0)
                    lines = lines.Select(line => labels.TryGetValue(line.Id, out var label)
                        ? label.Apply(line) : line).ToArray();
                // Source snapshots feed minutes and exports. Keep raw observations in the capture record only.
                snapshot = snapshot with
                {
                    Recording = recording with { Capture = capture with { DingTalkSpeakerSamples = null, SpeakerPageIssue = default } },
                    Utterances = lines,
                    MeetingPageAttributionTimeline = null
                };
            }
            if (recording.SegmentRecordingIds is { Count: > 0 } &&
                (recording.MergedPageCandidatesRevoked || snapshot.Chunks.Any(c => c.MergedOrigin != null)))
            {
                snapshot = snapshot with
                {
                    Recording = snapshot.Recording with { MergedPageCandidatesRevoked = false },
                    Chunks = snapshot.Chunks.Select(c => c.MergedOrigin == null ? c : c with { MergedOrigin = null }).ToArray()
                };
            }
            return new MeetingSourceSnapshot(snapshot, names);
        }).ToArray();
    }
    private RecordingSummary Summary(Recording r, IReadOnlyList<Chunk>? chunks = null,
        RecordingExclusion? exclusion = null, IReadOnlySet<Guid>? minutesPending = null,
        IReadOnlyDictionary<Guid, SqliteRepository.ListedRecording>? listing = null)
    {
        IReadOnlyList<SourceVersion> Sources(Guid id) => listing?.GetValueOrDefault(id)?.Sources ?? store.GetSources(id);
        Recording Part(Guid id) => listing?.GetValueOrDefault(id)?.Metadata ?? store.GetPartWithoutPageSamples(id);
        chunks ??= store.GetChunks(r.Id);
        var sources = Sources(r.Id);
        var source = sources.FirstOrDefault();
        var modified = r.SegmentRecordingIds is { Count: > 0 } parts
            ? parts.SelectMany(Sources).Select(item => (DateTimeOffset?)item.LastWriteUtc).Max()
            : source?.LastWriteUtc;
        var completed = chunks.Count(c => c.State == ChunkState.Completed);
        return new RecordingSummary(r.Id, r.Name, r.State, source?.Path, r.SnapshotPath, r.DurationMs,
            completed, chunks.Count, r.Error, r.ContentHash)
        {
            Visibility = exclusion?.Visibility ?? RecordingVisibility.Library,
            ExcludedAtUtc = exclusion?.SinceUtc, FilterReason = exclusion?.FilterReason,
            AudioWasRecycled = exclusion?.Audio.Any(item => item.Moved) == true,
            IsImported = r.SegmentRecordingIds is { Count: > 0 } ids
                ? ids.Select(Part).Any(part => Sources(part.Id).Any(item => !IsManagedSource(part, item)))
                : sources.Count == 0 ? r.Capture is null : sources.Any(item => !IsManagedSource(r, item)),
            DeletionBlockReason = DeletionBlockReason(r, chunks, minutesPending),
            SegmentCount = r.SegmentRecordingIds?.Count ?? 0, SegmentRecordingIds = r.SegmentRecordingIds, CombinedRecordingId = r.CombinedRecordingId,
            CanRetryFailed = exclusion is null && r.CombinedRecordingId is null
                && (r.State is RecordingState.Partial or RecordingState.Failed)
                && (chunks.Any(IsRetryableFailure) || r.State == RecordingState.Failed && chunks.Count == 0),
            CanRetranscribe = exclusion is null && CanRetranscribeRecording(r),
            SourceModifiedUtc = modified > DateTimeOffset.MinValue ? modified : null, Progress = GetAudioProgress(r, chunks, completed),
            ChannelLayout = r.ChannelLayout, MicrophoneSelfOnlyRequested = r.MicrophoneSelfOnlyRequested ?? settings.KeepOnlySelfOnMicrophone,
            SavedMicrophoneRequest = r.MicrophoneSelfOnlyRequested, PreparationStarted = r.PreparationStartedAtUtc.HasValue,
            HasMicrophoneTrack = r.MicrophoneSelfPersonId.HasValue || r.SegmentRecordingIds is { Count: > 0 }
                && chunks.Any(c => c.Channel == AudioChannel.Microphone),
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

    internal Task<TranscriptDocument> GetReviewTranscriptAsync(Guid recordingId, CancellationToken ct = default) =>
        Task.Run(() => ReadActiveTranscriptAsync(recordingId, ct, reviewSpeakers: true), ct);

    private async Task<TranscriptDocument> ReadActiveTranscriptAsync(Guid recordingId, CancellationToken ct, bool reviewSpeakers)
    {
        var recording = GetTranscriptRecording(recordingId);
        if (MeetingPageSpeakerLabelsEnabled && audio is AudioService source && MeetingStereo.HasRelevantPage(recording))
        {
            var chunks = store.GetChunks(recordingId);
            if (chunks.Any(c => c.MeetingStereoActivity == null))
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
                var (raw, exclusions) = store.ReadTranscriptSpeech(recordingId);
                var visible = new TranscriptSpeechFilter(exclusions).Visible(TranscriptSpeechProjection.Build(recording, chunks, raw).Visible);
                var reviewed = await source.ReviewStereoAsync(recording, chunks, visible, linked.Token).ConfigureAwait(false);
                // A user can revoke, exclude, edit or delete while the decoder runs.
                var current = GetTranscriptRecording(recordingId);
                if (current.ContentHash == recording.ContentHash && current.AudioRetiredAtUtc == null)
                    return await ReadTranscriptAsync(current, ct, reviewed, reviewSpeakers).ConfigureAwait(false);
                recording = current;
            }
        }
        return await ReadTranscriptAsync(recording, ct, reviewSpeakers: reviewSpeakers).ConfigureAwait(false);
    }

    private async Task<TranscriptDocument> ReadTranscriptAsync(Recording recording, CancellationToken ct,
        IReadOnlyList<Chunk>? reviewed = null, bool reviewSpeakers = false)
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
        var visible = speech.Visible(projection.Visible);
        var reviewChunks = reviewed != null && reviewed.Count == chunks.Count &&
            reviewed.Zip(chunks).All(p => p.First.Id == p.Second.Id && p.First.Sha256 == p.Second.Sha256)
            ? reviewed : chunks;
        var conflicts = reviewSpeakers ? new HashSet<Guid>() : null;
        var labels = GetMeetingPageLabels(recording, reviewChunks, visible, projection.Visible,
            includeSuggestions: true, people: names, conflicts: conflicts);
        MergedPageReview? merged = null;
        // Only the review may map merged sources. A merged hint never becomes an attribution.
        if (reviewSpeakers && recording.SegmentRecordingIds is { Count: > 0 })
        {
            // Disabling names must not re-enable group suggestions over the wrong device.
            var includeNames = !recording.MergedPageCandidatesRevoked && recording.Capture?.MeetingPageSpeakerLabelsRevoked != true
                && (DingTalkSpeakerLabelsEnabled || MeetingPageSpeakerLabelsEnabled);
            var sources = store.ReadMergedPageSources(recordingId, includeNames, ct);
            merged = MergedPageReview.Build(recording, reviewChunks, projection.Visible, visible, sources,
                provider => provider == MeetingPageProvider.DingTalk ? DingTalkSpeakerLabelsEnabled : MeetingPageSpeakerLabelsEnabled,
                names, ct);
            labels = MeetingPageConflicts.Screen(merged.Labels, reviewChunks, visible, names, conflicts);
        }
        var speakerNumbers = TranscriptSpeechProjection.NumberUnclusteredSpeakers(projection.All);
        Utterance NumberSpeaker(Utterance line)
        {
            // Keep filter evidence in local storage and out of the transcript export contract.
            if (line.MicrophoneSelfScore.HasValue || line.MicrophoneFilterRestored)
                line = line with { MicrophoneSelfScore = null, MicrophoneFilterRestored = false };
            if (labels.TryGetValue(line.Id, out var label))
                line = label.Apply(line);
            return speakerNumbers.TryGetValue(line.Id, out var number) ? line with { MeetingSpeakerNumber = number } : line;
        }
        var utterances = visible.Select(NumberSpeaker).ToArray();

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
            MicrophoneFilterSafetyReason = projection.MicrophoneFilterSafetyReason,
            SpeakerReview = conflicts != null ? SpeakerReviewSummary.Build(recording, reviewChunks, utterances, names,
                conflicts, DingTalkSpeakerLabelsEnabled, MeetingPageSpeakerLabelsEnabled, merged) : null,
            HasMeetingPageAttribution = merged is { Available: > 0 } || recording.Capture is
                { MeetingPageSpeakerLabelsRevoked: false, HasPageNames: true }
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
            else if (chunks.Any(c => c.State == ChunkState.Pending)) store.SaveRecording(RebindUnsentSubmission(recording) with { State = RecordingState.Transcribing, Error = null });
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
    // Only an explicit user action may retarget an old unsent job. ConfigVersion remains the
    // original import identity. Do not mix providers after any attempt, including uncertain sends.
    private Recording RebindUnsentSubmission(Recording recording)
    {
        if (asr is not DashScopeClient client || !client.IsConfigured || store.HasAsrAttempts(recording.Id))
            return recording;
        return recording with { ProcessingConfigJson = ConfigurationForRetranscription(recording) };
    }

    private void QueueManualRetry(Chunk chunk)
    {
        if (asr is DashScopeClient && chunk.State is ChunkState.ConfigurationError or ChunkState.Failed)
        {
            var saved = store.GetRecording(chunk.RecordingId);
            var rebound = RebindUnsentSubmission(saved);
            if (rebound != saved) store.SaveRecording(SnapshotAsrVocabulary(rebound));
        }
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
                lastTranscriptReview = null;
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

    internal static InvalidOperationException PersonAssignmentValidationError(string message)
    {
        var error = new InvalidOperationException(message);
        error.Data[PersonAssignmentValidationMarker] = true;
        return error;
    }

    private async Task<PersonAssignmentResult> SaveConfirmedPersonAssignmentAsync(Guid recordingId, IReadOnlyList<Utterance> selected,
        Guid? personId, bool isLocked, bool learnVoice, CancellationToken ct,
        IReadOnlyDictionary<Guid, TimeRange>? coverage = null, string basis = "manual-lines", bool reconcileSources = false,
        TranscriptReviewCommit? review = null)
    {
        store.ApplyPersonAssignment(selected.Select(line => line.Id), personId, isLocked, learnVoice, coverage, basis, review);
        lastTranscriptReview = null;
        store.InvalidateVoiceMatch(recordingId);
        NotifyVoiceAdvisoriesChanged(recordingId);
        var sampleCount = 0;
        string? warning = null;
        var reused = 0;
        if (learnVoice || reconcileSources)
        {
            warning = await RetireCorrectedSamplesAsync(recordingId, selected, personId, coverage, ct, review);
            if (learnVoice && personId is { } confirmedPerson && warning is null)
                (sampleCount, reused, warning) = await LearnConfirmedVoiceAsync(recordingId, selected, confirmedPerson, ct, review);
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
        lastTranscriptReview = review;
        return new(selected.Count, sampleCount, warning)
        {
            ReusedCount = reused,
            UndoToken = review?.Token,
            SkippedLearningCount = review is null ? 0 : review.Learn.Count - review.Learned.Count
        };
    }
    private async Task<string?> RetireCorrectedSamplesAsync(Guid recordingId, IReadOnlyList<Utterance> selected, Guid? personId,
        IReadOnlyDictionary<Guid, TimeRange>? coverage, CancellationToken ct, TranscriptReviewCommit? review)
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
                foreach (var sample in samples.Where(sample => sample.FromAssignment))
                {
                    // A human correction can invalidate either turn, including the verification
                    // meeting whose audio was deliberately never added to the profile.
                    if (sample.FromAutomaticMeetingPage && (!sample.IsPaused || sample.IsMeetingCandidate)
                        && sample.LearningProof is { } proof)
                    {
                        bool Corrected(VoiceSampleComponent part) => part.SourceRecordingId == recordingId &&
                            corrected.SelectMany(items => items).Any(line => part.UtteranceId == line.Id
                                && part.StartMs < line.LocalEndMs && line.LocalStartMs < part.EndMs);
                        if (Corrected(proof.Primary) || Corrected(proof.Witness) ||
                            proof.Verification is { } otherProof && (Corrected(otherProof.Primary) || Corrected(otherProof.Witness)))
                        {
                            if (review is not null) review.PriorSamplesAffected = true;
                            await voice.ReviewSampleAsync(sample, sample.PersonId, true, VoiceSampleInfo.SourceCorrectionReason, ct);
                            continue;
                        }
                    }
                    if (sample.RecordingId != recordingId) continue;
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
                    if (review is not null) review.PriorSamplesAffected = true;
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
                    // Correcting one slice does not confirm the rest of a page-enrolled example.
                    if (remaining.Length > 0 && !sample.FromAutomaticMeetingPage)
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
        Guid personId, CancellationToken ct, TranscriptReviewCommit? review)
    {
        var scopes = selection.Select(TranscriptSpeechFilter.ChunkSpeakerKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var explicitlySelected = selection.Select(line => line.Id).ToHashSet();
        var (raw, exclusions) = store.ReadTranscriptSpeech(recordingId);
        var all = raw.ToLookup(line => line.ChunkId);
        var confirmedByChunk = new TranscriptSpeechFilter(exclusions).Visible(raw)
            .Where(line => line.ManualPersonId == personId && line.IdentitySource == IdentitySource.Manual &&
                (review is not null ? review.Learn.Contains(line.Id) :
                    explicitlySelected.Contains(line.Id) || TranscriptSpeechFilter.ChunkSpeakerKey(line) is { } scope && scopes.Contains(scope)))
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
                var components = EnrollmentComponents(confirmedByChunk[chunk.Id], chunk, all[chunk.Id].ToArray(), raw);
                var registration = await voice.RegisterConfirmedSampleAsync(new(personId, recordingId, chunk.Id, chunk.WavPath, ranges, UserConfirmed: true)
                {
                    FromAssignment = true,
                    Components = components,
                    PreserveExistingSamples = review is not null,
                    ExpectedSourceSha256 = chunk.Sha256
                }, ct);
                review?.RecordEnrollment(components, registration);
                warning ??= registration.Warning;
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
    public async Task<ExportResult> ExportAsync(Guid recordingId, ExportFormat format, string destinationPath, CancellationToken ct = default) => ExportService.Export(await ReadActiveTranscriptAsync(recordingId, ct, reviewSpeakers: false), format, destinationPath);
    public async Task RefreshExportsAsync(Guid? recordingId = null, CancellationToken ct = default)
    {
        if (recordingId is { } target) await WriteAutomaticExportsAsync(target, ct).ConfigureAwait(false);
        else foreach (var recording in store.GetLibraryRecordings()) await WriteAutomaticExportsAsync(recording.Id, ct).ConfigureAwait(false);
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

    internal async Task<string?> RefreshTranscriptArchiveAsync(Guid id, CancellationToken ct)
    {
        string? issue = null;
        await WriteAutomaticExportsAsync(id, ct, message => issue = issue is null ? message : issue + "\n" + message,
            reconcileEarlierCopies: true).ConfigureAwait(false);
        return issue;
    }

    private async Task WriteAutomaticExportsAsync(Guid recordingId, CancellationToken ct, Action<string>? report = null,
        bool reconcileEarlierCopies = false)
    {
        void Warn(string message)
        {
            report?.Invoke(message);
            Changed(recordingId, message);
        }
        await exportGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (pendingTranscriptExports) pendingTranscriptExports.Remove(recordingId);
            if (GetRecordingVisibility(recordingId) != RecordingVisibility.Library || store.FindRecording(recordingId) is not { } recording) return;
            var document = await ReadTranscriptAsync(recording, ct).ConfigureAwait(false);
            var split = document.Chunks.Any(chunk => chunk.Channel != AudioChannel.Mixed);
            var filtered = document.Speakers.Any(s => s.IsExcluded) || document.AllUtterances.Count > document.Utterances.Count;
            // A combined meeting owns the public archive. Still reconcile exclusions on
            // pre-existing part exports, but never recreate ordinary part folders on refresh.
            if (recording.CombinedRecordingId.HasValue && !filtered) return;
            var archive = new TranscriptExportArchive(paths.DataRoot);
            var indexes = document.Chunks.ToDictionary(c => c.Id, c => c.Index);
            var responses = ResponseFiles((document.Attempts ?? []).Select(a => (indexes[a.ChunkId], a)));
            if (filtered)
            {
                if (useCaptureExportRoot)
                {
                    try
                    {
                        archive.RetireIndexedResponses(recordingId, responses);
                        TranscriptExportArchive.RetireLegacyCaptureResponses(recording, paths.ResponsesDirectory, responses);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // A busy legacy response must not prevent refreshing the visible transcript.
                        Warn("旧版原始响应可能仍包含被排除的内容。解除占用后请刷新归档重试。" + ex.Message);
                    }
                }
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
            var outputRoot = TranscriptOutputRoot(recording.Capture);
            var dateOnly = localStart is null ? MeetingTime.FilenameDay(savedTitle) ?? MeetingTime.FilenameDay(recording.Name) : null;
            var targetFolder = archive.Write(outputRoot, recordingId, localStart, title,
                omitResponses ? document with { Attempts = null } : document, responses, omitResponses,
                ManagedArchivePaths(recordingId, outputRoot), dateOnly);
            if (archive.Notice is { } notice) Warn(notice);
            if (useCaptureExportRoot && filtered && reconcileEarlierCopies &&
                archive.CheckEarlierCopies(recordingId, outputRoot, responses) is { } earlier) Warn(earlier);
            if (!useCaptureExportRoot || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(targetFolder),
                Path.Combine(PathPolicy.Normalize(outputRoot), UnifiedArchiveLayout.DayBucket(localStart is { } at ? DateOnly.FromDateTime(at.DateTime) : dateOnly)))) return;
            try { RelocateOwnedRawAudio(recording, outputRoot, targetFolder, localStart, title, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            { Warn("转写稿已保存，原始录音归档需核对。" + ex.Message); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Warn("自动导出失败，转写结果仍已保存在本机数据库：" + ex.Message); }
        finally { exportGate.Release(); }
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
        intakeCache.Dispose();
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








