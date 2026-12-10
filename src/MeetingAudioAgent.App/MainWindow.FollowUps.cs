using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using MeetingAudioAgent.Core.Assistant;

using MeetingAudioAgent.App.Presentation;
namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private readonly DispatcherTimer _followUpTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(1) };
    private readonly CancellationTokenSource _followUpLifetime = new();
    private Task _reminderCheck = Task.CompletedTask;
    private bool _reminderCheckRequested;
    private bool _followUpReminderProblem;
    private bool _followUpsDue;
    private int _followUpsDueCount;

    private void ConnectFollowUps()
    {
        Assistant.Connect(_services, RunAsync, OpenMeetingAsync, OpenFollowUpEvidenceAsync, OpenMeAsync, !_noTray && !_services.IsReviewOnly);
        Assistant.RemindersChanged += (_, _) => { _ = NotifyFollowUpChangeAsync(); if (!App.WebUiEnabled) Today.RequestFollowUpRefresh(); RefreshCompanionPersonPanel(); };
        Today.ConnectFollowUps(() => Navigate(AppPage.Assistant), NotifyFollowUpChangeAsync);
        _followUpTimer.Tick += async (_, _) => await UpdateFollowUpRemindersAsync();
    }

    private void StartFollowUpClock()
    {
        if (_services.IsReviewOnly) return;
        _followUpTimer.Start();
        _ = UpdateFollowUpRemindersAsync();
    }

    private void StopFollowUpClock()
    {
        _followUpTimer.Stop();
        _followUpLifetime.Cancel();
    }

    internal Task WaitForFollowUpRemindersAsync() => _reminderCheck;

    private Task NotifyFollowUpChangeAsync()
    {
        RequestCompanionEvaluation(includeMeetings: true);
        return UpdateFollowUpRemindersAsync();
    }

    internal Task UpdateFollowUpRemindersAsync()
    {
        if (_services.IsReviewOnly || _followUpLifetime.IsCancellationRequested) return Task.CompletedTask;
        _reminderCheckRequested = true;
        return _reminderCheck.IsCompleted ? _reminderCheck = ReadRemindersAsync() : _reminderCheck;
    }

    private async Task ReadRemindersAsync()
    {
        var cancellation = _followUpLifetime.Token;
        while (_reminderCheckRequested && !cancellation.IsCancellationRequested)
        {
            _reminderCheckRequested = false;
            try
            {
                Assistant.RefreshReminderClock();
                var dueCount = await Task.Run(() => _services.FollowUps.GetDueCountAsync(cancellation), cancellation);
                if (cancellation.IsCancellationRequested) return;
                AssistantBadge.Text = dueCount > 99 ? "99+" : dueCount.ToString(CultureInfo.InvariantCulture);
                AssistantBadge.Visibility = dueCount == 0 ? Visibility.Collapsed : Visibility.Visible;
                AutomationProperties.SetName(NavAssistant, dueCount == 0 ? "我的跟进，Ctrl+3" : $"我的跟进，{dueCount} 项今日或逾期提醒，Ctrl+3");
                NavAssistant.ToolTip = dueCount == 0 ? "我的跟进（Ctrl+3）" : $"{dueCount} 项今日或逾期提醒（Ctrl+3）";
                var cleared = _followUpsDueCount > 0 && dueCount == 0;
                _followUpsDue = dueCount != 0;
                _followUpsDueCount = dueCount;
                RefreshTrayIcon();
                UpdateFloatingPip();
                RequestPipNotes();
                if (cleared) _floatingPip?.Acknowledge();

                if (TrayBalloonAvailable && !Assistant.IsWritingReminderSettings)
                    await SendDueTrayNotificationsAsync(cancellation);
                _followUpReminderProblem = false;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception)
            {
                if (cancellation.IsCancellationRequested || _followUpReminderProblem) continue;
                _followUpReminderProblem = true;
                if (IsVisible) SetStatus("未能检查跟进提醒。可在「我的跟进」刷新后重试。", StatusTone.Warning);
            }
        }
    }

    private async Task SendDueTrayNotificationsAsync(CancellationToken cancellation)
    {
        var revision = Assistant.DesktopReminderRevision;
        var service = _services.FollowUps;
        var claimed = await Task.Run(() => service.ClaimDueRemindersAsync(cancellation), cancellation);
        if (claimed.Count == 0) return;
        IReadOnlyList<FollowUpReminder> unsent = claimed;
        try
        {
            if (!CanSendTrayNotifications(revision, cancellation)) return;
            var eligible = await Task.Run(() => service.GetStillEligibleClaimedRemindersAsync(claimed, cancellation), cancellation);
            if (eligible.Count == 0 || !CanSendTrayNotifications(revision, cancellation) || _tray is not { } tray) return;

            // The OS controls display after this call. Retrying an attempted delivery can produce a duplicate.
            unsent = claimed.Except(eligible).ToArray();
            tray.ShowBalloon(TrayBalloonKind.FollowUp, 5500, $"{App.ProductName} · 跟进提醒", $"{eligible.Count} 项跟进已到期。点击查看。", System.Windows.Forms.ToolTipIcon.Info);
        }
        finally
        {
            if (unsent.Count > 0) await Task.Run(() => service.ReleaseUndeliveredRemindersAsync(unsent));
        }
    }

    private bool CanSendTrayNotifications(long revision, CancellationToken cancellation) =>
        !cancellation.IsCancellationRequested && TrayBalloonAvailable
        && !Assistant.IsWritingReminderSettings && Assistant.DesktopReminderRevision == revision;

    private void AssistantNavigation_Click(object sender, RoutedEventArgs e) => Navigation_Invoked(sender, e);

    private void ShowFollowUpsFromTray()
    {
        ShowFromTray();
        Navigate(AppPage.Assistant);
        Assistant.Sections.SelectedItem = Assistant.FollowUpTab;
    }

    private async Task OpenFollowUpEvidenceAsync(Guid meetingId, string lineId, bool play)
    {
        await OpenTranscriptAtAsync(meetingId, lineId);
        if (play) await Detail.PlayUtteranceAsync();
    }
}
