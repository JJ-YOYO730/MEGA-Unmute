using System.Windows;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private RecordingsWebPage? _recordingsWeb;
    private bool _canToggleTranscriptionPause;
    internal RecordingsWebPage? RecordingsWeb => _recordingsWeb;

    private async Task InitializeRecordingsWebAsync()
    {
        if (!App.WebUiEnabled) return;
        RecordingsFocusRequested += (_, ids) => _recordingsWeb?.Focus(ids);
        var recordings = _recordingsWeb = new RecordingsWebPage(RecordingsWebHost, _services, ViewModel, new RecordingsWebActions(
            Start: ids => RunAsync(() => StartRecordingsAsync(ids)),
            Confirm: ids => RunAsync(() => ConfirmRecordingsAsync(ids)),
            Merge: MergeSelectedRecordingsAsync,
            RetryFailed: RetryFailedRecordingsAsync,
            Retranscribe: RetranscribeSelectedRecordingAsync,
            OpenMeeting: id => RunAsync(() => OpenMeetingAsync(id)),
            OpenTranscript: id => RunAsync(() => OpenTranscriptAsync(id)),
            Import: () => RunAsync(ImportFolderAsync),
            Scan: () => RunAsync(ScanLocalAsync),
            ScanActive: () => IsScanActive,
            TogglePause: TogglePause,
            SetAutoRun: enabled => { var applied = SetAutomaticRun(enabled); UpdateAutomaticRunState(); return applied; },
            OpenProcessingSettings: () => Navigate(AppPage.Settings),
            RetryMinutes: quotaOnly => RunAsync(() => RetryMinutesWithConfirmationAsync(quotaOnly)),
            Continuations: ShowContinuationSuggestionsAsync,
            ImportReport: ShowImportComparisonAsync,
            OpenCapture: () => Navigate(AppPage.Capture),
            SearchChanged: text => RecordingSearch.Text = text,
            Excluded: ExcludedRecordings,
            Delete: ids => DeleteRecordingsWithConfirmationAsync(ids),
            Restore: RestoreRecordingAsync,
            RestoreAndTranscribe: RestoreAndTranscribeAsync,
            Purge: PurgeRecordingWithConfirmationAsync,
            UndoTitle: UndoAutomaticTitleAsync,
            Info: () => new RecordingsWebInfo(QueueStatusText, ViewModel.Engine.IsPaused, _canToggleTranscriptionPause,
                _queueNeedsAttention, ContinuationSuggestionList.Count, HasImportComparison, ScanSummaryText)));
        recordings.Unavailable += (_, _) => ShowWebPageError(RecordingsWebHost, "录音列表加载失败", recordings.FailureReason);
        Closed += (_, _) => recordings.Dispose();
        RecordingsWebHost.Visibility = Visibility.Visible;
        try { await recordings.StartAsync(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ShowWebPageError(RecordingsWebHost, "录音列表加载失败", error.Message);
            return;
        }
        recordings.SetSearch(RecordingSearch.Text);
        recordings.RequestRefresh(immediate: true);
    }

    private bool _isConfirmingMinutesRetry;

    private async Task RetryMinutesWithConfirmationAsync(bool quotaOnly)
    {
        EnsureProcessingAvailable();
        if (_isConfirmingMinutesRetry) return;
        _isConfirmingMinutesRetry = true;
        try
        {
            var current = ViewModel.Recordings.Select(r => r.Meeting)
                .OfType<Core.Meetings.MeetingSummary>()
                .Where(m => m.CanRetryFailedMinutes && m.ProcessingAttempt is not null && (!quotaOnly || m.QuotaFailure))
                .DistinctBy(m => m.Id).ToArray();
            if (current.Length == 0)
            {
                SetStatus("当前没有可以批量重试的失败纪要。", StatusTone.Info);
                return;
            }
            var accepted = current.ToDictionary(m => m.Id, m => m.ProcessingAttempt!);
            var list = string.Join("\n", current.Take(6).Select(m => $"• {m.Title}"));
            if (current.Length > 6) list += $"\n另有 {current.Length - 6} 场";
            var scope = quotaOnly ? "因额度不足而失败的" : "失败的";
            if (!await DangerConfirmationDialog.ConfirmAsync(this, "重试失败纪要",
                $"将重试全部录音中 {current.Length} 场{scope}纪要。请先确认文字服务额度已恢复。\n\n{list}\n\n" +
                "只提交文字整理请求，可能产生费用。已完成、结果不确定或已变更的任务会跳过。不会重新转写音频。",
                $"重试 {current.Length} 场", danger: false)) return;
            var count = await _services.Meetings.RetryFailedMinutesAsync(accepted);
            await ViewModel.RefreshAsync();
            SetStatus($"已将 {count} 场失败纪要加入整理队列。" +
                (count == accepted.Count ? "" : $"已跳过 {accepted.Count - count} 场状态有变化的会议。"),
                count > 0 ? StatusTone.Success : StatusTone.Info);
        }
        finally { _isConfirmingMinutesRetry = false; }
    }
}
