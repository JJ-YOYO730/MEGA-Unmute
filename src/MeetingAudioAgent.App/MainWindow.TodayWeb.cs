using System.Windows;
using System.Windows.Controls;
using MeetingAudioAgent.App.Views;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private TodayWebPage? _todayWeb;
    internal TodayWebPage? TodayWeb => _todayWeb;
    private async Task InitializeTodayWebAsync()
    {
        if (!App.WebUiEnabled) return;
        var overview = _todayWeb = new TodayWebPage(TodayWebHost, _services, new TodayWebNavigation(
            OpenMeeting: id => RunAsync(() => OpenMeetingAsync(id)),
            OpenTranscript: id => RunAsync(() => OpenTranscriptAsync(id)),
            RetryFailedRecordings: RetryFailedRecordingsAsync,
            OpenFollowUps: () => Navigate(AppPage.Assistant),
            OpenCapture: () => Navigate(AppPage.Capture),
            CurrentCapture: () => Recorder?.Current,
            OpenSettings: () => Navigate(AppPage.Settings),
            OpenCalendarSettings: OpenCalendarSettings,
            FollowUpsChanged: NotifyFollowUpChangeAsync,
            OpenCompanion: OpenCompanionCardAsync,
            OpenEvidence: (meeting, line) => RunAsync(() => OpenFollowUpEvidenceAsync(meeting, line, false)),
            BatchStatus: (progress, feedback) =>
            {
                _legacyBatchStatus = progress;
                QueueCancelLegacy.Visibility = progress is null ? Visibility.Collapsed : Visibility.Visible;
                UpdatePauseState();
                if (feedback is not null) SetStatus(feedback);
            }));
        overview.DaySelected += SyncOverviewCalendarSelection;
        overview.CompanionCardsChanged(CompanionNowRows);
        overview.Unavailable += (_, _) => ShowWebPageError(TodayWebHost, "今日概览加载失败", overview.FailureReason);
        Closed += (_, _) => overview.Dispose();
        Assistant.RemindersChanged += (_, _) => overview.FollowUpsChanged();
        TodayWebHost.Visibility = Visibility.Visible;
        try { await overview.StartAsync(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ShowWebPageError(TodayWebHost, "今日概览加载失败", error.Message);
            return;
        }
        overview.RequestRefresh(immediate: true);
    }

    private static void ShowWebPageError(Grid host, string title, string? detail)
    {
        if (host.Children.OfType<TextBlock>().Any()) return;
        var message = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(detail) ? title : $"{title}\n{detail}",
            FontSize = 16, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center, HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Margin = new Thickness(24)
        };
        message.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Secondary");
        host.Children.Add(message);
    }
}
