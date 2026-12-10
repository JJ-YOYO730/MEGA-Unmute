using System.IO;
using System.Windows.Threading;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App;

// Pip's panel notes: the next promise with a 完成 button, a waiting weekly letter, and one small remark
// (a meeting-rhythm habit or a newly brightened topic sticker). All computed locally.
public partial class MainWindow
{
    private FollowUpTask? _pipPromise;
    private DateOnly? _pipLetterWeek;
    private string? _pipStickerRemark;
    private bool _pipNotesQueued;

    private static DateOnly WeekOf(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    /// <summary>Coalesces refresh requests from recordings, follow-ups and the clock.</summary>
    private void RequestPipNotes()
    {
        if (_noTray || _pipStopped || _pipNotesQueued) return;
        _pipNotesQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
        {
            _pipNotesQueued = false;
            await RefreshPipNotesAsync();
        }));
    }

    private async Task RefreshPipNotesAsync()
    {
        if (_floatingPip is null || _services.IsReviewOnly) return;
        try
        {
            var now = DateTimeOffset.Now;
            var center = await _services.FollowUps.ReadStoredCenterAsync();
            _pipPromise = PipNotes.NextPromise(center.Tasks, now);

            var today = DateOnly.FromDateTime(now.LocalDateTime);
            var week = WeekOf(today);
            var settings = await Task.Run(_services.Companion.ReadSettings);
            var letterTime = today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
                || today.DayOfWeek == DayOfWeek.Friday && TimeOnly.FromDateTime(now.LocalDateTime) >= settings.WeeklyReviewTime;
            _pipLetterWeek = letterTime && !_services.Pip.LetterRead(week)
                && ViewModel.Recordings.Any(row => row.Meeting?.StartUtc is { } start && WeekOf(DateOnly.FromDateTime(start.LocalDateTime)) == week)
                ? week : null;

            var meetings = ViewModel.Recordings.Select(row => row.Meeting).OfType<MeetingSummary>()
                .Where(meeting => meeting.StartUtc is not null).ToArray();
            var stickers = PipNotes.Stickers(MeetingTopics.Find(meetings.Where(meeting => meeting.HasMinutes).Select(meeting => (meeting.Id, meeting.Title))));
            var raised = await Task.Run(() => _services.Pip.RaiseStickers(stickers.ToDictionary(sticker => sticker.Label, sticker => sticker.Level)));
            if (raised.Count > 0 && stickers.FirstOrDefault(sticker => sticker.Label == raised[0]) is { } fresh)
            {
                _pipStickerRemark = $"新贴纸：「{fresh.Label}」已经聊了 {fresh.Meetings} 场。";
                _floatingPip?.Celebrate();
            }
            var rhythm = PipNotes.Rhythm(meetings.Select(meeting => new RhythmMeeting(meeting.StartUtc!.Value.LocalDateTime,
                meeting.DurationMs ?? 0)).ToArray(), today);

            var zone = TimeZoneInfo.Local;
            _floatingPip?.SetNotes(new(_pipPromise?.DisplayTitle,
                _pipPromise?.DueUtc is { } due ? PipNotes.DueLabel(due, now, zone) : null,
                _pipLetterWeek is not null, _pipStickerRemark ?? rhythm));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine("未能刷新 Pip 小记：" + error.Message);
        }
    }

    private async Task<PipCommandResult> RunPipNoteCommandAsync(PipCommand action)
    {
        switch (action)
        {
            case PipCommand.CompletePromise when _pipPromise is { } promise:
                await _services.FollowUps.SetTaskStateAsync(promise.Id, FollowUpTaskState.Completed);
                _pipPromise = null;
                RequestPipNotes();
                return new($"已完成：{promise.DisplayTitle}");
            case PipCommand.Letter when _pipLetterWeek is { } week:
                _services.Pip.MarkLetterRead(week);
                _pipLetterWeek = null;
                RequestPipNotes();
                ShowFromTray();
                Navigate(AppPage.Today);
                _todayWeb?.OpenWeeklyReview(week);
                return default;
        }
        return default;
    }
}
