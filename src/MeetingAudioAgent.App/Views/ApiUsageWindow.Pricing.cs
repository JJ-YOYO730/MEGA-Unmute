using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.App.Views;

public partial class ApiUsageWindow
{
    private readonly string? pricingDirectory;
    private readonly Dictionary<UsageModel, PriceRow> modelRows = [];
    private ApiUsagePriceBook? priceBook;
    private bool pricesLoaded, savingPrices, rebindPrices, closed;
    private string priceStatus = "仅在本窗口试算，关闭后清除。";
    private int summaryOnly;
    private CancellationTokenSource? calculation;
    private ApiUsagePricing? pricing;
    private IReadOnlyDictionary<UsageModel, UsageRate> appliedRates = new Dictionary<UsageModel, UsageRate>();

    private async Task RefreshPricingAsync(int legacyRequests)
    {
        summaryOnly = legacyRequests;
        if (!pricesLoaded && !string.IsNullOrWhiteSpace(pricingDirectory))
        {
            try
            {
                priceBook = await Task.Run(() => new ApiUsagePriceBook(pricingDirectory));
                foreach (var (model, rate) in priceBook.Rates)
                    modelRows[model] = ModelRow(model, rate);
                priceStatus = priceBook.Rates.Count > 0 ? "已载入本机单价。" : "默认仅在本窗口试算，点“记住单价”可在本机保存。";
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException)
            {
                priceStatus = "本机单价文件无法读取，当前仅试算，原文件已保留。";
            }
        }
        pricesLoaded = true;
        await CalculateAsync(refresh: true);
    }

    private PriceRow ModelRow(UsageModel model, UsageRate? rate) => new(
        (model.Speech ? "语音 · " : "文字 · ") + (model.Name ?? "模型未知"),
        row => UsageModel.From(row) == model, model.Name == null ? null : PriceEdited, rate);

    private async void PriceEdited()
    {
        if (priceBook != null) priceStatus = "单价更改仅在本窗口生效。清空该行三项再保存可移除此模型单价。";
        await CalculateAsync(refresh: false);
    }

    private async Task CalculateAsync(bool refresh)
    {
        if (closed) return;
        rebindPrices |= refresh;
        calculation?.Cancel();
        using var source = new CancellationTokenSource();
        calculation = source;
        var token = source.Token;
        RememberPrices.IsEnabled = false;
        PriceTotal.Text = "正在试算…";
        ShowRequestPrice();
        try
        {
            // Retain the same editable rows and keyboard focus while their totals change.
            if (!refresh) await Task.Delay(200, token);
            var rates = new Dictionary<UsageModel, UsageRate>();
            var invalid = false;
            foreach (var (model, row) in modelRows)
            {
                if (row.Empty) continue;
                if (row.TryRead(out var rate)) rates[model] = rate;
                else invalid = true;
            }
            var snapshot = requests;
            var legacy = summaryOnly;
            var result = await Task.Run(() => ApiUsagePricing.Calculate(snapshot.Select(r => r.Request),
                rates, timeZone, legacy, token), token);
            token.ThrowIfCancellationRequested();
            appliedRates = rates;
            pricing = result;
            foreach (var model in result.Models.Keys)
                if (!modelRows.ContainsKey(model)) modelRows[model] = ModelRow(model, null);
            foreach (var (model, row) in modelRows)
                row.Update(result.Models.GetValueOrDefault(model), !row.Empty && !rates.ContainsKey(model));

            var total = result.Total;
            var heading = total.Priced == total.Requests ? "估算合计" : "已估部分";
            var amount = total.Amount is { } sum ? $"{heading} {Money(sum)} 元" : "尚无可估金额";
            PriceTotal.Text = total.Requests == 0 ? "暂无请求" :
                $"{amount}  ·  可估 {total.Priced:N0} / {total.Requests:N0} 笔（{(double)total.Priced / total.Requests:P1}）";
            PriceTotal.ToolTip = Reason(total);
            if (rebindPrices || PriceMode.SelectedIndex != 0) BindPriceRows();
            rebindPrices = false;
            PriceSaveState.Text = invalid ? "请填写非负的输入价和输出价，缓存价可选，最多 12 位小数。无效行暂不计入。" : priceStatus;
            RememberPrices.IsEnabled = !invalid && !savingPrices && priceBook != null &&
                (priceBook.Rates.Count != rates.Count || rates.Any(p => !priceBook.Rates.TryGetValue(p.Key, out var old) || old != p.Value));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (calculation == source)
            {
                calculation = null;
                ShowRequestPrice();
            }
        }
    }

    private async void RememberPrices_Click(object sender, RoutedEventArgs e)
    {
        if (priceBook == null || !RememberPrices.IsEnabled || calculation != null || savingPrices) return;
        savingPrices = true;
        RememberPrices.IsEnabled = PriceTable.IsEnabled = false;
        var rates = appliedRates;
        try
        {
            await Task.Run(() => priceBook.Save(rates));
            priceStatus = rates.Count > 0 ? $"已在本机记住 {rates.Count:N0} 个模型的单价。清空该行三项再保存可移除。" : "已清空本机单价。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            priceStatus = "本机单价保存失败，当前仅试算。请检查文件权限或是否已在别处修改，再重新打开窗口。";
            priceBook = null;
        }
        finally
        {
            PriceSaveState.Text = priceStatus;
            savingPrices = false;
            PriceTable.IsEnabled = true;
        }
    }

    private void PriceMode_Changed(object sender, SelectionChangedEventArgs e) => BindPriceRows();

