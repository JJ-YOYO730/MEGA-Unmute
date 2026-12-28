using System.Globalization;

namespace MeetingAudioAgent.Core.TextProcessing;

// Speech and text may use the same model ID with different tariffs. Do not normalize case,
// truncate a version suffix, or infer a model from the user's current settings.
internal readonly record struct UsageModel(bool Speech, string? Name)
{
    public static UsageModel From(ApiUsageRequest request) =>
        new(request.Purpose is null, Known(request.Model) ? request.Model : null);

    public static bool Known(string? value)
    {
        if (value == null) return false;
        var label = value.Trim();
        if (label is "" or "—" or "-" or "未知" or "未记录" or "模型未知" or "未知模型" ||
            label.Equals("unknown", StringComparison.OrdinalIgnoreCase) || label.Equals("N/A", StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (var ch in value)
            if (char.IsControl(ch)) return false;
        return true;
    }
}

internal readonly record struct UsageRate(decimal Input, decimal Output, decimal? Cached)
{
    public bool Valid => ValidRate(Input) && ValidRate(Output) && (Cached == null || ValidRate(Cached.Value));

    // Preserve small nonzero rates when converting to a per-token price.
    private static bool ValidRate(decimal value) => value >= 0 && decimal.Round(value, 12) == value;

    public static bool TryRead(string input, string output, string cached, out UsageRate rate)
    {
        rate = default;
        if (!TryPrice(input, out var i) || !TryPrice(output, out var o)) return false;
        decimal? c = null;
        if (!string.IsNullOrWhiteSpace(cached))
        {
            if (!TryPrice(cached, out var hit)) return false;
            c = hit;
        }
        rate = new(i, o, c);
        return true;
    }

    private static bool TryPrice(string text, out decimal result)
    {
        result = 0;
        var value = text.Trim();
        var separator = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
        if (separator != ".") value = value.Replace(separator, ".", StringComparison.Ordinal);
        var dot = value.IndexOf('.');
        if (dot >= 0 && value.Length - dot > 13 ||
            !decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out result))
            return false;
        // Decimal.TryParse can silently round an over-precise large price.
        var entered = value.TrimStart('0');
        if (dot >= 0) entered = entered.TrimEnd('0').TrimEnd('.');
        return result.ToString("0.############", CultureInfo.InvariantCulture).TrimStart('0') == entered;
    }
}

internal enum CostOmission { NoModel, NoRate, NoTokens, MissingCache, InvalidUsage, NotFinal, OutOfRange, SummaryOnly }

internal readonly record struct UsageCost(decimal Input, decimal Output, CostOmission? Omission = null)
{
    public decimal? Amount => Omission.HasValue ? null : Input + Output;
    internal static UsageCost Skip(CostOmission reason) => new(0, 0, reason);
}

internal sealed class UsageCostGroup
{
    private readonly Dictionary<CostOmission, long> omissions = [];
    public IReadOnlyDictionary<CostOmission, long> Omissions => omissions;
    public long Requests { get; private set; }
    public long Priced { get; private set; }
    public decimal Input { get; private set; }
    public decimal Output { get; private set; }
    public decimal? Amount => Priced == 0 ? null : Input + Output;
    public DateTimeOffset LastRequest { get; private set; }
    public string? Target { get; private set; }

    internal void Add(ApiUsageRequest request, UsageCost cost)
    {
        if (request.StartedUtc >= LastRequest)
        {
            LastRequest = request.StartedUtc;
            Target = request.Target;
        }
        if (cost.Omission is { } reason) Skip(reason, 1);
        else
        {
            Requests++;
            Priced++;
            Input += cost.Input;
            Output += cost.Output;
        }
    }

    internal void Skip(CostOmission reason, long count)
    {
        Requests += count;
        omissions[reason] = omissions.GetValueOrDefault(reason) + count;
    }
}

/// <summary>Read-only estimates for one request snapshot. Never fill missing quantities from a
/// different row or treat an unpriced request as a zero-charge request.</summary>
internal sealed record ApiUsagePricing(UsageCostGroup Total, IReadOnlyDictionary<UsageModel, UsageCostGroup> Models,
    IReadOnlyDictionary<DateOnly, UsageCostGroup> Days, IReadOnlyDictionary<Guid, UsageCostGroup> Meetings,
    UsageCostGroup Unlinked, UsageCostGroup Legacy)
{
    public static UsageCost Estimate(ApiUsageRequest request, IReadOnlyDictionary<UsageModel, UsageRate> rates) =>
        Estimate(request, UsageModel.From(request), rates);

    private static UsageCost Estimate(ApiUsageRequest request, UsageModel key, IReadOnlyDictionary<UsageModel, UsageRate> rates)
    {
        if (key.Name == null) return UsageCost.Skip(CostOmission.NoModel);
        if (request.Outcome is not (ApiRequestOutcome.Response or ApiRequestOutcome.Rejected))
            return UsageCost.Skip(CostOmission.NotFinal);
        if (request.InputTokens is not long input || request.OutputTokens is not long output)
            return UsageCost.Skip(CostOmission.NoTokens);
        if (input < 0 || output < 0 || request.CachedTokens is < 0 || request.CachedTokens > input ||
            request.ReasoningTokens is < 0 || request.ReasoningTokens > output ||
            request.TotalTokens is long reported && reported != (decimal)input + output)
            return UsageCost.Skip(CostOmission.InvalidUsage);
        if (!rates.TryGetValue(key, out var rate) || !rate.Valid) return UsageCost.Skip(CostOmission.NoRate);
        if (rate.Cached is { } special && special != rate.Input && request.CachedTokens == null)
            return UsageCost.Skip(CostOmission.MissingCache);

        // A cache hit is a subset of input. Reasoning is already part of output.
        // Divide the price first to keep the intermediate value small. Never round individual calls.
        var hits = request.CachedTokens ?? 0;
        try
        {
            var inputCost = (input - hits) * (rate.Input / 1_000_000m) +
                hits * ((rate.Cached ?? rate.Input) / 1_000_000m);
            var outputCost = output * (rate.Output / 1_000_000m);
            _ = inputCost + outputCost;
            return new(inputCost, outputCost);
        }
        catch (OverflowException) { return UsageCost.Skip(CostOmission.OutOfRange); }
    }

    public static ApiUsagePricing Calculate(IEnumerable<ApiUsageRequest> history, IReadOnlyDictionary<UsageModel, UsageRate> rates,
        TimeZoneInfo zone, int summaryOnly, CancellationToken ct = default)
    {
        var models = new Dictionary<UsageModel, UsageCostGroup>();
        var days = new Dictionary<DateOnly, UsageCostGroup>();
        var meetings = new Dictionary<Guid, UsageCostGroup>();
        var result = new ApiUsagePricing(new(), models, days, meetings, new(), new());
        foreach (var row in history)
        {
            ct.ThrowIfCancellationRequested();
            var model = UsageModel.From(row);
            var cost = Estimate(row, model, rates);
            if (cost.Amount is { } amount && amount > decimal.MaxValue - (result.Total.Amount ?? 0m))
                cost = UsageCost.Skip(CostOmission.OutOfRange);
            result.Total.Add(row, cost);
            Bucket(models, model).Add(row, cost);
            Bucket(days, LocalDay(row, zone)).Add(row, cost);
            (row.RecordingId is { } id && id != Guid.Empty ? Bucket(meetings, id) : result.Unlinked).Add(row, cost);
        }
        if (summaryOnly > 0)
        {
            result.Legacy.Skip(CostOmission.SummaryOnly, summaryOnly);
            result.Total.Skip(CostOmission.SummaryOnly, summaryOnly);
        }
        return result;

        static UsageCostGroup Bucket<T>(Dictionary<T, UsageCostGroup> values, T key) where T : notnull =>
            values.TryGetValue(key, out var existing) ? existing : values[key] = new();
    }

    public static DateOnly LocalDay(ApiUsageRequest row, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(row.StartedUtc, zone).DateTime);
}
