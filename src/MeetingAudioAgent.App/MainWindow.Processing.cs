using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private sealed record ProcessingIssue(Guid RecordingId, string Title, string Status, bool IsMinutes,
        bool OpenRecordingList, string Key, string Fingerprint);

    private ProcessingIssue[] _currentProcessingIssues = [];
    private ProcessingIssue[] _queueIssues = [];
    private string? _legacyBatchStatus;
    private void QueueCancelLegacy_Click(object sender, RoutedEventArgs e) => _todayWeb?.CancelLegacyBatch();
    private Dictionary<string, string> _dismissedProcessingIssues = new(StringComparer.Ordinal);
    private string ProcessingDismissalsPath => Path.Combine(_services.Paths.DataRoot, "processing-dismissals.json");

    private CustomPopupPlacement[] PlaceProcessingDetails(System.Windows.Size popup, System.Windows.Size target, System.Windows.Point offset)
    {
        // The popup has its own HWND and can have a different DPI from the shell window.
        var popupScale = VisualTreeHelper.GetDpi(QueueDetailsCard).DpiScaleY;
        var shellScale = VisualTreeHelper.GetDpi(QueueStatusBar).DpiScaleY;
        var heightInShellUnits = popup.Height * Math.Max(1, popupScale / shellScale);
        return [new(new System.Windows.Point(-12, -heightInShellUnits - 16), PopupPrimaryAxis.Horizontal)];
    }

    private void LoadProcessingDismissals()
    {
        if (_services.IsReviewOnly) return;
        try
        {
            if (File.Exists(ProcessingDismissalsPath))
                _dismissedProcessingIssues = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ProcessingDismissalsPath)) ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine(error);
        }
    }

    private void SaveProcessingDismissals(Dictionary<string, string> dismissals)
    {
        var path = ProcessingDismissalsPath;
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(dismissals));
        File.Move(temporary, path, overwrite: true);
        _dismissedProcessingIssues = dismissals;
    }

    private static IEnumerable<ProcessingIssue> IssuesFor(RecordingRow row)
    {
        var recording = row.Model;
        if (recording.ProcessingReviewKey is { } revision)
        {
            var fingerprint = FormattableString.Invariant($"{revision}|{recording.ContentHash}|{recording.SourceModifiedUtc:O}|{recording.Error}");
            var status = recording.State switch
            {
                RecordingState.Failed => "转写失败",
                RecordingState.Partial => "部分转写未完成",
                RecordingState.Uncertain => "转写结果不确定",
                _ => "录音源文件已变更"
            };
            yield return new(row.Id, row.DisplayTitle, status, false,
                recording.State == RecordingState.SourceChanged || recording.TotalChunks == 0,
                $"recording/{row.Id:N}", Fingerprint(fingerprint));
        }

        if (row.Meeting is { Status: MinutesJobState.Failed or MinutesJobState.Uncertain } meeting)
        {
            var status = meeting.Status == MinutesJobState.Failed ? "纪要生成失败" : "纪要结果待核对";
            yield return new(row.Id, row.DisplayTitle, status, true, false, $"minutes/{row.Id:N}",
                Fingerprint($"{meeting.Status}|{meeting.ProcessingAttempt}|{meeting.CurrentVersionId}|{meeting.Error}"));
        }

        static string Fingerprint(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private void UpdateProcessingIssues(IEnumerable<RecordingRow> rows)
    {
        ProcessingIssue[] current = _services.IsReviewOnly ? [] : rows.SelectMany(IssuesFor).ToArray();
        if (!_currentProcessingIssues.SequenceEqual(current))
        {
            // A later attempt should be visible again after the ignored condition has cleared.
            var active = current.Select(issue => (issue.Key, issue.Fingerprint)).ToHashSet();
            var resolved = _currentProcessingIssues.Where(issue => _dismissedProcessingIssues.ContainsKey(issue.Key)
                && !active.Contains((issue.Key, issue.Fingerprint))).ToArray();
            if (resolved.Length > 0)
            {
                var dismissals = new Dictionary<string, string>(_dismissedProcessingIssues);
                foreach (var issue in resolved) dismissals.Remove(issue.Key);
                try { SaveProcessingDismissals(dismissals); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    _dismissedProcessingIssues = dismissals;
                    System.Diagnostics.Debug.WriteLine(error);
                }
            }
            _currentProcessingIssues = current;
        }

        var visible = current.Where(issue => _dismissedProcessingIssues.GetValueOrDefault(issue.Key) != issue.Fingerprint).ToArray();
        if (_queueIssues.SequenceEqual(visible)) return;
        _queueIssues = visible;
        _queueNeedsAttention = visible.Length > 0;
        QueueIssueItems.ItemsSource = visible;
        QueueIssueItems.Visibility = _queueNeedsAttention ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void QueueStatus_Click(object sender, RoutedEventArgs e)
    {
        if (_legacyBatchStatus is null && _queueIssues.FirstOrDefault() is { } issue) await RunAsync(() => OpenProcessingIssueAsync(issue));
        else QueueStatusToggle.IsChecked = QueueStatusToggle.IsChecked != true;
    }

    private async void QueueIssueOpen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ProcessingIssue issue }) await RunAsync(() => OpenProcessingIssueAsync(issue));
    }

    private void QueueIssueIgnore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ProcessingIssue issue } || !_queueIssues.Contains(issue)) return;
        if (DismissProcessingIssue(issue)) SetStatus($"已忽略「{issue.Title}」的提示。", StatusTone.Success);
    }

    private void AcknowledgeRecordingIssue(Guid recordingId)
    {
        if (_queueIssues.FirstOrDefault(issue => !issue.IsMinutes && issue.RecordingId == recordingId) is { } issue)
            DismissProcessingIssue(issue);
    }

    private bool DismissProcessingIssue(ProcessingIssue issue)
    {
        try
        {
            SaveProcessingDismissals(new Dictionary<string, string>(_dismissedProcessingIssues) { [issue.Key] = issue.Fingerprint });
            UpdatePauseState();
            _recordingsWeb?.RequestRefresh(immediate: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetStatus("后台事项状态未保存。" + error.Message, StatusTone.Error);
            return false;
        }
    }

    private async Task OpenProcessingIssueAsync(ProcessingIssue issue)
    {
        QueueStatusToggle.IsChecked = false;
        if (!_queueIssues.Contains(issue)) return;
        if (issue.IsMinutes)
        {
            await FocusMinutesFailureAsync(issue.RecordingId);
            return;
        }
        if (!issue.OpenRecordingList)
        {
            await OpenTranscriptAsync(issue.RecordingId);
            Detail.FocusProcessingIssue(issue.RecordingId);
            return;
        }

        RecordingSearch.Clear();
        RecordingFilter.SelectedIndex = 0;
        Navigate(AppPage.Recordings);
        if (!App.WebUiEnabled && ViewModel.Recordings.FirstOrDefault(row => row.Id == issue.RecordingId) is { } row)
        {
            ExpandRecordingDays([row]);
            Recordings.SelectedItem = row;
            Recordings.ScrollIntoView(row);
            Recordings.Focus();
        }
        RecordingsFocusRequested?.Invoke(this, [issue.RecordingId]);
    }
}
