using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Tests;

public sealed class ApiUsagePricingTests
{
    private static readonly ApiUsageRequest Example = new(new DateTimeOffset(2026, 1, 2, 15, 59, 0, TimeSpan.Zero),
        TimeSpan.FromSeconds(1), TextUsagePurpose.MeetingWhole, "same.wav", "Exact-v1", null, null, 200,
        ApiRequestOutcome.Response, 1_000_000, 500_000, 1_500_000, 250_000, 200_000) { RecordingId = Guid.NewGuid() };

    private static readonly UsageModel Text = UsageModel.From(Example);
    private static readonly UsageModel Speech = new(true, Example.Model);
    private static Dictionary<UsageModel, UsageRate> Rates() => new()
    {
        [Text] = new(4, 10, 2),
        [Speech] = new(1, 2, null)
    };

    [Fact]
    public void Exact_prices_separate_modalities_and_do_not_bill_cache_or_reasoning_twice()
    {
        var rates = Rates();
        Assert.Equal(new UsageCost(3.5m, 5), ApiUsagePricing.Estimate(Example, rates));
        Assert.Equal(new UsageCost(1, 1), ApiUsagePricing.Estimate(Example with { Purpose = null }, rates));
        Assert.Equal(new UsageCost(3.5m, 5),
            ApiUsagePricing.Estimate(Example with { Outcome = ApiRequestOutcome.Rejected, HttpStatus = 429, TotalTokens = null }, rates));
        foreach (var name in new[] { "exact-v1", "Exact", "Exact-v2", "Exact-v1 " })
            Assert.Equal(CostOmission.NoRate, ApiUsagePricing.Estimate(Example with { Model = name }, rates).Omission);
        rates.Remove(Speech);
        Assert.Null(ApiUsagePricing.Estimate(Example with { Purpose = null }, rates).Amount);
    }

    [Fact]
    public void Unreported_cache_requires_a_flat_rate_and_actual_zero_is_distinct_from_unknown()
    {
        var rates = Rates();
        var missing = Example with { CachedTokens = null };
        Assert.Equal(CostOmission.MissingCache, ApiUsagePricing.Estimate(missing, rates).Omission);
        Assert.Equal(9, ApiUsagePricing.Estimate(missing with { CachedTokens = 0 }, rates).Amount);
        rates[Text] = new(4, 10, 4);
        Assert.Equal(9, ApiUsagePricing.Estimate(missing, rates).Amount);
        rates[Text] = new(4, 10, null);
        Assert.Equal(9, ApiUsagePricing.Estimate(missing, rates).Amount);
        rates[Text] = new(0, 0, null);
        Assert.Equal(0, ApiUsagePricing.Estimate(missing, rates).Amount);
        rates[Text] = new(-1, 0, null);
        Assert.Null(ApiUsagePricing.Estimate(missing, rates).Amount);
    }

    [Fact]
    public void Incomplete_unknown_or_contradictory_rows_are_not_free()
    {
        var rates = Rates();
        var invalid = new[]
        {
            Example with { InputTokens = null }, Example with { OutputTokens = null }, Example with { InputTokens = -1 },
            Example with { OutputTokens = -1 }, Example with { TotalTokens = 1 }, Example with { CachedTokens = -1 },
            Example with { CachedTokens = 1_000_001 }, Example with { ReasoningTokens = 500_001 },
            Example with { ReasoningTokens = -1 }, Example with { Outcome = ApiRequestOutcome.Uncertain },
            Example with { Outcome = ApiRequestOutcome.InProgress }, Example with { Model = null },
            Example with { Model = "未记录" }, Example with { Model = "未登录型号" }
        };
        Assert.All(invalid, request => Assert.Null(ApiUsagePricing.Estimate(request, rates).Amount));
        var totals = ApiUsagePricing.Calculate(invalid, rates, TimeZoneInfo.Utc, 0).Total;
        Assert.Equal(invalid.Length, totals.Requests);
        Assert.Null(totals.Amount);
        Assert.Equal(0, totals.Priced);
        Assert.Equal(2, totals.Omissions[CostOmission.NoTokens]);
        Assert.Equal(2, totals.Omissions[CostOmission.NotFinal]);
        Assert.Equal(2, totals.Omissions[CostOmission.NoModel]);
        Assert.Equal(1, totals.Omissions[CostOmission.NoRate]);
        Assert.Equal(7, totals.Omissions[CostOmission.InvalidUsage]);
    }

