using System.Windows;
using System.Windows.Controls;
using Binding = System.Windows.Data.Binding;
using DataGrid = System.Windows.Controls.DataGrid;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private IReadOnlyList<ImportComparisonRow> _lastImportComparison = [];
    private int _lastImportComparisonUnavailable;

    private string SetImportComparison(ScanResult scan)
    {
        _lastImportComparison = scan.ImportMatches.Select(match => new ImportComparisonRow(match)).ToArray();
        var exact = _lastImportComparison.Where(row => row.Match.Kind == AudioImportMatchKind.Identical)
            .Select(row => row.Match.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var overlap = _lastImportComparison.Where(row => row.Match.Kind == AudioImportMatchKind.SuspectedOverlap)
            .Select(row => row.Match.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        ImportComparisonDetails.Visibility = exact + overlap + scan.ImportComparisonUnavailable > 0 ? Visibility.Visible : Visibility.Collapsed;
        _lastImportComparisonUnavailable = scan.ImportComparisonUnavailable;
        return ImportComparisonDetails.Visibility == Visibility.Visible
            ? $"\n相同 {exact} 个 · 疑似重叠 {overlap} 个" + (scan.ImportComparisonUnavailable > 0 ? $" · 无法比对 {scan.ImportComparisonUnavailable} 个" : "")
            : "";
    }

    private void ImportComparisonDetails_Click(object sender, RoutedEventArgs e) => _ = ShowImportComparisonAsync();
    internal Task ShowImportComparisonAsync() => RunAsync(async () =>
    {
        var list = new DataGrid { IsReadOnly = true, AutoGenerateColumns = false, SelectionMode = DataGridSelectionMode.Single, ItemsSource = _lastImportComparison };
        list.Columns.Add(new DataGridTextColumn { Header = "导入文件", Binding = new Binding(nameof(ImportComparisonRow.File)), Width = new DataGridLength(3, DataGridLengthUnitType.Star) });
        list.Columns.Add(new DataGridTextColumn { Header = "比对结果", Binding = new Binding(nameof(ImportComparisonRow.Outcome)), Width = 165 });
        list.Columns.Add(new DataGridTextColumn { Header = "对应录音", Binding = new Binding(nameof(ImportComparisonRow.Existing)), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        var open = new System.Windows.Controls.Button { Content = "打开对应录音", IsEnabled = _lastImportComparison.Count > 0, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        open.SetResourceReference(StyleProperty, "Primary");
        var panel = new DockPanel { Margin = new Thickness(24) };
        if (_lastImportComparisonUnavailable > 0)
        {
            var warning = new TextBlock
            {
                Text = $"{_lastImportComparisonUnavailable} 个音频无法完成内容比对。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12)
            };
            warning.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Warning.Foreground");
            DockPanel.SetDock(warning, Dock.Top);
            panel.Children.Add(warning);
        }
        DockPanel.SetDock(open, Dock.Bottom);
        panel.Children.Add(open);
        panel.Children.Add(list);
        var dialog = new Window { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, Title = "导入核对结果",
            Width = 970, Height = 530, MinWidth = 490, MinHeight = 330, Content = panel };
        dialog.SetResourceReference(BackgroundProperty, "Brush.Surface.App");
        Guid? selected = null;
        void Choose()
        {
            if (list.SelectedItem is not ImportComparisonRow row) return;
            selected = row.Match.ExistingRecordingId;
            dialog.DialogResult = true;
        }
        open.Click += (_, _) => Choose();
        list.MouseDoubleClick += (_, _) => Choose();
        list.SelectedIndex = _lastImportComparison.Count > 0 ? 0 : -1;
        if (dialog.ShowDialog() != true || selected is not { } id) return;
        if (ViewModel.Recordings.Any(recording => recording.Id == id && recording.Meeting is not null)) await OpenMeetingAsync(id);
        else await OpenTranscriptAsync(id);
    });

    private sealed record ImportComparisonRow(AudioImportMatch Match)
    {
        public string File => Match.FilePath;
        public string Existing => Match.ExistingName;
        public string Outcome => Match.Kind == AudioImportMatchKind.Identical ? "音频相同 · 已跳过"
            : $"疑似重叠约 {Math.Round(Match.SharedAudio?.TotalSeconds ?? 0)} 秒";
    }
}