    private void BindPriceRows()
    {
        if (pricing == null) return;
        var models = PriceMode.SelectedIndex == 0;
        InputRate.Visibility = OutputRate.Visibility = CacheRate.Visibility = models ? Visibility.Visible : Visibility.Collapsed;
        PriceInput.Visibility = PriceOutput.Visibility = models ? Visibility.Collapsed : Visibility.Visible;
        var rows = new List<PriceRow>();
        if (models)
        {
            PriceLabel.Header = "类型 · 模型";
            PriceHint.Text = "单价单位为元 / 百万 Token。输入价和输出价填齐后自动试算，免费填 0。缓存价留空按输入价计。";
            rows.AddRange(modelRows.OrderByDescending(p => p.Key.Speech).ThenBy(p => p.Key.Name, StringComparer.Ordinal)
                .Where(p => pricing.Models.ContainsKey(p.Key) || !p.Value.Empty).Select(p => p.Value));
        }
        else if (PriceMode.SelectedIndex == 1)
        {
            PriceLabel.Header = "会议 · 最近请求 · 编号";
            PriceHint.Text = "按录音编号分别统计，同名录音不合并。未关联会议的请求单列。切回“按模型”可修改单价。";
            foreach (var (id, group) in pricing.Meetings.OrderByDescending(p => p.Value.LastRequest))
                rows.Add(Group($"{group.Target} · {group.LastRequest.ToLocalTime():MM-dd HH:mm} · {id.ToString("N")[..6]}",
                    group, r => r.RecordingId == id));
            if (pricing.Unlinked.Requests > 0)
                rows.Add(Group("未关联会议", pricing.Unlinked, r => r.RecordingId is null || r.RecordingId == Guid.Empty));
        }
        else
        {
            PriceLabel.Header = "请求日期";
            PriceHint.Text = "按本机时区的请求发起日期统计。切回“按模型”可修改单价。";
            foreach (var (day, group) in pricing.Days.OrderByDescending(p => p.Key))
                rows.Add(Group(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), group,
                    r => ApiUsagePricing.LocalDay(r, timeZone) == day));
        }
        if (pricing.Legacy.Requests > 0) rows.Add(Group("旧版文字汇总", pricing.Legacy, null));
        PriceTable.ItemsSource = rows;

        static PriceRow Group(string label, UsageCostGroup group, Func<ApiUsageRequest, bool>? includes)
        {
            var row = new PriceRow(label, includes, null, null);
            row.Update(group, false);
            return row;
        }
    }

    private void ViewPrice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PriceRow { Includes: { } includes } row })
            ViewHistory(row.Label, includes);
    }

    private void ShowRequestPrice()
    {
        if (HistoryTable.SelectedItem is not RequestRow row) return;
        if (calculation != null) { RequestEstimate.Text = "正在试算…"; return; }
        var cost = ApiUsagePricing.Estimate(row.Request, appliedRates);
        RequestEstimate.Text = cost.Omission is { } reason ? $"未估金额 · {Reason(reason)}" :
            $"试算 {Money(cost.Amount)} 元 · 输入含缓存 {Money(cost.Input)} 元 · 输出 {Money(cost.Output)} 元";
    }

    private static string Money(decimal? amount) =>
        amount?.ToString("0.00################", CultureInfo.CurrentCulture) ?? "—";

    private static string Reason(CostOmission reason) => reason switch
    {
        CostOmission.NoModel => "模型未知",
        CostOmission.NoRate => "未填单价",
        CostOmission.NoTokens => "缺输入或输出量",
        CostOmission.MissingCache => "缺缓存命中量",
        CostOmission.InvalidUsage => "用量不一致",
        CostOmission.NotFinal => "进行中或待核对",
        CostOmission.OutOfRange => "金额超出范围",
        CostOmission.SummaryOnly => "仅有汇总",
        _ => "无法估算"
    };

    private static string Reason(UsageCostGroup group) => group.Omissions.Count == 0 ? "—" :
        string.Join(Environment.NewLine, group.Omissions.Select(p => $"{Reason(p.Key)} {p.Value:N0}"));

    private sealed record PriceResult(string Input, string Output, string Amount, string Coverage, string Reason, bool HasDetails);

    private sealed class PriceRow(string label, Func<ApiUsageRequest, bool>? includes, Action? edited, UsageRate? rate)
        : INotifyPropertyChanged
    {
        public string Label => label;
        public Func<ApiUsageRequest, bool>? Includes => includes;
        public bool Editable => edited != null;
        public event PropertyChangedEventHandler? PropertyChanged;
        private static string Value(decimal? amount) => amount?.ToString("0.############", CultureInfo.CurrentCulture) ?? "";
        private string input = Value(rate?.Input), output = Value(rate?.Output), cached = Value(rate?.Cached);
        public string Input { get => input; set { input = value; edited?.Invoke(); } }
        public string Output { get => output; set { output = value; edited?.Invoke(); } }
        public string Cached { get => cached; set { cached = value; edited?.Invoke(); } }
        public bool Empty => string.IsNullOrWhiteSpace(Input) && string.IsNullOrWhiteSpace(Output) && string.IsNullOrWhiteSpace(Cached);
        public bool TryRead(out UsageRate parsed) => UsageRate.TryRead(Input, Output, Cached, out parsed);

        public PriceResult Result { get; private set; } = new("—", "—", "—", "—", "—", false);
        public void Update(UsageCostGroup? group, bool invalid)
        {
            var priced = group?.Priced > 0 ? group : null;
            Result = new(Money(priced?.Input), Money(priced?.Output),
                Money(group?.Amount), $"{group?.Priced ?? 0:N0} / {group?.Requests ?? 0:N0}",
                invalid ? "请核对单价" : group == null ? "暂无请求" : Reason(group),
                includes != null && group?.Requests > 0);
            PropertyChanged?.Invoke(this, new(nameof(Result)));
        }
    }
}
