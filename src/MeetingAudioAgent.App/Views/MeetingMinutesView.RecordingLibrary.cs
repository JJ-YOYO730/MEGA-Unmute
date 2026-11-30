using System.Windows;

namespace MeetingAudioAgent.App.Views;

public partial class MeetingMinutesView
{
    internal event Func<Guid, Task>? DeleteMeetingRequested;

    private void UpdateDeleteMeetingMenu()
    {
        var available = _detail is not null && _services?.IsReviewOnly == false;
        DeleteMeetingMenu.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!available) return;
        var reason = _services!.Engine.GetRecordingDeletionBlockReason(_detail!.Meeting.Id);
        DeleteMeetingMenu.ToolTip = reason;
        DeleteMeetingMenu.IsEnabled = reason is null;
    }

    private async void DeleteMeeting_Click(object sender, RoutedEventArgs e)
    {
        if (_detail?.Meeting.Id is not { } id || DeleteMeetingRequested is not { } delete) return;
        await delete(id);
    }

    internal void ForgetDeletedMeeting()
    {
        _navigation++;
        _detail = null;
        _preview = null;
        _editor = null;
        _metadataDirty = false;
        _refreshRequested = false;
        _renderedDocument = null;
        _renderedDataJson = null;
        _htmlSourceDocument = null;
        MinutesReader.Document = null;
        EditPanel.Visibility = Metadata.Visibility = History.Visibility = ReadingPane.Visibility = Visibility.Collapsed;
    }
}
