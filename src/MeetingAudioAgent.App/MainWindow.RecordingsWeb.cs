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
            Continuations: ShowContinuationSuggestionsAsync,
            ImportReport: ShowImportComparisonAsync,
            OpenCapture: () => Navigate(AppPage.Capture),
            SearchChanged: text => RecordingSearch.Text = text,
            Excluded: ExcludedRecordings,
            Delete: ids => DeleteRecordingsWithConfirmationAsync(ids),
            Restore: RestoreRecordingAsync,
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
}
