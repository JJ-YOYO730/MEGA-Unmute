using System.Windows;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private CancellationTokenSource? _scanCancellation;

    private bool IsScanActive => _scanCancellation is not null;

    private CancellationTokenSource BeginScanActivity()
    {
        var cancellation = _scanCancellation = new();
        ScanActivityText.Text = "等待扫描…";
        CancelScanButton.IsEnabled = true;
        ScanActivityBar.Visibility = Visibility.Visible;
        ScanButton.IsEnabled = ImportFolder.IsEnabled = false;
        UpdateStatusVisibility();
        _recordingsWeb?.SetScanActive(true);
        return cancellation;
    }

    private IProgress<ScanProgress> CreateScanProgress(CancellationTokenSource cancellation) =>
        new Progress<ScanProgress>(progress =>
        {
            if (_scanCancellation != cancellation || cancellation.IsCancellationRequested) return;
            ScanActivityText.Text = progress.Phase == ScanPhase.Discovering
                ? $"正在查找音频 · 已发现 {progress.Found} 个"
                : $"正在核对音频 · 已处理 {progress.Processed}/{progress.Found} 个";
        });

    private void EndScanActivity()
    {
        _scanCancellation = null;
        ScanActivityBar.Visibility = Visibility.Collapsed;
        ScanButton.IsEnabled = ImportFolder.IsEnabled = !_services.IsReviewOnly;
        UpdateStatusVisibility();
        _recordingsWeb?.SetScanActive(false);
    }

    private async void CancelScan_Click(object sender, RoutedEventArgs e)
    {
        if (_scanCancellation is not { } cancellation || cancellation.IsCancellationRequested) return;
        CancelScanButton.IsEnabled = false;
        ScanActivityText.Text = "正在取消扫描…";
        await RunAsync(cancellation.CancelAsync);
    }

    private async Task CancelScanForExitAsync()
    {
        if (_scanCancellation is not { } cancellation) return;
        try { await cancellation.CancelAsync(); }
        catch (Exception error) { AppLog.Write("ScanCancel", error); }
    }

    private bool IsShuttingDown => _allowClose || System.Windows.Application.Current is App { IsExiting: true };
}
