using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    public async Task<Guid> RegisterCapturedRecordingAsync(CapturedAudio capture, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ObjectDisposedException.ThrowIf(disposed, this);
        var root = PathPolicy.Normalize(capture.ArchiveRoot);
        var file = PathPolicy.Normalize(capture.FilePath);
        if (capture.Id == Guid.Empty || capture.Duration <= TimeSpan.Zero || capture.EndedAt < capture.StartedAt
            || !PathPolicy.IsWithin(file, root) || PathPolicy.IsWithin(root, paths.DataRoot)
            || !string.Equals(Path.GetExtension(file), ".mp3", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("录音完成记录或文件路径无效。");

        await scanGate.WaitAsync(ct).ConfigureAwait(false);
        Recording registered;
        try
        {
            if (store.RemovedMeetingIds().Contains(capture.Id) && store.FindRecording(capture.Id) is null) return capture.Id;
            var prior = store.FindRecording(capture.Id);
            if (prior is not null)
            {
                if (prior.Capture is null || !store.GetSources(prior.Id).Any(item => item.Path.Equals(file, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("这条录音的标识已有其他来源。");
                return prior.Id;
            }

            // A repeated receipt for a content alias has already been committed to the library.
            var alias = store.FindSourceRecording(capture.Id, file);
            if (alias is { } existingId) return existingId;

            var snapshot = await Task.Run(() =>
            {
                var version = SourceSnapshot.CaptureVersion(file, includeHash: false) with { Id = capture.Id, CapturedByUnmute = true };
                if (version.Length <= 0) throw new InvalidDataException("录音文件为空。");
                return SourceSnapshot.Create(version, Path.Combine(paths.CacheDirectory, "snapshots"));
            }, ct).ConfigureAwait(false);
            var configuration = CurrentConfiguration();
            var queue = CanAutoTranscribe && !capture.Interrupted;
            var samples = DingTalkSpeakerAlignment.Normalize(capture.DingTalkSpeakerSamples,
                (long)capture.Duration.TotalMilliseconds);
            var metadata = new CaptureMetadata(root,
                string.IsNullOrWhiteSpace(capture.Title) ? Path.GetFileNameWithoutExtension(file) : capture.Title.Trim(),
                capture.StartedAt, capture.EndedAt, capture.Interrupted)
            {
                DingTalkSpeakerSamples = samples,
                SpeakerPageIssue = samples is not null ? default :
                    capture.DingTalkSpeakerSamples is { Count: > 0 } ? PageSamplingIssue.Filtered : capture.SpeakerPageIssue
            };
            var recording = new Recording(capture.Id, Path.GetFileName(file), snapshot.Sha256, snapshot.SnapshotPath,
                configuration.Version, queue ? RecordingState.Queued : RecordingState.Ready,
                DurationMs: (long)capture.Duration.TotalMilliseconds, ProcessingConfigJson: configuration.Json, AutoEligible: queue)
            {
                Capture = metadata,
                CreatedAt = libraryClock.GetUtcNow(),
                ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer
            };
            if (capture.Screening is { } check && !StringComparer.OrdinalIgnoreCase.Equals(check.Sha256, snapshot.Sha256))
                throw new InvalidDataException("录音在过滤检查后发生变化，已停止入库。");
            var (screened, reason) = capture.Screening is { } result
                ? ApplyRecordingFilter(recording, result.Reason, result.Error)
                : await ScreenRecordingAsync(recording, ct).ConfigureAwait(false);
            var exclusion = reason is null ? null : RecordingExclusion.Filtered(recording.Id, libraryClock.GetUtcNow(), reason);
            registered = store.SaveRecording(screened.State == RecordingState.Queued ? SnapshotAsrVocabulary(screened) : screened,
                snapshot.Version, null, exclusion);
        }
        finally { scanGate.Release(); }
        Changed(registered.Id, registered.Id != capture.Id ? "录音与已有音频相同，已关联原记录。"
            : GetRecordingVisibility(registered.Id) == RecordingVisibility.Filtered ? FilteredCaptureNotice
            : registered.Error ?? (registered.State == RecordingState.Queued ? "录音已保存，并已加入转写队列。" : "录音已保存，可手动开始转写。"));
        return registered.Id;
    }
}
