using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    private readonly IRecordingSpeechDetector? recordingSpeechDetector;
    private const string FilteredCaptureNotice = "刚才的录音太短，已放到已过滤";

    private async Task<(Recording Recording, string? Reason)> ScreenRecordingAsync(Recording recording, CancellationToken ct)
    {
        if (recording.RecordingFilterChecked) return (recording, null);
        var duration = recording.DurationMs;
        var result = await CheckRecordingAsync(duration, async () => duration = await SnapshotDurationAsync(recording, ct).ConfigureAwait(false),
            minimum => SpeechDurationAsync(recording, minimum, ct)).ConfigureAwait(false);
        return ApplyRecordingFilter(recording with { DurationMs = duration }, result.Reason, result.Error);
    }

    private static (Recording Recording, string? Reason) ApplyRecordingFilter(Recording recording, string? reason, string? error) =>
        reason is null && error is null
            ? (recording with { RecordingFilterChecked = true }, null)
            : (recording with { State = RecordingState.Ready, Error = error }, reason);

    // The recorder knows the duration. Check its closed file before choosing a calendar folder.
    internal Task<(string? Reason, string? Error)> ScreenCaptureAsync(string path, TimeSpan duration, CancellationToken ct) =>
        CheckRecordingAsync((long)duration.TotalMilliseconds, null,
            minimum => recordingSpeechDetector!.CountSpeechAsync(path, minimum, ct));

    private async Task<(string? Reason, string? Error)> CheckRecordingAsync(long? duration,
        Func<Task<long?>>? readDuration, Func<long, Task<long>> countSpeech)
    {
        var minDuration = settings.RecordingMinimumSeconds;
        var minSpeech = settings.RecordingSpeechMinimumSeconds;
        try
        {
            if (minDuration > 0 && duration is null)
                duration = await readDuration!().ConfigureAwait(false)
                    ?? throw new InvalidDataException("无法读取音频时长");
            if (minDuration > 0 && duration < minDuration * 1000L)
                return ($"录音少于 {minDuration} 秒", null);

            if (minSpeech > 0)
            {
                if (recordingSpeechDetector is null)
                    throw new InvalidOperationException("本地人声检测组件暂不可用");
                var speech = await countSpeech(minSpeech * 1000L).ConfigureAwait(false);
                if (speech < minSpeech * 1000L)
                    return ($"有效人声少于 {minSpeech} 秒", null);
            }
            return (null, null);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException
            or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or DllNotFoundException or EntryPointNotFoundException)
        {
            return (null, "本地误录检查未完成，转写尚未提交。" + error.Message);
        }
    }

    private async Task<long> SpeechDurationAsync(Recording recording, long minimum, CancellationToken ct)
    {
        var sources = recording.SegmentRecordingIds?.Select(store.GetRecording) ?? [recording];
        long total = 0;
        foreach (var source in sources)
        {
            if (source.SnapshotPath is not { } path) throw new InvalidDataException("没有可读的音频快照");
            total += await recordingSpeechDetector!.CountSpeechAsync(path, minimum - total, ct).ConfigureAwait(false);
            if (total >= minimum) break;
        }
        return total;
    }

    // Called under the intake lock for explicit submissions and for unsent jobs carried over from older versions.
    private async Task<bool> QueueScreenedRecordingAsync(Recording recording, CancellationToken ct)
    {
        var (next, reason) = await ScreenRecordingAsync(recording with { State = RecordingState.Queued, Error = null }, ct)
            .ConfigureAwait(false);
        var exclusion = reason is null ? null : RecordingExclusion.Filtered(recording.Id, libraryClock.GetUtcNow(), reason);
        var allow = exclusion is null && next.RecordingFilterChecked;
        if (allow) next = RebindUnsentSubmission(next);
        store.SaveRecording(allow ? SnapshotAsrVocabulary(next) : next, null, null, exclusion);
        if (!allow) Changed(recording.Id, reason is null ? next.Error : "这条录音已放到已过滤");
        return allow;
    }

    private async Task<bool> ScreenLegacyAsrJobAsync(Guid id)
    {
        await scanGate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            var recording = store.GetRecording(id);
            if (store.GetRecordingExclusion(id) is not null) return false;
            if (recording.RecordingFilterChecked || store.HasAsrAttempts(id)) return true;
            if (recording.State != RecordingState.Queued && !CanProcess(recording)) return false;
            var (screened, reason) = await ScreenRecordingAsync(recording, lifetime.Token).ConfigureAwait(false);
            var exclusion = reason is null ? null : RecordingExclusion.Filtered(id, libraryClock.GetUtcNow(), reason);
            store.SaveRecording(screened, null, null, exclusion);
            Changed(id, exclusion is not null ? "这条录音已放到已过滤" : screened.Error);
            return screened.RecordingFilterChecked && exclusion is null;
        }
        finally { scanGate.Release(); }
    }
}
