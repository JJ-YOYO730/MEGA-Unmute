using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Threading;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using Button = System.Windows.Controls.Button;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private IReadOnlyList<RecordingRow> _filteredRecordings = [];
    private IReadOnlyList<RecordingRow> _recentlyDeletedRecordings = [];
    private Task _exclusionsLoad = Task.CompletedTask;
    private bool _exclusionsRequested;
    private bool _recordingPromptOpen;
    private Func<Task>? _statusUndoAction;

    private RecordingVisibility ClassicRecordingVisibility => RecordingFilter?.SelectedIndex switch
    {
        5 => RecordingVisibility.Filtered,
        6 => RecordingVisibility.RecentlyDeleted,
        _ => RecordingVisibility.Library
    };

    private IReadOnlyList<RecordingRow> ExcludedRecordings(RecordingVisibility visibility) =>
        visibility == RecordingVisibility.Filtered ? _filteredRecordings : _recentlyDeletedRecordings;

    private void ConnectRecordingLibrary()
    {
        RecordingsClassic.IsVisibleChanged += (_, _) => RequestExcludedRecordingsIfVisible();
        RecordingsWebHost.IsVisibleChanged += (_, _) => RequestExcludedRecordingsIfVisible();
        ViewModel.Refreshed += (_, _) => RequestExcludedRecordingsIfVisible();
        Minutes.DeleteMeetingRequested += id => RunAsync(() => DeleteRecordingsWithConfirmationAsync([id], fromMeeting: true));
    }

    private void RequestExcludedRecordingsIfVisible()
    {
        if (RecordingsClassic.IsVisible || RecordingsWebHost.IsVisible) _ = RefreshRecordingExclusionsAsync();
    }

    private Task RefreshRecordingExclusionsAsync()
    {
        _exclusionsRequested = true;
        return _exclusionsLoad.IsCompleted ? _exclusionsLoad = LoadRecordingExclusionsAsync() : _exclusionsLoad;
    }

    private async Task LoadRecordingExclusionsAsync()
    {
        do
        {
            _exclusionsRequested = false;
            try
            {
                var engine = _services.Engine;
                var (filtered, deleted) = await Task.Run(async () =>
                    (await engine.GetExcludedRecordingsAsync(RecordingVisibility.Filtered),
                     await engine.GetExcludedRecordingsAsync(RecordingVisibility.RecentlyDeleted)));
                var zone = MeetingTime.GetTimeZone(ViewModel.Settings.MeetingsTimeZoneId);
                var toRow = (RecordingSummary model) => new RecordingRow(model)
                {
                    LocalRecordingTime = (model.SourceModifiedUtc ?? model.ExcludedAtUtc) is { } date
                        ? TimeZoneInfo.ConvertTime(date, zone) : null,
                    LocalExclusionTime = model.ExcludedAtUtc is { } excludedAt ? TimeZoneInfo.ConvertTime(excludedAt, zone) : null
                };
                var nextFiltered = filtered.Select(toRow).ToArray();
                var nextDeleted = deleted.Select(toRow).ToArray();
                if (_filteredRecordings.SequenceEqual(nextFiltered) && _recentlyDeletedRecordings.SequenceEqual(nextDeleted)) continue;
                _filteredRecordings = nextFiltered;
                _recentlyDeletedRecordings = nextDeleted;
                ShowClassicRecordingCollection();
                _recordingsWeb?.RequestRefresh();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (RecordingsClassic.IsVisible || RecordingsWebHost.IsVisible)
                    SetStatus("刷新已过滤和最近删除的录音未完成。" + error.Message, StatusTone.Warning);
            }
        } while (_exclusionsRequested);
    }

    private void ShowClassicRecordingCollection()
    {
        if (Recordings?.ItemsSource is null || ViewModel is null) return;
        var visibility = ClassicRecordingVisibility;
        IEnumerable source = visibility == RecordingVisibility.Library ? ViewModel.Recordings : ExcludedRecordings(visibility);
        if (!ReferenceEquals(source, Recordings.ItemsSource))
        {
            var selected = SelectedIds();
            Recordings.ItemsSource = source;
            CollectionViewSource.GetDefaultView(source).Filter = FilterRecording;
            ApplyRecordingLayout();
            RestoreRecordingSelection(selected);
        }
        RefreshRecordingFilter();
    }

    private void UpdateClassicRecordingActions(RecordingRow[] selected)
    {
        var visibility = ClassicRecordingVisibility;
        var pending = visibility == RecordingVisibility.RecentlyDeleted;
        var reason = selected.Select(row => row.Model.DeletionBlockReason).FirstOrDefault(text => text is not null);
        DeleteSelectedRecordings.Visibility = _services.IsReviewOnly || pending ? Visibility.Collapsed : Visibility.Visible;
        DeleteSelectedRecordings.IsEnabled = selected.Length > 0 && reason is null;
        DeleteSelectedRecordings.ToolTip = reason ?? "将选择的录音移到最近删除";
        RestoreSelectedRecording.Visibility = !_services.IsReviewOnly && visibility != RecordingVisibility.Library ? Visibility.Visible : Visibility.Collapsed;
        RestoreSelectedRecording.IsEnabled = selected.Length == 1;
        RestoreSelectedRecording.Content = pending ? "恢复" : "恢复到录音库";
        PurgeSelectedRecording.Visibility = !_services.IsReviewOnly && pending ? Visibility.Visible : Visibility.Collapsed;
        PurgeSelectedRecording.IsEnabled = selected.Length == 1;
    }

    private async void DeleteSelectedRecordings_Click(object sender, RoutedEventArgs e) =>
        await RunAsync(() => DeleteRecordingsWithConfirmationAsync(SelectedIds()));

    private async void RestoreSelectedRecording_Click(object sender, RoutedEventArgs e)
    {
        if (Recordings.SelectedItem is RecordingRow row) await RunAsync(() => RestoreRecordingAsync(row.Id));
    }

    private async void PurgeSelectedRecording_Click(object sender, RoutedEventArgs e)
    {
        if (Recordings.SelectedItem is RecordingRow row) await RunAsync(() => PurgeRecordingWithConfirmationAsync(row.Id));
    }

    private void RecordingRowMore_Click(object sender, RoutedEventArgs e)
    {
        if (_services.IsReviewOnly || sender is not Button { DataContext: RecordingRow row } button) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        if (row.Model.Visibility != RecordingVisibility.Library)
            Add(row.Model.Visibility == RecordingVisibility.Filtered ? "恢复到录音库" : "恢复", () => RestoreRecordingAsync(row.Id));
        if (row.Model.Visibility == RecordingVisibility.Filtered)
            Add("恢复并转写", () => RestoreAndTranscribeAsync(row.Id));
        if (row.Model.Visibility == RecordingVisibility.RecentlyDeleted)
            Add("彻底删除", () => PurgeRecordingWithConfirmationAsync(row.Id));
        else
        {
            if (row.Meeting?.CanUndoTitleBackfill == true)
                Add("恢复原标题", () => UndoAutomaticTitleAsync(row.Id));
            Add("删除", () => DeleteRecordingsWithConfirmationAsync([row.Id]), row.Model.DeletionBlockReason);
        }
        button.ContextMenu = menu;
        menu.IsOpen = true;

        void Add(string name, Func<Task> action, string? reason = null)
        {
            var item = new MenuItem { Header = name, IsEnabled = reason is null, ToolTip = reason };
            ToolTipService.SetShowOnDisabled(item, true);
            item.Click += async (_, _) => await RunAsync(action);
            menu.Items.Add(item);
        }
    }

    private const string MissingMeetingRecordingForDeletion = "该会议缺少原始录音记录，无法从录音库删除。";

    private async Task DeleteRecordingsWithConfirmationAsync(IReadOnlyCollection<Guid> ids, bool fromMeeting = false)
    {
        if (_services.IsReviewOnly || ids.Count == 0 || _recordingPromptOpen) return;
        var selected = ids.ToHashSet();
        var rows = ViewModel.Recordings.Concat(_filteredRecordings).Where(row => selected.Contains(row.Id))
            .DistinctBy(row => row.Id).ToArray();
        if (rows.Length != selected.Count)
        {
            if (!fromMeeting) throw new InvalidOperationException("录音列表已更新，请重新选择。");
            await RefreshMeetingAfterBlockedDeletionAsync(selected, MissingMeetingRecordingForDeletion);
            return;
        }
        var reason = await Task.Run(() => selected.Select(id => ViewModel.Engine.GetRecordingDeletionBlockReason(id)).FirstOrDefault(text => text is not null));
        if (reason is not null)
        {
            if (!fromMeeting) throw new InvalidOperationException(reason);
            await RefreshMeetingAfterBlockedDeletionAsync(selected, reason);
            return;
        }
        var dialog = new RecordingDeletionDialog(rows, meeting: fromMeeting) { Owner = this };
        if (!await ShowRecordingDeletionPromptAsync(dialog)) return;

        _recordingsWeb?.StopPlayback(ids);
        if (Minutes.MeetingId is { } meeting && selected.Contains(meeting)) ClearMinutesEvidence();
        if (Detail.LibraryRecordingId is { } recording && selected.Contains(recording)) Detail.StopPlayback();
        var recycleImported = dialog.RecycleImportedAudio;
        try { await Task.Run(() => ViewModel.Engine.DeleteRecordingsAsync(selected, recycleImported)); }
        catch (KeyNotFoundException) when (fromMeeting)
        {
            await RefreshMeetingAfterBlockedDeletionAsync(selected, MissingMeetingRecordingForDeletion);
            return;
        }
        HideDeletedRecordingDetails(selected);
        await RefreshRecordingLibraryAsync();
        SetStatus($"已删除 {selected.Count} 项录音。", StatusTone.Success, () => RestoreRecordingsAsync(selected, undo: true));
    }

    private async Task RefreshMeetingAfterBlockedDeletionAsync(HashSet<Guid> ids, string reason)
    {
        await ViewModel.RefreshAsync();
        if (Minutes.MeetingId is { } meeting && ids.Contains(meeting))
        {
            if (_services.Engine.GetRecordingVisibility(meeting) == RecordingVisibility.RecentlyDeleted)
                HideDeletedRecordingDetails(ids);
            else await Minutes.RefreshAsync();
        }
        SetStatus(reason, StatusTone.Warning);
    }

    private async Task RestoreAndTranscribeAsync(Guid id)
    {
        EnsureProcessingAvailable();
        if (ViewModel.Engine.GetRecordingVisibility(id) != RecordingVisibility.Filtered)
            throw new InvalidOperationException("已过滤列表已更新，请重新选择。");
        if (!CheckAsrRecoveryConfiguration()) return;
        await RestoreRecordingAsync(id);
        await StartRecordingsAsync([id]);
    }

    private Task RestoreRecordingAsync(Guid id) => RestoreRecordingsAsync([id], undo: false);

    private async Task RestoreRecordingsAsync(IEnumerable<Guid> ids, bool undo)
    {
        if (_services.IsReviewOnly) return;
        await Task.Run(() => ViewModel.Engine.RestoreRecordingsAsync(ids));
        await RefreshRecordingLibraryAsync();
        SetStatus(undo ? "已撤销删除。" : "录音已恢复。", StatusTone.Success);
    }

    private async Task PurgeRecordingWithConfirmationAsync(Guid id)
    {
        if (_services.IsReviewOnly || _recordingPromptOpen) return;
        var row = _recentlyDeletedRecordings.FirstOrDefault(item => item.Id == id)
            ?? throw new InvalidOperationException("最近删除已更新，请重新选择。");
        var dialog = new RecordingDeletionDialog([row], permanent: true) { Owner = this };
        if (!await ShowRecordingDeletionPromptAsync(dialog)) return;
        await Task.Run(() => ViewModel.Engine.PermanentlyDeleteRecordingAsync(id));
        await RefreshRecordingLibraryAsync();
        SetStatus("已彻底删除这条录音。", StatusTone.Success);
    }

    private async Task<bool> ShowRecordingDeletionPromptAsync(RecordingDeletionDialog dialog)
    {
        if (_recordingPromptOpen) return false;
        _recordingPromptOpen = true;
        try
        {
            // Leave the browser's message callback before running the owned dialog's dispatcher loop.
            await Dispatcher.Yield(DispatcherPriority.Background);
            return dialog.ShowWithBackdrop();
        }
        finally { _recordingPromptOpen = false; }
    }

    private async void StatusUndo_Click(object sender, RoutedEventArgs e)
    {
        var undo = _statusUndoAction;
        _webToastDecision?.TrySetResult(true);
        DismissStatus();
        if (undo is not null) await RunAsync(undo);
    }

    private void HideDeletedRecordingDetails(HashSet<Guid> ids)
    {
        var hideMinutes = Minutes.MeetingId is { } meeting && Deleted(meeting);
        var hideTranscript = Detail.LibraryRecordingId is { } recording && Deleted(recording);
        if (hideMinutes)
        {
            _minutesOpenRevision++;
            _minutesDocumentKey = null;
            _minutesData = null;
            Minutes.ForgetDeletedMeeting();
        }
        if (hideTranscript) Detail.ForgetDeletedRecording();
        if ((hideMinutes && Pages.SelectedIndex == (int)AppPage.Minutes) ||
            (hideTranscript && Pages.SelectedIndex == (int)AppPage.Transcript))
            Navigate(AppPage.Recordings);
        if (!hideMinutes && !hideTranscript) return;
        var previous = _navigationHistory.Reverse().ToArray();
        _navigationHistory.Clear();
        foreach (var page in previous)
        {
            if ((page == AppPage.Minutes && hideMinutes) || (page == AppPage.Transcript && hideTranscript)) continue;
            _navigationHistory.Push(page);
        }

        bool Deleted(Guid id) => ids.Contains(id) || ViewModel.Engine.GetRecordingVisibility(id) == RecordingVisibility.RecentlyDeleted;
    }

    private async Task RefreshRecordingLibraryAsync()
    {
        await ViewModel.RefreshAsync();
        await RefreshRecordingExclusionsAsync();
        _recordingsWeb?.RequestRefresh(immediate: true);
        CompanionFollowUpsUpdated();
    }

    private async Task UndoAutomaticTitleAsync(Guid id)
    {
        if (_services.IsReviewOnly) return;
        await Task.Run(() => _services.Meetings.UndoTitleBackfillAsync(id));
        await ViewModel.RefreshAsync();
        if (Minutes.MeetingId == id) await Minutes.RefreshAsync();
        SetStatus("已恢复原标题。", StatusTone.Success);
    }
}
