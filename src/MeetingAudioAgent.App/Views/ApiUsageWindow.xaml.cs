using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.App.Views;

public partial class ApiUsageWindow : Window
{
    private readonly ApiUsageStore usage;
    private RequestRow[] requests = [];
    private bool loading;
    private readonly TimeZoneInfo timeZone = TimeZoneInfo.Local;
    private Func<ApiUsageRequest, bool>? historyScope;

    public ApiUsageWindow(ApiUsageStore usage, int filter = 0, string? pricingDirectory = null)
    {
        this.usage = usage;
        this.pricingDirectory = pricingDirectory;
        InitializeComponent();
        Closed += (_, _) =>
        {
            closed = true;
            calculation?.Cancel();
        };
        HistoryFilter.SelectedIndex = filter;
        Loaded += async (_, _) => await RefreshAsync();
    }

    private async void RefreshUsage_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    internal async Task RefreshAsync()
    {
        if (loading) return;
        loading = true;
        RefreshUsage.IsEnabled = false;
        try
        {
            var (summary, rows, byMeeting, byDay) = await Task.Run(() =>
            {
                var (report, history) = usage.GetSnapshot();
                return (report, history.Select(request => new RequestRow(request)).ToArray(),
                    ApiUsageGroup.ByRecording(history).Select(group => new GroupRow(group)).ToArray(),
                    ApiUsageGroup.ByDay(history, timeZone).Select(group => new GroupRow(group)).ToArray());
            });
            var totals = new List<UsageRow> { UsageRow.From(Label(null), summary.Speech) };
            totals.AddRange(Enum.GetValues<TextUsagePurpose>()
                .Where(purpose => purpose != TextUsagePurpose.Other || summary.Text.ContainsKey(purpose))
                .Select(purpose => UsageRow.From(Label(purpose), summary.Text.GetValueOrDefault(purpose))));
            UsageTable.ItemsSource = totals;
            requests = rows;
            MeetingGroups.Content = byMeeting;
            DayGroups.Content = byDay;
            FilterHistory();
            var note = "— 表示未知。用量分组仅累计已报合计。单价请填在“费用试算”，费用以账单为准。";
            if (summary.SummaryOnlyTextResponses > 0)
                note += $" 旧版 {summary.SummaryOnlyTextResponses} 次文字应答仅保存了汇总。";
            if (summary.TextWriteFailed)
                note += " 部分文本用量写入失败。";
            UiFeedback.Show(UsageNote, note, summary.TextWriteFailed ? StatusTone.Warning : StatusTone.Info);
            await RefreshPricingAsync(summary.SummaryOnlyTextResponses);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            UiFeedback.Show(UsageNote, "读取用量失败，可稍后刷新。", StatusTone.Warning);
        }
        finally { loading = false; RefreshUsage.IsEnabled = true; }
    }

