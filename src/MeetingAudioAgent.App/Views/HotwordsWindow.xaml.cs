using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using MeetingAudioAgent.Core.Asr;

namespace MeetingAudioAgent.App.Views;

public partial class HotwordsWindow : Window
{
    private readonly ObservableCollection<string> terms;
    public IReadOnlyList<string> Terms => terms;

    public HotwordsWindow(IEnumerable<string>? saved)
    {
        InitializeComponent();
        terms = new ObservableCollection<string>(AsrVocabulary.Clean(saved));
        TermList.ItemsSource = terms;
        Feedback.Text = $"共 {terms.Count} 条，最多 {AsrVocabulary.Limit} 条。";
    }

    private void Add_Click(object sender, RoutedEventArgs e) => SaveTerm(-1);
    private void Update_Click(object sender, RoutedEventArgs e)
    {
        if (TermList.SelectedIndex >= 0) SaveTerm(TermList.SelectedIndex);
        else Feedback.Text = "请先选择要更新的词条。";
    }

    private void SaveTerm(int index)
    {
        var otherTerms = terms.Where((_, position) => position != index);
        var result = AsrVocabulary.Import(TermInput.Text, otherTerms);
        if (result.Added is not [var term])
        {
            Feedback.Text = result.Failed.FirstOrDefault()?.Reason ?? result.Duplicates.FirstOrDefault()?.Reason ?? "请输入词条。";
            return;
        }
        if (index >= 0) terms[index] = term;
        else terms.Add(term);
        TermList.SelectedItem = term;
        Feedback.Text = $"共 {terms.Count} 条 · 保存词表后生效。";
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (TermList.SelectedItem is not string value) { Feedback.Text = "请先选择要删除的词条。"; return; }
        terms.Remove(value);
        TermInput.Clear();
        Feedback.Text = $"共 {terms.Count} 条 · 保存词表后生效。";
    }

    private void TermList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TermList.SelectedItem is string term) TermInput.Text = term;
    }

    private async void ImportFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "热词文件|*.txt;*.csv|TXT|*.txt|CSV|*.csv" };
        if (dialog.ShowDialog(this) != true) return;
        ImportFile.IsEnabled = SaveTerms.IsEnabled = false;
        try
        {
            await using var file = File.OpenRead(dialog.FileName);
            if (file.Length > 2 * 1024 * 1024) throw new InvalidDataException("词表文件应小于 2 MB。");
            using var reader = new StreamReader(file, new UTF8Encoding(false, true));
            var content = await reader.ReadToEndAsync();
            var result = AsrVocabulary.Import(content, terms, Path.GetExtension(dialog.FileName).Equals(".csv", StringComparison.OrdinalIgnoreCase));
            foreach (var term in result.Added) terms.Add(term);
            Feedback.Text = $"新增 {result.Added.Count} · 重复 {result.Duplicates.Count} · 失败 {result.Failed.Count}";
            Report.ItemsSource = result.Added.Select(term => "新增 · " + term)
                .Concat(result.Duplicates.Select(issue => Format("重复", issue)))
                .Concat(result.Failed.Select(issue => Format("失败", issue))).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException or InvalidDataException)
        {
            Report.ItemsSource = null;
            Feedback.Text = error is DecoderFallbackException ? "请将文件保存为 UTF-8 后再导入。" : error.Message;
        }
        finally { ImportFile.IsEnabled = SaveTerms.IsEnabled = true; }
    }

    private static string Format(string status, HotwordImportIssue issue) => $"{status} · 第 {issue.Line} 行 · {issue.Term} · {issue.Reason}";
    private void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