    [Fact]
    public void Local_day_recording_id_and_model_views_reconcile_with_unlinked_and_legacy_counts()
    {
        var other = Guid.NewGuid();
        var zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(8), "test", "test");
        var rows = new[]
        {
            Example, Example with { Purpose = null, StartedUtc = Example.StartedUtc.AddMinutes(1) },
            Example with { RecordingId = other, InputTokens = null },
            Example with { RecordingId = null, Purpose = TextUsagePurpose.ConnectionTest },
            Example with { RecordingId = Guid.Empty, Purpose = TextUsagePurpose.DayDigest, Model = null }
        };
        var report = ApiUsagePricing.Calculate(rows, Rates(), zone, 3);
        Assert.Equal(8, report.Total.Requests);
        Assert.Equal(3, report.Total.Priced);
        Assert.Equal(19, report.Total.Amount);
        Assert.Equal(3, report.Legacy.Requests);
        Assert.Null(report.Legacy.Amount);
        Assert.Equal(2, report.Unlinked.Requests);
        Assert.Equal(8.5m, report.Unlinked.Amount);
        Assert.Equal(2, report.Meetings.Count);
        Assert.Equal(10.5m, report.Meetings[Example.RecordingId!.Value].Amount);
        Assert.Null(report.Meetings[other].Amount);
        Assert.Equal(2, report.Days.Count);
        Assert.Equal(17, report.Days[new(2026, 1, 2)].Amount);
        Assert.Equal(2, report.Days[new(2026, 1, 3)].Amount);
        Assert.Equal(17, report.Models[Text].Amount);
        Assert.Equal(2, report.Models[Speech].Amount);
        Assert.Null(report.Models[new(false, null)].Amount);
        Assert.Equal(report.Total.Requests, report.Models.Values.Sum(g => g.Requests) + report.Legacy.Requests);
        Assert.Equal(report.Total.Requests, report.Days.Values.Sum(g => g.Requests) + report.Legacy.Requests);
        Assert.Equal(report.Total.Requests, report.Meetings.Values.Sum(g => g.Requests) + report.Unlinked.Requests + report.Legacy.Requests);
    }

    [Fact]
    public void Tiny_charges_survive_aggregation_and_unrepresentable_amounts_are_skipped()
    {
        var rates = Rates();
        rates[Text] = new(0.000000000001m, 0, null);
        var tiny = Example with { InputTokens = 1, TotalTokens = null, CachedTokens = 0 };
        Assert.Equal(0.000000000000000003m, ApiUsagePricing.Calculate([tiny, tiny, tiny], rates, TimeZoneInfo.Utc, 0).Total.Amount);
        rates[Text] = new(decimal.MaxValue, decimal.MaxValue, null);
        Assert.Equal(CostOmission.OutOfRange, ApiUsagePricing.Estimate(Example, rates).Omission);
        Assert.Throws<OperationCanceledException>(() => ApiUsagePricing.Calculate([tiny], rates, TimeZoneInfo.Utc, 0, new(true)));
    }

    [Theory]
    [InlineData("", "1", "")]
    [InlineData("1", "", "")]
    [InlineData("1", "-1", "0")]
    [InlineData("1", "1", "NaN")]
    [InlineData("1", "1", "1e2")]
    [InlineData("1.1.1", "1", "")]
    [InlineData("1", "1", "0.0000000000009")]
    [InlineData("1234567890123456789012345678.123", "1", "")]
    public void Incomplete_or_invalid_edits_are_not_prices(string input, string output, string cached)
    {
        Assert.False(UsageRate.TryRead(input, output, cached, out _));
        Assert.True(UsageRate.TryRead(" 1.25 ", "0", " ", out var price));
        Assert.Equal(new UsageRate(1.25m, 0, null), price);
        Assert.True(UsageRate.TryRead("0010.0200", ".5", "0.000", out var precise));
        Assert.Equal(new UsageRate(10.02m, 0.5m, 0m), precise);
    }

    [Fact]
    public void Price_book_is_opt_in_separate_and_does_not_overwrite_another_window()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "prices");
            var book = new ApiUsagePriceBook(path);
            var stale = new ApiUsagePriceBook(path);
            Assert.Empty(book.Rates);
            Assert.False(Directory.Exists(path));
            var rates = Rates();
            book.Save(rates);
            var json = File.ReadAllText(Assert.Single(Directory.GetFiles(path)));
            Assert.DoesNotContain(Example.Target, json);
            Assert.DoesNotContain(Example.RecordingId.ToString()!, json);
            var reloaded = new ApiUsagePriceBook(path);
            Assert.Equal(rates[Speech], reloaded.Rates[Speech]);
            Assert.Equal(rates[Text], reloaded.Rates[Text]);
            rates.Clear();
            Assert.Equal(2, book.Rates.Count);
            Assert.Throws<IOException>(() => stale.Save(rates));
            Assert.Equal(2, new ApiUsagePriceBook(path).Rates.Count);
            book.Save(rates);
            Assert.Empty(new ApiUsagePriceBook(path).Rates);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("""{"Version":1,"Rates":[],"Rates":[]}""")]
    [InlineData("""{"Version":1,"Rates":[{"Speech":true,"Model":"a","Input":2,"Output":1,"Cachedd":0}]}""")]
    public void Ambiguous_or_misspelled_price_fields_cannot_change_the_estimate(string json) =>
        AssertPreserved<System.Text.Json.JsonException>(json);

    [Theory]
    [InlineData("""{"Version":2,"Rates":[]}""")]
    [InlineData("""{"Version":1,"Rates":[{}]}""")]
    [InlineData("""{"Version":1,"Rates":[{"Speech":true,"Model":"a","Input":2,"Output":-1}]}""")]
    [InlineData("""{"Version":1,"Rates":[{"Speech":true,"Model":"a","Input":2,"Output":1},{"Speech":true,"Model":"a","Input":3,"Output":1}]}""")]
    public void Invalid_price_file_is_preserved(string json) => AssertPreserved<InvalidDataException>(json);

    private static void AssertPreserved<T>(string json) where T : Exception
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "api-usage-prices.json");
            File.WriteAllText(path, json);
            Assert.Throws<T>(() => new ApiUsagePriceBook(folder.FullName));
            Assert.Equal(json, File.ReadAllText(path));
        }
        finally { folder.Delete(true); }
    }
}