    private void ViewGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: GroupRow row }) return;
        ViewHistory(row.Label, request => row.Group.Includes(request, timeZone));
    }

    private void ViewHistory(string label, Func<ApiUsageRequest, bool> scope)
    {
        historyScope = scope;
        ClearGroup.Visibility = Visibility.Visible;
        CurrentGroup.Text = "取消筛选 · " + label;
        HistoryFilter.SelectedIndex = 0;
        HistorySearch.Clear();
        FilterHistory();
        UsageTabs.SelectedIndex = 1;
    }

    private void ClearGroup_Click(object sender, RoutedEventArgs e)
    {
        historyScope = null;
        ClearGroup.Visibility = Visibility.Collapsed;
        FilterHistory();
    }

    private void HistoryFilter_Changed(object sender, SelectionChangedEventArgs e) => FilterHistory();
    private void HistorySearch_Changed(object sender, TextChangedEventArgs e) => FilterHistory();

    private void FilterHistory()
    {
        if (HistoryTable is null || HistoryCount is null) return;
        var term = HistorySearch.Text.Trim();
        var previouslySelected = (HistoryTable.SelectedItem as RequestRow)?.Request;
        var filtered = requests.Where(row => historyScope?.Invoke(row.Request) != false)
            .Where(row => HistoryFilter.SelectedIndex switch
        {
            1 => row.Request.Purpose is null,
            2 => row.Request.Purpose is not null,
            _ => true
        }).Where(row => term.Length == 0 || row.Request.Target.Contains(term, StringComparison.OrdinalIgnoreCase)
            || row.Label.Contains(term, StringComparison.OrdinalIgnoreCase) || row.Request.Model?.Contains(term, StringComparison.OrdinalIgnoreCase) == true).ToArray();
        HistoryTable.ItemsSource = filtered;
        HistoryTable.SelectedItem = filtered.FirstOrDefault(row => row.Request == previouslySelected);
        HistoryCount.Text = filtered.Length == 0 ? "暂无请求记录" : $"{filtered.Length:N0} 笔";
    }

    private void HistoryTable_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (RequestDetails is null) return;
        if (HistoryTable.SelectedItem is not RequestRow row)
        {
            RequestDetails.Visibility = Visibility.Collapsed;
            return;
        }
        var request = row.Request;
        var details = new List<string> { row.Label };
        if (request.Target is { Length: > 0 } target && target != "—") details.Add(target);
        if (StepLabel(request) is { } step) details.Add(step);
        if (request.Model is { Length: > 0 } model) details.Add(model);
        if (request.HttpStatus is { } status) details.Add($"HTTP {status}");
        RequestInfo.Text = string.Join(" · ", details);
        var tokens = new List<string> { $"输入 {Format(request.InputTokens)}", $"输出 {Format(request.OutputTokens)}", $"合计 {Format(request.TotalTokens)}" };
        if (request.CachedTokens is { } cached)
        {
            var share = request.InputTokens is { } input && input > 0 && cached <= input ? $"（{(double)cached / input:P1}）" : "";
            tokens.Add($"缓存命中 {Format(cached)}{share}");
        }
        if (request.ReasoningTokens is { } reasoning) tokens.Add($"推理 {Format(reasoning)}");
        RequestTokens.Text = string.Join(" · ", tokens);
        ShowRequestPrice();
        RequestDetails.Visibility = Visibility.Visible;
    }

    private static string Label(TextUsagePurpose? purpose) => purpose switch
    {
        null => "语音转写", TextUsagePurpose.MeetingExtract => "分块提取", TextUsagePurpose.MeetingMerge => "合并事实",
        TextUsagePurpose.MeetingBody => "生成纪要", TextUsagePurpose.MeetingWhole => "整场纪要",
        TextUsagePurpose.DayDigest => "当日重点", TextUsagePurpose.ConnectionTest => "连接测试",
        TextUsagePurpose.MeetingQuestion => "问会议", _ => "其他文本"
    };

    private static string Format(long? count) => count?.ToString("N0", CultureInfo.CurrentCulture) ?? "—";

    private static string? StepLabel(ApiUsageRequest request)
    {
        if (request.Purpose is null) return request.Step;
        if (request.Purpose == TextUsagePurpose.MeetingWhole) return null;
        if (request.Step is not { } key) return null;
        var parts = key.Split('-');
        if (!int.TryParse(parts[^1], out var number)) return null;
        if (key.Contains("-merge-", StringComparison.Ordinal) || key.StartsWith("merge-", StringComparison.Ordinal))
            return parts.Length >= 3 && int.TryParse(parts[^2], out var level) ? $"第 {level} 层 · 第 {number} 组" : $"第 {number} 组";
        return $"第 {number} 块";
    }

    private sealed record UsageRow(string Label, string Input, string Output, string Total, string Responses)
    {
        public static UsageRow From(string label, ApiUsageSummary? summary) =>
            new(label, Format(summary?.InputTokens), Format(summary?.OutputTokens), Format(summary?.TotalTokens),
                $"{Format(summary?.ReportedResponses ?? 0)} / {Format(summary?.Responses ?? 0)}");
    }

    private sealed record GroupRow(ApiUsageGroup Group)
    {
        public string Label => Group.RequestDay is { } day ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : $"{Group.RecordingName} · {Group.LastRequestUtc.ToLocalTime():MM-dd HH:mm} · {Group.RecordingId!.Value.ToString("N")[..6]}";
        public string Speech => Format(Group.SpeechTokens);
        public string Text => Format(Group.TextTokens);
        public string Total => Format(Group.TotalTokens);
        public string Coverage => $"{Group.ReportedTotals:N0} / {Group.Requests:N0}";
    }

    private sealed record RequestRow(ApiUsageRequest Request)
    {
        public string Label => ApiUsageWindow.Label(Request.Purpose);
        public string Started => Request.StartedUtc.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
        public string Model => string.IsNullOrWhiteSpace(Request.Model) ? "—" : Request.Model;
        public string Input => Format(Request.InputTokens);
        public string Output => Format(Request.OutputTokens);
        public string Cached => Format(Request.CachedTokens);
        public string Total => Format(Request.TotalTokens);
        public string Elapsed => Request.Elapsed is not { } time ? "—" : time.TotalMinutes < 1
            ? $"{time.TotalSeconds:0.0} 秒" : $"{(int)time.TotalMinutes} 分 {time.Seconds} 秒";
        public string Outcome => Request.Outcome switch
        {
            ApiRequestOutcome.Response => "已应答", ApiRequestOutcome.Rejected => "失败",
            ApiRequestOutcome.Uncertain => "待核对", _ => "进行中"
        };
    }
}
