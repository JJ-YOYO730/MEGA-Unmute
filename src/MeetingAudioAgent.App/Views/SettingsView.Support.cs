using System.Globalization;
using System.IO;
using System.Windows;
using MeetingAudioAgent.App.Diagnostics;
using MeetingAudioAgent.App.Presentation;

namespace MeetingAudioAgent.App.Views;

public partial class SettingsView
{
    private bool _exportingIssueLog;
    private string _issueExportTone = "";
    private bool CanExportIssueLog => _services is { IsReviewOnly: false } && !_exportingIssueLog;

    private async void ExportIssueLog_Click(object sender, RoutedEventArgs e) => await _run(ExportIssueLogAsync);

    private async Task ExportIssueLogAsync()
    {
        if (!CanExportIssueLog) return;
        _exportingIssueLog = true;
        ExportIssueLog.IsEnabled = false;
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出问题日志",
                Filter = "问题日志压缩包 (*.zip)|*.zip",
                DefaultExt = ".zip",
                AddToRecent = false,
                CreateTestFile = false,
                FileName = "Unmute-问题日志-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".zip"
            };
            var owner = Window.GetWindow(this) ?? System.Windows.Application.Current.MainWindow;
            var accepted = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
            if (accepted != true) { ShowIssueExportStatus(""); return; }

            if (!".zip".Equals(Path.GetExtension(dialog.FileName), StringComparison.OrdinalIgnoreCase))
            {
                ShowIssueExportStatus("请选择以 .zip 结尾的文件名。", StatusTone.Error);
                return;
            }

            ShowIssueExportStatus("正在导出问题日志…");
            await SupportBundle.ExportAsync(_services, dialog.FileName);
            ShowIssueExportStatus("问题日志已保存到所选位置。可将 ZIP 发给开发者。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            ShowIssueExportStatus("暂时无法导出问题日志。请换一个可写的文件夹后重试。", StatusTone.Error);
        }
        finally
        {
            _exportingIssueLog = false;
            ExportIssueLog.IsEnabled = CanExportIssueLog;
            WebFormChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ShowIssueExportStatus(string message, StatusTone tone = StatusTone.Info)
    {
        _issueExportTone = tone == StatusTone.Error ? "error" : "";
        UiFeedback.Show(IssueExportStatus, message, tone);
        WebFormChanged?.Invoke(this, EventArgs.Empty);
    }
}
