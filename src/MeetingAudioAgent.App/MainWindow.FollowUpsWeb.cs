using System.Windows;
using MeetingAudioAgent.App.Views;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private FollowUpsWebPage? _followUpsWeb;
    internal FollowUpsWebPage? FollowUpsWeb => _followUpsWeb;

    private async Task InitializeFollowUpsWebAsync()
    {
        if (App.WebUiEnabled) await ShowFollowUpsWebAsync();
    }

    private async Task ShowFollowUpsWebAsync()
    {
        if (_followUpsWeb is null)
        {
            _followUpsWeb = new FollowUpsWebPage(FollowUpsWebHost, _services, new FollowUpsWebNavigation(
                OpenEvidence: (meeting, line, play) => RunAsync(() => OpenFollowUpEvidenceAsync(meeting, line, play)),
                OpenMeeting: meeting => RunAsync(() => OpenMeetingAsync(meeting)),
                OpenSection: OpenFollowUpSectionAsync,
                FollowUpsChanged: async () => { await NotifyFollowUpChangeAsync(); _todayWeb?.FollowUpsChanged(); Today.RequestFollowUpRefresh(); RefreshCompanionPersonPanel(); }));
            _followUpsWeb.Unavailable += (_, _) => ShowWebPageError(FollowUpsWebHost, "跟进页暂不可用", _followUpsWeb?.FailureReason);
            Closed += (_, _) => _followUpsWeb?.Dispose();
            Assistant.RemindersChanged += (_, _) => _followUpsWeb?.RequestRefresh();
        }
        FollowUpsWebHost.Visibility = Visibility.Visible;
        Assistant.Visibility = Visibility.Collapsed;
        // Starts on the first visit: WebView2 initializes only once its host is on screen.
        try { await _followUpsWeb.StartAsync(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ShowWebPageError(FollowUpsWebHost, "跟进页暂不可用", error.Message);
            return;
        }
        _followUpsWeb.RequestRefresh(immediate: true);
    }

    private async Task OpenFollowUpSectionAsync(string name)
    {
        if (name == "profile") { await OpenMeAsync(); return; }
        if (name is not ("prep" or "ask")) return;
        if (!App.WebUiEnabled)
        {
            Assistant.ShowSection(name);
            await Assistant.RefreshAsync();
            return;
        }
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        if (!FollowUpsWebHost.IsVisible) return;
        var view = new AssistantView();
        var dialog = new Window
        {
            Owner = this, Title = name == "prep" ? "会前回顾" : "问会议", Content = view,
            Width = 860, Height = 675, MinWidth = 460, MinHeight = 340,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        view.Connect(_services, RunAsync,
            id => { dialog.Close(); return OpenMeetingAsync(id); },
            (meeting, line, play) => { dialog.Close(); return OpenFollowUpEvidenceAsync(meeting, line, play); },
            OpenMeAsync, trayEnabled: false);
        view.ShowStandaloneSection(name);
        dialog.ShowDialog();
        _followUpsWeb?.RequestRefresh();
    }
}
