namespace MeetingAudioAgent.Core.Meetings;

public sealed partial class MeetingMinutesCoordinator
{
    public async Task<int> BackfillMeetingTitlesAsync(CancellationToken ct = default)
    {
        EnsureInitialized();
        if (!backfillTitles) return 0;
        await operations.WaitAsync(ct);
        (int Updated, bool Changed) result;
        try
        {
            result = await Task.Run(() =>
            {
                var backfill = repository.BackfillMeetingTitles(engine.ExcludedMeetingIds(), ct);
                if (backfill.Changed && archiveMinutes)
                    foreach (var meeting in VisibleStoredMeetings())
                        ReconcileArchive(meeting, backgroundScan: true);
                return backfill;
            }, ct);
        }
        finally { operations.Release(); }
        if (result.Changed) RaiseChanged();
        return result.Updated;
    }

    public async Task UndoTitleBackfillAsync(Guid meetingId, CancellationToken ct = default)
    {
        EnsureInitialized();
        await operations.WaitAsync(ct);
        try
        {
            EnsureMeetingVisible(meetingId);
            var meeting = repository.GetMeeting(meetingId) ?? throw new KeyNotFoundException("会议不存在");
            if (!MeetingTitles.Display(meeting, null).CanUndo || meeting.TitleBackfill is not { } backfill)
                throw new InvalidOperationException("没有可撤销的标题回填。");
            repository.UpdateMeeting(meetingId, row => row with { TitleBackfill = backfill with { Undone = true } });
            ReconcileArchive(repository.GetMeeting(meetingId)!, backgroundScan: true);
        }
        finally { operations.Release(); }
        RaiseChanged();
    }
}
