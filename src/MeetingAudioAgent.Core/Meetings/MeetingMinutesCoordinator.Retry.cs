namespace MeetingAudioAgent.Core.Meetings;

public sealed partial class MeetingMinutesCoordinator
{
    /// <summary>Only retry the exact failed attempts the user reviewed. Never retry an uncertain request,
    /// a partial transcript, a daily summary, an edited meeting or another attempt that has replaced it.</summary>
    public async Task<int> RetryFailedMinutesAsync(IReadOnlyDictionary<Guid, string> confirmedAttempts,
        CancellationToken ct = default)
    {
        EnsureInitialized();
        if (confirmedAttempts.Count == 0) return 0;
        await operations.WaitAsync(ct);
        int queued;
        try
        {
            if (!TextServiceReady) throw new InvalidOperationException("请先检查文字服务的地址、模型和密钥。");
            await ImportSourcesAsync(false, ct, allowAutoQueue: false);
            var attempts = new Dictionary<Guid, string>();
            foreach (var row in await GetMeetingSummariesAsync(ct))
            {
                if (!row.CanRetryFailedMinutes || row.ProcessingAttempt is not { } attempt ||
                    !confirmedAttempts.TryGetValue(row.Id, out var confirmed) || confirmed != attempt ||
                    !Guid.TryParseExact(attempt.Split(':')[0], "N", out var jobId)) continue;
                attempts[jobId] = attempt;
            }
            ct.ThrowIfCancellationRequested();
            queued = repository.RetryFailedMeetings(attempts, settings.EnableLongMeetingSplit);
        }
        finally { operations.Release(); }
        if (queued > 0) { RaiseChanged(); Wake(); }
        return queued;
    }
}
