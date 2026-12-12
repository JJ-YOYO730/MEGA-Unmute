using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MeetingAudioAgent.Core.Net;

/// <summary>Only definite account/plan exhaustion is terminal. Short request and token limits still back off.</summary>
internal static partial class ServiceQuota
{
    internal static bool IsQuotaNotice(string? error) =>
        !string.IsNullOrWhiteSpace(error) && (error.Contains("额度已用尽", StringComparison.Ordinal) ||
            error.Contains("额度耗尽", StringComparison.Ordinal) || error.Contains("额度不足", StringComparison.Ordinal) ||
            error.Contains("usage_limit_reached", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("429", StringComparison.Ordinal) && MessageSaysExhausted(error));

    internal static bool IsExhausted(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        var body = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object ? error : root;
        string Text(string field) => body.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
        // Some gateways expose a generic code plus a more specific type, or vice versa.
        return ExhaustedCode(Text("code")) || ExhaustedCode(Text("type")) || MessageSaysExhausted(Text("message"));
    }

    private static bool ExhaustedCode(string code) =>
        code.Contains("QuotaExceeded", StringComparison.OrdinalIgnoreCase) ||
        code.Contains("TpdRateLimit", StringComparison.OrdinalIgnoreCase) ||
        code.ToLowerInvariant() is "setlimitexceeded" or "insufficient_quota" or "usage_limit_reached"
            or "quota_exceeded" or "budgetlimitexceeded" or "servicequotaexhausted" or "throttling.allocationquota"
            or "billing_hard_limit_reached";

    private static bool MessageSaysExhausted(string text)
    {
        var message = text.ToLowerInvariant();
        if (message.Contains("per minute") || message.Contains("per second") || message.Contains("每分钟") || message.Contains("每秒")
            || message.Contains("not exhaust") || message.Contains("not exceed") || message.Contains("not reached")
            || message.Contains("未耗尽") || message.Contains("未用尽") || message.Contains("未达上限")) return false;
        return (message.Contains("weekly") || message.Contains("monthly") || message.Contains("daily") || message.Contains("billing"))
               && (message.Contains("quota") || message.Contains("usage limit") || message.Contains("usage cap"))
               && (message.Contains("exceed") || message.Contains("exhaust") || message.Contains("reached"))
            || (message.Contains("周额度") || message.Contains("月额度") || message.Contains("日额度") || message.Contains("账户余额")
                || message.Contains("周用量") || message.Contains("月用量") || message.Contains("日用量"))
               && (message.Contains("耗尽") || message.Contains("用尽") || message.Contains("用完") || message.Contains("不足")
                   || message.Contains("达上限") || message.Contains("达到上限") || message.Contains("超出"));
    }

    // Gateways often include no machine-readable reset field. Only interpret a provider
    // timestamp with an explicit offset, or the localised hint we formatted ourselves.
    [GeneratedRegex(@"(?:\bresets?\s+at\b|重置时间|预计)\s*[:：]?\s*(?<at>\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}(?::\d{2})?)\s*(?<zone>Z|[+-]\d{2}:?\d{2})(?:[^\d]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ResetStamp();

    internal static DateTimeOffset? MessageResetAt(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var match = ResetStamp().Match(message);
        if (!match.Success) return null;
        var zone = match.Groups["zone"].Value.ToUpperInvariant();
        if (zone == "Z") zone = "+00:00";
        if (zone.Length == 5) zone = zone.Insert(3, ":");
        var at = match.Groups["at"].Value.Replace('T', ' ').Replace('t', ' ');
        return DateTimeOffset.TryParseExact(at + zone, ["yyyy-MM-dd HH:mm:sszzz", "yyyy-MM-dd HH:mmzzz"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
    }

    internal static string ResetHint(string json, System.Net.Http.Headers.RetryConditionHeaderValue? retry)
    {
        DateTimeOffset? reset = retry?.Date;
        if (retry?.Delta is { } delta && delta > TimeSpan.Zero && delta < TimeSpan.FromDays(366))
            reset = DateTimeOffset.UtcNow + delta;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var body = doc.RootElement;
            if (body.ValueKind != JsonValueKind.Object) return "";
            if (body.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object) body = error;
            if (body.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                reset = MessageResetAt(message.GetString()) ?? reset;
            foreach (var name in new[] { "resets_at", "reset_at", "quota_reset_at" })
            {
                if (!body.TryGetProperty(name, out var value)) continue;
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var stamp))
                {
                    if (stamp is > 0 and < 253402300800L) reset = DateTimeOffset.FromUnixTimeSeconds(stamp);
                    else if (stamp is >= 1000000000000L and < 253402300800000L) reset = DateTimeOffset.FromUnixTimeMilliseconds(stamp);
                }
                if (value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var time)) reset = time;
            }
        }
        catch (JsonException) { }
        return reset is { } until && until > DateTimeOffset.UtcNow
            ? FormattableString.Invariant($"，预计 {until.ToLocalTime():yyyy-MM-dd HH:mm zzz} 恢复") : "";
    }
}
