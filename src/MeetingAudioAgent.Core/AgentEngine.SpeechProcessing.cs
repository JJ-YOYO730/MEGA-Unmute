using System.Text.Json;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    internal static bool CanConfigureRecordingMicrophoneFilter(Recording recording, IReadOnlyList<Chunk> chunks) =>
        recording.CombinedRecordingId is null && recording.SegmentRecordingIds is not { Count: > 0 }
        && chunks.Count == 0 && recording.State is (RecordingState.Discovered or RecordingState.WaitingStable
            or RecordingState.WaitingConfirmation or RecordingState.Ready or RecordingState.Failed);

    /// <summary>After transcription the filter only changes how the stored two-lane transcript is shown,
    /// so it can be toggled without new requests once every chunk has settled.</summary>
    internal static bool CanToggleRecordingMicrophoneFilter(Recording recording, IReadOnlyList<Chunk> chunks) =>
        recording.SegmentRecordingIds is not { Count: > 0 } && chunks.Count > 0
        && chunks.All(chunk => chunk.State is ChunkState.Completed or ChunkState.Failed or ChunkState.ConfigurationError
            or ChunkState.Uncertain);

    /// <summary>A finished, mixed-only transcript of a recording captured with separate mic/computer lanes.</summary>
    internal static bool CanRetranscribeByChannel(Recording recording, IReadOnlyList<Chunk> chunks) =>
        recording.AudioRetiredAtUtc is null && recording.ChannelLayout == CaptureChannelLayout.LeftMicrophoneRightComputer
        && CanToggleRecordingMicrophoneFilter(recording, chunks)
        && recording.CombinedRecordingId is null && chunks.All(chunk => chunk.Channel == AudioChannel.Mixed);

    /// <summary>Discard the mixed transcript and queue the recording again so each lane is transcribed and the
    /// microphone can be limited to the user. This sends new speech requests.</summary>
    public Task RetranscribeByChannelAsync(Guid recordingId, CancellationToken ct = default) =>
        RetranscribeAsync(recordingId, separateChannels: true, enableMicrophoneFilter: true, ct);

    public Task RetranscribeAsync(Guid recordingId, bool separateChannels, CancellationToken ct = default) =>
        RetranscribeAsync(recordingId, separateChannels, enableMicrophoneFilter: false, ct);

    private static bool CanRetranscribeRecording(Recording recording) =>
        recording.AudioRetiredAtUtc is null && recording.CombinedRecordingId is null && recording.SegmentRecordingIds is null
        && recording.State is (RecordingState.Completed or RecordingState.Partial or RecordingState.Failed or RecordingState.Uncertain);

    /// <summary>Replace the transcript only after confirming the recording's original audio is readable.</summary>
    public async Task RetranscribeRecordingAsync(Guid recordingId, CancellationToken ct = default)
    {
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await scanGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var recording = GetTranscriptRecording(recordingId);
                if (!CanRetranscribeRecording(recording))
                    throw new InvalidOperationException("仅可对转写已停止、原始音频未清理的独立录音重新转写。");
                var chunks = store.GetChunks(recordingId);
                if (chunks.Any(chunk => chunk.State is ChunkState.Requesting or ChunkState.ResponseSaved
                    || chunk.State == ChunkState.Pending && chunk.ManualRetryRequested))
                    throw new InvalidOperationException("请等当前转写结束。");
                // A full restart uses the service settings the user just confirmed, while keeping the recording identity.
                var configuration = ConfigurationForRetranscription(recording);
                var sources = store.GetSources(recordingId);
                var snapshot = await Task.Run(() => FindRetranscriptionSnapshot(recording, sources, ct), ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("原始录音和音频快照无法核验，已保留现有转写。");
                ct.ThrowIfCancellationRequested();
                if (meetingsForLibrary?.ProcessingMeetingIds().Contains(recordingId) == true)
                    throw new InvalidOperationException("请等本场纪要处理结束。");

                var microphoneFilter = recording.MicrophoneSelfOnlyRequested ?? settings.KeepOnlySelfOnMicrophone;
                var separateChannels = recording.RetranscribeWithSeparateChannels
                    ?? (chunks.Count > 0 ? chunks.Any(chunk => chunk.Channel != AudioChannel.Mixed)
                        : microphoneFilter && recording.ChannelLayout == CaptureChannelLayout.LeftMicrophoneRightComputer);
                QueueRetranscription(recording with { ProcessingConfigJson = configuration }, snapshot, separateChannels, microphoneFilter);
            }
            finally { scanGate.Release(); }
        }
        finally { personAssignmentGate.Release(); }
        NotifyVoiceAdvisoriesChanged(recordingId);
        Changed(recordingId);
    }

    private string ConfigurationForRetranscription(Recording recording)
    {
        if (asr is DashScopeClient) DashScopeClient.ResolveEndpoint(settings.ApiBaseUrl);
        var saved = recording.ProcessingConfigJson is { } json ? JsonSerializer.Deserialize<ProcessingConfig>(json) : null;
        var configuration = new ProcessingConfig(settings.ApiBaseUrl, settings.Workspace, settings.Model,
            saved?.PreprocessingVersion ?? settings.PreprocessingVersion, saved?.ChunkSeconds ?? 240);
        return JsonSerializer.Serialize(configuration);
    }

    private string? FindRetranscriptionSnapshot(Recording recording, IReadOnlyList<SourceVersion> sources, CancellationToken ct)
    {
        if (IsVerifiedRetranscriptionSnapshot(recording, ct)) return recording.SnapshotPath;
        if (recording.ContentHash is not { Length: > 0 } hash) return null;
        foreach (var source in sources.Where(source => string.Equals(source.Sha256, hash, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var directory = Path.Combine(paths.CacheDirectory, "snapshots");
                var snapshot = SourceSnapshot.Create(source, directory, ct).SnapshotPath;
                if (IsVerifiedRetranscriptionSnapshot(recording with { SnapshotPath = snapshot }, ct)) return snapshot;
                // The standard cache path may contain a damaged file. Preserve it and make a fresh verified copy.
                snapshot = SourceSnapshot.Create(source, Path.Combine(directory, Guid.NewGuid().ToString("N")), ct).SnapshotPath;
                if (IsVerifiedRetranscriptionSnapshot(recording with { SnapshotPath = snapshot }, ct)) return snapshot;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return null;
    }

    private static bool IsVerifiedRetranscriptionSnapshot(Recording recording, CancellationToken ct)
    {
        if (recording.SnapshotPath is not { Length: > 0 } path || recording.ContentHash is not { Length: > 0 } hash) return false;
        try
        {
            if (!File.Exists(path) || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(path), PathPolicy.Normalize(path))) return false;
            var file = SourceSnapshot.CaptureVersion(path, includeHash: true, ct);
            return file.Length > 0 && string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private bool HasVerifiedAsrAudio(Recording recording, Chunk chunk) =>
        store.GetSources(chunk.SourceRecordingId ?? recording.Id).Any(SourceSnapshot.Verify)
        || (chunk.SourceRecordingId is null && recording.AudioRetiredAtUtc is null && recording.RetranscribeWithSeparateChannels.HasValue
            && IsVerifiedRetranscriptionSnapshot(recording, lifetime.Token));

    private static string? RetranscriptionBlockReason(Recording recording, IReadOnlyList<Chunk> chunks, IReadOnlyList<SourceVersion> sources,
        IReadOnlySet<Guid>? minutesPending)
    {
        if (recording.AudioRetiredAtUtc is not null) return "原始录音已清理，无法重新转写。";
        if (recording.CombinedRecordingId.HasValue || recording.SegmentRecordingIds is { Count: > 0 })
            return "合并录音暂不支持重新转写。";
        if (minutesPending?.Contains(recording.Id) == true) return "请等本场纪要处理结束。";
        if (chunks.Count == 0) return "本场还没有转写记录。";
        if (!CanToggleRecordingMicrophoneFilter(recording, chunks)) return "请等当前转写结束。";
        if (!sources.Any(source => File.Exists(source.Path))) return "原始录音不可用，无法重新转写。";
        return null;
    }

    private async Task RetranscribeAsync(Guid recordingId, bool separateChannels, bool enableMicrophoneFilter, CancellationToken ct)
    {
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await scanGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureRecordingVisible(recordingId);
                var recording = store.GetRecording(recordingId);
                var chunks = store.GetChunks(recordingId);
                var sources = store.GetSources(recordingId);
                if (RetranscriptionBlockReason(recording, chunks, sources, meetingsForLibrary?.ProcessingMeetingIds()) is { } reason)
                    throw new InvalidOperationException(reason);
                if (separateChannels && recording.ChannelLayout != CaptureChannelLayout.LeftMicrophoneRightComputer)
                    throw new InvalidOperationException("未确认麦克风和电脑声道，无法按双声道转写。");
                if (enableMicrophoneFilter && !CanRetranscribeByChannel(recording, chunks))
                    throw new InvalidOperationException("这场录音不能用重新转写修复麦克风过滤。");
                var snapshot = await Task.Run(() =>
                {
                    var original = sources.FirstOrDefault(SourceSnapshot.Verify)
                        ?? throw new InvalidOperationException("原始录音已变更或不可用，原转写仍可查看。");
                    return File.Exists(recording.SnapshotPath) ? recording.SnapshotPath
                        : SourceSnapshot.Create(original, Path.Combine(paths.CacheDirectory, "snapshots")).SnapshotPath;
                }, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                QueueRetranscription(recording, snapshot!, separateChannels,
                    enableMicrophoneFilter || (recording.MicrophoneSelfOnlyRequested ?? settings.KeepOnlySelfOnMicrophone));
            }
            finally { scanGate.Release(); }
        }
        finally { personAssignmentGate.Release(); }
        WakePump();
        Changed(recordingId);
    }

    private void QueueRetranscription(Recording recording, string snapshot, bool separateChannels, bool microphoneFilter) =>
        store.ResetTranscription(SnapshotAsrVocabulary(recording with
        {
            State = RecordingState.Queued, Error = null, SnapshotPath = snapshot, RecordingFilterChecked = true,
            MicrophoneSelfOnlyRequested = microphoneFilter, MicrophoneSelfPersonId = null,
            RetranscribeWithSeparateChannels = separateChannels, PreparationStartedAtUtc = null, SpeechProcessingNote = null
        }));

    public async Task ConfigureMicrophoneFilterAsync(Guid recordingId, bool enabled, bool confirmLeftMicRightComputer,
        CancellationToken ct = default)
    {
        await scanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var recording = store.GetRecording(recordingId);
            var chunks = store.GetChunks(recordingId);
            if (!CanConfigureRecordingMicrophoneFilter(recording, chunks))
            {
                if (!CanToggleRecordingMicrophoneFilter(recording, chunks))
                    throw new InvalidOperationException("本场正在转写，完成后可以修改。");
                // Keep channel layout and the verified self profile; only the display policy changes.
                store.SaveRecording(recording with { MicrophoneSelfOnlyRequested = enabled });
                return;
            }
            var layout = confirmLeftMicRightComputer ? CaptureChannelLayout.LeftMicrophoneRightComputer : CaptureChannelLayout.Unknown;
            store.SaveRecording(recording with
            {
                ChannelLayout = layout,
                MicrophoneSelfOnlyRequested = enabled,
                MicrophoneSelfPersonId = null,
                SpeechProcessingNote = null
            });
        }
        finally { scanGate.Release(); }
        Changed(recordingId);
    }

    private async Task<Recording> ConfigureSpeechPreparationAsync(Recording recording, CancellationToken ct)
    {
        var requested = recording.MicrophoneSelfOnlyRequested ?? settings.KeepOnlySelfOnMicrophone;
        recording = recording with { MicrophoneSelfOnlyRequested = requested, MicrophoneSelfPersonId = null, SpeechProcessingNote = null };
        if (recording.RetranscribeWithSeparateChannels == false)
            return requested ? UseMixedTranscript(recording, "本次选择保留混合转写方式") : recording;
        if (!requested) return recording;
        if (recording.ChannelLayout != CaptureChannelLayout.LeftMicrophoneRightComputer)
            return UseMixedTranscript(recording, "声道来源未确认");

        try
        {
            var repository = new FollowUpRepository(Path.Combine(paths.DataRoot, "assistant.db"), readOnly: true);
            var self = repository.Read(session => session.Settings()?.SelfPersonId, () => (Guid?)null);
            if (self is not { } person)
                return UseMixedTranscript(recording, "尚未在「我的跟进」选择「这是我」");
            var status = await voice.GetStatusAsync(ct).ConfigureAwait(false);
            if (!status.Available || status.ModelVersion is not { Length: > 0 } version)
                return UseMixedTranscript(recording, "本地声纹模型不可用");
            var people = await voice.GetPersonsAsync(ct).ConfigureAwait(false);
            if (!people.Any(profile => profile.Id == person))
                return UseMixedTranscript(recording, "所选本人档案已不可用");
            var samples = await voice.GetSamplesAsync(person, ct).ConfigureAwait(false);
            if (!samples.Any(sample => sample.PersonId == person && sample.ModelVersion == version && File.Exists(sample.AudioPath)))
                return UseMixedTranscript(recording, "本人档案缺少当前模型可用的已确认声音样本");
            return recording with { MicrophoneSelfPersonId = person };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return UseMixedTranscript(recording, "暂时无法读取本人档案及声音样本");
        }
    }

    private static Recording UseMixedTranscript(Recording recording, string reason) =>
        recording with { MicrophoneSelfPersonId = null, SpeechProcessingNote = $"本次未应用麦克风过滤。{reason}，" +
            (recording.RetranscribeWithSeparateChannels == true ? "保留双声道转写。" : "使用普通混合转写。") };

    public async Task ConfirmPossibleStereoEchoAsync(Guid recordingId, Guid microphoneUtteranceId, Guid computerUtteranceId,
        CancellationToken ct = default)
    {
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureRecordingVisible(recordingId);
            var recording = store.GetRecording(recordingId);
            var chunks = store.GetChunks(recordingId);
            var (raw, exclusions) = store.ReadTranscriptSpeech(recordingId);
            var microphone = raw.FirstOrDefault(line => line.Id == microphoneUtteranceId);
            var playback = raw.FirstOrDefault(line => line.Id == computerUtteranceId);
            if (recording.MicrophoneSelfOnlyRequested == false || microphone is null || playback is null
                || microphone.PossibleStereoEchoOfUtteranceId != playback.Id || !TranscriptSpeechProjection.CanEditEchoDecision(microphone)
                || !StereoPairs(chunks).Any(pair => TranscriptSpeechProjection.IsManualEchoPair(microphone, pair.Mic, playback, pair.Computer))
                || !new TranscriptSpeechFilter(exclusions).Visible(TranscriptSpeechProjection.Build(recording, chunks, raw).Visible).Any(line => line.Id == playback.Id)
                || !store.ConfirmPossibleStereoEcho(recordingId, microphone.Id, playback.Id))
                throw new InvalidOperationException("这两条发言当前无法配对折叠，请刷新并检查声道、人物确认和本场过滤设置。");
            Changed(recordingId);
            NotifyVoiceAdvisoriesChanged(recordingId);
            await WriteAutomaticExportsAsync(recordingId, ct).ConfigureAwait(false);
        }
        finally { personAssignmentGate.Release(); }
    }

    public async Task RestoreMicrophoneSpeechAsync(Guid recordingId, Guid utteranceId, CancellationToken ct = default)
    {
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureRecordingVisible(recordingId);
            var projection = TranscriptSpeechProjection.Build(store.GetRecording(recordingId), store.GetChunks(recordingId),
                store.GetUtterances(recordingId));
            if (projection.MicrophoneReview.GetValueOrDefault(utteranceId) != MicrophoneReviewState.Hidden
                || !store.RestoreMicrophoneSpeech(recordingId, utteranceId)) return;
            Changed(recordingId);
            await WriteAutomaticExportsAsync(recordingId, ct).ConfigureAwait(false);
        }
        finally { personAssignmentGate.Release(); }
    }

    internal static (Guid? VerifiedPerson, float? SelfScore) MicrophoneVoiceEvidence(Chunk chunk,
        IReadOnlyList<TimeRange> ranges, VoiceMatchResult match, AppSettings settings)
    {
        if (chunk.Channel != AudioChannel.Microphone || chunk.MicrophoneSelfPersonId is not { } self
            || ranges.Sum(range => range.EndMs.GetValueOrDefault() - range.StartMs.GetValueOrDefault()) < 3000) return default;
        var selfScore = match.PersonId == self ? match.BestScore : match.MicrophoneSelfScore;
        if (selfScore is not { } measured || !float.IsFinite(measured)) return default;
        // Filtering needs stronger evidence than the suggestion shown in the transcript.
        var minimum = match.SecondScore is null ? 0.82f : 0.75f;
        if (match.PersonId is not { } person || match.BestScore is not { } score || !float.IsFinite(score)
            || score < Math.Max(settings.VoiceMatchThreshold, minimum)
            || (match.SecondScore is { } second
                ? !float.IsFinite(second) || score - second < Math.Max(settings.VoiceMatchMargin, 0.15f)
                : person != self)) return (null, selfScore);
        return (person, selfScore);
    }

    internal static bool CoveredByVoiceRanges(Utterance line, IReadOnlyList<TimeRange> ranges) =>
        !line.IsOverlapping && line.TimingWarning is null && line.LocalEndMs > line.LocalStartMs
        && ranges.Any(range => line.LocalStartMs >= range.StartMs && line.LocalEndMs <= range.EndMs);

    private async Task SaveCompletedAsrChunkAsync(Chunk chunk, Attempt attempt, CancellationToken ct)
    {
        var completed = chunk with { State = ChunkState.Completed, Error = null, NextAttemptAtUtc = null, ManualRetryRequested = false };
        if (chunk.Channel == AudioChannel.Mixed && (voice is not IMeetingVoiceService || recoveringSavedResponses))
        {
            store.SaveAsrCheckpoint(completed, attempt);
            return;
        }

        // Serialize final identity projection and stereo evidence before committing the last chunk.
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        var changed = false;
        try
        {
            var chunks = store.GetChunks(chunk.RecordingId);
            var other = chunk.Channel == AudioChannel.Mixed ? null : chunks.FirstOrDefault(candidate =>
                candidate.Channel != AudioChannel.Mixed && candidate.Channel != chunk.Channel && candidate.State == ChunkState.Completed
                && candidate.SourceRecordingId == chunk.SourceRecordingId && candidate.StartSample == chunk.StartSample && candidate.SampleCount == chunk.SampleCount);
            if (other is not null)
            {
                var microphone = chunk.Channel == AudioChannel.Microphone ? chunk : other;
                var computer = chunk.Channel == AudioChannel.Computer ? chunk : other;
                var turns = store.GetUtterances(chunk.RecordingId).ToLookup(line => line.ChunkId);
                var verifiedWeak = new HashSet<Guid>();
                var possible = new Dictionary<Guid, Guid>();
                var confirmed = StereoEchoEvidence.Find(microphone, computer, turns[microphone.Id].ToArray(), turns[computer.Id].ToArray(), ct,
                    verifiedWeak, possibleEchoes: possible);
                store.SaveConfirmedStereoEchoes(confirmed, verifiedWeak, possibleEchoes: possible);
            }
            if (!recoveringSavedResponses && voice is IMeetingVoiceService && chunks.All(candidate => candidate.Id == chunk.Id || candidate.State == ChunkState.Completed))
            {
                var current = chunks.Select(candidate => candidate.Id == chunk.Id ? completed : candidate).ToArray();
                try
                {
                    changed = await MatchRecordingVoicesAsync(store.GetRecording(chunk.RecordingId), current, onlyUnassigned: false, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { Changed(chunk.RecordingId, "本地人物匹配暂不可用：" + ex.Message); }
            }
            store.SaveAsrCheckpoint(completed, attempt);
        }
        finally { personAssignmentGate.Release(); }
        if (changed) NotifyVoiceAdvisoriesChanged(chunk.RecordingId);
    }
}
