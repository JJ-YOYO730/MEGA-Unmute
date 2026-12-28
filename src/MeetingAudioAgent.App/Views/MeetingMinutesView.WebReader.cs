using System.Diagnostics;
using System.Windows;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App.Views;

public partial class MeetingMinutesView
{
    private bool _webReading;
    private bool _webReaderVisible;
    private bool ReaderIsVisible => IsVisible || _webReaderVisible;

    internal MeetingDetail? ReaderDetail => _detail;
    internal MinutesVersion? ReaderVersion => _preview;
    internal string ReaderNotice => MinutesNotice.Text;
    internal string ReaderDescription => MinutesEmptyDescription.Text;
    internal bool ReaderCanGenerate => Generate.IsEnabled;
    internal bool ReaderCanRetry => Retry.IsEnabled;
    internal bool ReaderCanEdit => EditMinutes.IsEnabled;
    internal bool ReaderHasHistory => HistoryMenu.IsEnabled;
    internal bool ReaderHasWorkspace => _editor is not null || Metadata.Visibility == Visibility.Visible;
    internal object? ReaderHistory => History.Visibility == Visibility.Visible
        ? new
        {
            selectedId = _preview?.Id,
            versions = Versions.Items.Cast<VersionOption>().Select(option => new { option.Version.Id, option.Label }).ToArray(),
            canRestore = Adopt.IsEnabled && _services?.IsReviewOnly == false,
            restoreReason = _preview?.SourceSpeakerExclusionVersion == _detail?.Source.SpeakerExclusionVersion
                ? null : "此版本的发言范围与当前会议不同，可预览。"
        }
        : null;
    internal event Action? ReaderChanged;
    internal event Action? ReaderWorkspaceClosed;
    internal event Action<Guid>? ReaderRegenerated;
    internal Action<string>? DiagnosticCopy { get; set; }
    internal Action<string>? DiagnosticOpenPath { get; set; }

    internal void SetWebReading(bool useWeb)
    {
        if (_webReading == useWeb) return;
        _webReading = useWeb;
        if (!useWeb && _detail is not null && _editor is null) RenderPreview();
    }

    internal void SetWorkspaceOnly(bool workspaceOnly) => MinutesToolbar.Visibility = MinutesStatusChrome.Visibility =
        workspaceOnly ? Visibility.Collapsed : Visibility.Visible;

    internal void WebReaderVisibilityChanged(bool visible)
    {
        _webReaderVisible = visible;
        if (visible) _ = RefreshVisibleAsync();
    }

    internal void OpenReaderWorkspace(string action)
    {
        switch (action)
        {
            case "edit": OpenEditor(); break;
            case "metadata": OpenMetadata(); break;
        }
    }

    internal void OpenReaderHistory(Guid? version = null)
    {
        if (!ReaderHasHistory || _editor is not null) return;
        History.Visibility = Visibility.Visible;
        if (version is { } id) PreviewReaderVersion(id);
        ReaderChanged?.Invoke();
    }

    internal void PreviewReaderVersion(Guid id)
    {
        if (History.Visibility == Visibility.Visible && Versions.Items.Cast<VersionOption>().FirstOrDefault(item => item.Version.Id == id) is { } option)
            Versions.SelectedItem = option;
    }

    internal void CloseReaderHistory()
    {
        if (History.Visibility != Visibility.Visible) return;
        History.Visibility = Visibility.Collapsed;
        SelectCurrentVersion();
        ReaderChanged?.Invoke();
    }

    internal async Task RunReaderActionAsync(string action, bool allowPartial)
    {
        switch (action)
        {
            case "generate" or "regenerate" when ReaderCanGenerate:
                await GenerateCurrentAsync(allowPartial && _detail?.Meeting.IsComplete == false);
                break;
            case "retry" when ReaderCanRetry: await RetryCurrentAsync(allowPartial && _detail?.Meeting.IsComplete == false); break;
            case "restoreVersion" when History.Visibility == Visibility.Visible && Adopt.IsEnabled:
                await RestoreVersionAsync();
                CloseReaderHistory();
                break;
            case "copy": await CopyCurrentAsync(); break;
            case "exportHtml": await ExportAsync(true); break;
            case "exportText": await ExportAsync(false); break;
            case "openHtml": await OpenHtmlAsync(); break;
            case "refreshArchive" when CanRefreshArchive: await RefreshArchiveAsync(); break;
            case "archive" or "locateMinutes" or "locateTranscript": await OpenArchiveAsync(action); break;
        }
    }

    private void OpenReaderPath(string path)
    {
        if (DiagnosticOpenPath is { } open) open(path);
        else Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }
}
