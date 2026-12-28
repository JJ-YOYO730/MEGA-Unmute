using System.IO;
using System.Text.Json;
using System.Windows;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Storage;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.App.Views;

public partial class SettingsView
{
    private bool _maintainingDatabases;
    private bool _maintenanceFailed;
    private bool CanMaintainDatabases => _services is { IsReviewOnly: false } && !_maintainingDatabases;

    private async void DatabaseAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string action })
            await _run(() => RunDatabaseActionAsync(action));
    }

    private void ShowDatabaseStatus(string message, bool failed = false)
    {
        _maintenanceFailed = failed;
        UiFeedback.Show(DatabaseStatus, message, failed ? StatusTone.Error : StatusTone.Info);
        WebFormChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task RunDatabaseActionAsync(string action)
    {
        if (!CanMaintainDatabases) return;
        var paths = _services.Paths;
        var folder = DatabaseMaintenance.BackupRoot(paths);
        _maintainingDatabases = true;
        DatabaseActions.IsEnabled = false;
        try
        {
            if (action == "database-open")
            {
                if (Directory.Exists(folder)) OpenSettingsLink(folder);
                else ShowDatabaseStatus("尚未生成资料库备份。");
                return;
            }
            if (action == "database-check")
            {
                ShowDatabaseStatus("正在本机检查资料库…");
                var report = await Task.Run(() => DatabaseMaintenance.Check(paths));
                ShowDatabaseStatus(report.Description, !report.Passed);
                return;
            }
            string result;
            if (action == "database-backup")
            {
                ShowDatabaseStatus("正在建立并校验资料库备份…");
                result = await Task.Run(() => DatabaseMaintenance.CreateBackup(paths));
            }
            else if (action == "database-restore")
            {
                var dialog = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = "选择本机资料库备份文件夹，将还原到新目录",
                    InitialDirectory = Directory.Exists(folder) ? folder : paths.DataRoot,
                    AddToRecent = false
                };
                var owner = Window.GetWindow(this) ?? System.Windows.Application.Current.MainWindow;
                if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) != true) return;
                var selection = dialog.FolderName;
                ShowDatabaseStatus("正在核对校验值并生成独立副本…");
                result = await Task.Run(() => DatabaseMaintenance.RestoreCopy(paths, selection));
            }
            else return;
            var operation = action == "database-backup" ? "备份已通过检查" : "已还原并检查独立副本，当前资料库未变";
            ShowDatabaseStatus($"{operation}。请在备份目录查看 {Path.GetFileName(result)}。");
        }
        catch (Exception error) when (error is SqliteException or IOException or InvalidDataException or JsonException
            or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            var message = action switch
            {
                "database-check" => "暂时无法检查资料库，请空闲时重试。",
                "database-open" => "暂时无法打开备份目录。",
                "database-restore" => "无法生成副本。请检查备份是否完整、未被改动且磁盘空间充足。当前资料库未变。",
                _ => "未完成备份。请确认资料库检查通过、磁盘空间充足，待数据停止更新后重试。"
            };
            ShowDatabaseStatus(message, true);
        }
        finally
        {
            _maintainingDatabases = false;
            DatabaseActions.IsEnabled = CanMaintainDatabases;
            WebFormChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
