using System.Net;
using System.Net.Http.Headers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Core.TextProcessing;

/// <summary>OpenAI-compatible non-streaming text transport. Only definite 429 rejections are retried.</summary>
public sealed class TextCompletionClient : ITextCompletionClient, IDisposable
{
    private readonly AppSettings settings;
    private readonly SettingsService credentials;
    private readonly HttpClient http;
    private readonly ApiUsageStore? usageStore;
    private readonly TextRequestLimiter limiter;
    private readonly bool ownsHttp;
    private const int ResponseByteLimit = 4 * 1024 * 1024;
    private sealed class ProbeOutputLimitException : Exception;

    public TextCompletionClient(AppSettings settings, SettingsService credentials, HttpClient? httpClient = null,
        ApiUsageStore? usageStore = null)
    {
        this.settings = settings; this.credentials = credentials;
        this.usageStore = usageStore;
        ownsHttp = httpClient is null;
        http = httpClient ?? new HttpClient(MeetingAudioAgent.Core.Net.ApiHttp.CreateHandler())
            { Timeout = Timeout.InfiniteTimeSpan };
        limiter = new(settings);
    }

    public Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
        CancellationToken ct = default) => CompleteAsync(configuration, systemPrompt, userPrompt, TextUsagePurpose.Other, ct);

    public Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
        TextUsagePurpose purpose, CancellationToken ct = default) => CompleteAsync(configuration, systemPrompt, userPrompt, purpose, null, ct);

    public Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
        TextUsagePurpose purpose, TextUsageContext? context, CancellationToken ct) =>
        SendAsync(configuration, systemPrompt, userPrompt, null, false, purpose, context, ct);

    internal const string CredentialChanged = "原任务的文字服务密钥已改变，或旧任务无法核对原账号。已停止发送。请恢复原密钥后重试，或核对当前服务后从头整理。";
    internal TextApiConfiguration BindForGeneration(TextApiConfiguration configuration)
    {
        var current = TextServiceHistory.SavedBinding(credentials, configuration.BaseUrl, create: configuration.CredentialBinding is null);
        if (current is null || configuration.CredentialBinding is { } expected && expected != current)
            throw new GenerationFailureException(CredentialChanged);
        return configuration with { CredentialBinding = current };
    }

    // Meeting questions do not have a queued job. Capture the same opaque account
    // identity before local evidence lookup, not when the network slot opens.
    internal TextApiConfiguration? BindForQuestion(TextApiConfiguration configuration)
    {
        if (TextServiceHistory.SavedScope(credentials, configuration.BaseUrl) is not { } scope
            || !TextServiceHistory.For(credentials).TryCapture(scope, out var binding)
            || configuration.CredentialBinding is { } expected && expected != binding) return null;
        return configuration with { CredentialBinding = binding };
    }

    private static GenerationFailureException Blocked(string message, Exception? error = null) =>
        new(message, inner: error) { BlockedBeforeSend = true };

    internal TextWorkloadSample StartWorkload() => limiter.StartWorkload();
    internal void CompleteWorkload(string group, int extractionCount, TimeSpan elapsed, TextWorkloadSample start) =>
        limiter.CompleteWorkload(group, extractionCount, elapsed, start);

    public async Task<TextConnectionResult> TestConnectionAsync(TextApiConfiguration configuration,
        string? unsavedApiKey = null, CancellationToken ct = default)
    {
        try
        {
            await SendAsync(configuration with { OutputTokenLimit = 512 }, "Reply with OK only.", "Connection test.",
                unsavedApiKey, true, TextUsagePurpose.ConnectionTest, null, ct);
            return new(true, "连接成功，模型已返回文字（本次仅发送连接测试）");
        }
        catch (ProbeOutputLimitException)
        { return new(true, "服务和模型已连通；短测试达到输出上限。正式整理前请按该模型能力设置输出上限。"); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is GenerationFailureException or ArgumentException or InvalidOperationException)
        { return new(false, ex.Message); }
    }

    private async Task<string> SendAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
        string? unsavedKey, bool isTest, TextUsagePurpose purpose, TextUsageContext? context, CancellationToken ct)
    {
        var endpoint = TextApiEndpoint.Resolve(configuration.BaseUrl);
        if (string.IsNullOrWhiteSpace(configuration.Model)) throw new GenerationFailureException("尚未填写文字整理模型名称");
        var reasoning = configuration.ReasoningEffort;
        if (!string.IsNullOrEmpty(reasoning) && (reasoning.Length > 64 || reasoning.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))))
            throw new GenerationFailureException("模型思考强度须为不超过 64 个字符且不含空白或控制字符的短标记");
        var model = configuration.Model.Trim();
        var body = new JsonObject
        {
            ["model"] = model, ["stream"] = false,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = userPrompt }),
            [configuration.UseMaxCompletionTokens ? "max_completion_tokens" : "max_tokens"] = Math.Clamp(configuration.OutputTokenLimit, 64, 131072)
        };
        if (!string.IsNullOrEmpty(reasoning)) body["reasoning_effort"] = reasoning;
        var payload = body.ToJsonString();
        var retries = Math.Clamp(configuration.RateLimitRetries, 0, 5);
        var history = TextServiceHistory.For(credentials);
        if (ct.IsCancellationRequested) throw new TextRequestNotSentException(ct);
        // Direct questions and explicit probes have no durable job. Pin their account
        // before they enter the limiter, then re-read it when a slot actually opens.
        string? originalScope = configuration.CredentialBinding is null
            ? TextServiceHistory.Scope(endpoint, ReadApiKey(configuration.BaseUrl, endpoint, unsavedKey, isTest)) : null;
        for (var attempt = 0; ; attempt++)
        {
            using var lease = await limiter.AcquireAsync(ct);
            var key = ReadApiKey(configuration.BaseUrl, endpoint, unsavedKey, isTest);
            var scope = TextServiceHistory.Scope(endpoint, key);
            originalScope ??= scope;
            if (originalScope != scope)
                throw Blocked(attempt == 0
                    ? "排队期间文字服务密钥已改变，未发送请求。请核对当前服务后重试。"
                    : "文字服务密钥已改变，已停止本次限流重试，请检查设置后手动重试。");
            void CheckAccount()
            {
                if (!history.TryReadForSend(scope, out var binding, out var paused))
                    throw Blocked(TextServiceHistory.BindingStorageError);
                if (configuration.CredentialBinding is { } expected && binding != expected)
                    throw Blocked(CredentialChanged);
                if (!isTest && paused is not null) throw Blocked(paused.Description);
            }
            CheckAccount();
            var modelForUsage = usageStore is null ? null : Sanitize(model, key);
            if (context?.BeforeSend is { } beforeSend)
            {
                await beforeSend(ct);
                // A visibility or preference guard may await user work. Never dispatch a
                // now-stale credential after the guard, even on the first attempt.
                if (ReadApiKey(configuration.BaseUrl, endpoint, unsavedKey, isTest) != key)
                    throw Blocked(CredentialChanged);
                CheckAccount();
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(configuration.TimeoutSeconds, 1, 3600)));
            var startedUtc = DateTimeOffset.UtcNow;
            var started = Stopwatch.GetTimestamp();
            void Record(int? status, ApiRequestOutcome outcome, string? envelope = null) => usageStore?.RecordText(
                purpose, context, modelForUsage, startedUtc, Stopwatch.GetElapsedTime(started), status, outcome, envelope);
            if (ct.IsCancellationRequested) throw new TextRequestNotSentException(ct);
            HttpResponseMessage response;
            try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                Record(null, ApiRequestOutcome.Uncertain);
                throw new GenerationFailureException(ct.IsCancellationRequested
                    ? "请求已中断，服务端是否完成未知；已保留成功步骤，请确认后手动重试"
                    : "文字服务连接中断或超时，服务端是否完成未知；请确认后手动重试", uncertain: true, inner: ex);
            }
            using (response)
            {
                var status = (int)response.StatusCode;
                if (response.RequestMessage?.RequestUri is { } actual && actual != endpoint)
                {
                    Record(status, ApiRequestOutcome.Uncertain);
                    throw new GenerationFailureException("文字服务发生重定向，已停止发送", uncertain: true);
                }
                if (status is >= 300 and < 400)
                {
                    Record(status, ApiRequestOutcome.Rejected);
                    throw new GenerationFailureException("文字服务返回重定向，请填写最终的 HTTPS API 地址");
                }
                string received;
                try { received = await ReadBoundedAsync(response.Content, timeout.Token); }
                catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidDataException)
                {
                    Record(status, ApiRequestOutcome.Uncertain);
                    throw new GenerationFailureException("文字服务响应未完整接收，请确认后手动重试", uncertain: true, inner: ex);
                }
                // A rejection carrying usage may already have been billed. Never replay it.
                var rejection = !response.IsSuccessStatusCode && status is >= 400 and < 500
                    ? ClassifyRejection(response.StatusCode, received) : default;
                var uncertain = status >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout || rejection.HasUsage;
                if (rejection.Throttle == TextThrottle.QuotaExhausted)
                {
                    var pause = new TextServicePause(DateTimeOffset.UtcNow, status, rejection.PaymentRequired,
                        Net.ServiceQuota.ResetHint(received, response.Headers.RetryAfter));
                    history.Pause(scope, pause);
                    Record(status, uncertain ? ApiRequestOutcome.Uncertain : ApiRequestOutcome.Rejected, received);
                    throw new GenerationFailureException(pause.Description
                        + (history.SessionOnly ? "暂停状态未能写入磁盘，仅本次运行有效。" : "")
                        + (uncertain ? "本次请求已回传用量，请先核对账单。" : ""), uncertain: uncertain);
                }
                Record(status, response.IsSuccessStatusCode ? ApiRequestOutcome.Response : uncertain ? ApiRequestOutcome.Uncertain : ApiRequestOutcome.Rejected, received);
                if (!response.IsSuccessStatusCode)
                {
                    var reason = ProviderReason(received, key);
                    if (response.StatusCode == HttpStatusCode.TooManyRequests && !uncertain)
                    {
                        limiter.OnThrottle(rejection.Throttle);
                        if (attempt < retries)
                        {
                            var delay = response.Headers.RetryAfter?.Delta
                                ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow
                                    : TimeSpan.FromMilliseconds((1 << attempt) * 1000 + Random.Shared.Next(50, 300)));
                            if (delay > TimeSpan.FromSeconds(30))
                                throw new GenerationFailureException("文字服务限流（HTTP 429），要求等待超过 30 秒，请稍后手动重试" + reason);
                            response.Dispose();
                            lease.Dispose();
                            try { await Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, ct); }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw new TextRequestNotSentException(ct); }
                            continue;
                        }
                    }
                    throw new GenerationFailureException($"文字服务失败（HTTP {status}）{reason}"
                        + (uncertain ? "；请求是否完成未知，请确认后手动重试" : ""), uncertain: uncertain);
                }
                limiter.OnSuccess();
                try
                {
                    using var doc = JsonDocument.Parse(received);
                    var choices = doc.RootElement.GetProperty("choices");
                    if (choices.GetArrayLength() == 0) throw new InvalidDataException("没有返回候选结果");
                    var choice = choices[0];
                    var finish = choice.TryGetProperty("finish_reason", out var f) ? f.GetString() : null;
                    if (finish == "length" && isTest) throw new ProbeOutputLimitException();
                    if (finish == "length") throw new InvalidDataException("输出达到长度上限，已拒绝保存不完整结果；请提高输出长度上限");
                    var content = choice.GetProperty("message").GetProperty("content");
                    var answer = content.ValueKind == JsonValueKind.String ? content.GetString() : null;
                    if (string.IsNullOrWhiteSpace(answer)) throw new InvalidDataException("模型没有返回有效文字");
                    if (Sanitize(answer, key) != answer) throw new InvalidDataException("响应含有敏感凭证，已拒绝保存");
                    if (finish is not "stop") ApprovedMinutesTemplate.ReadJsonObject(answer, generated: true);
                    history.Observe(scope, ApiModelCatalog.IsSafeId(model, key) ? model : null, isTest, startedUtc);
                    return answer;
                }
                catch (Exception ex) when (ex is FormatException or JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException)
                { throw new GenerationFailureException("文字服务返回无效结果：" + (ex is InvalidDataException ? ex.Message : "响应不符合 chat/completions 格式"), invalidResponse: true, inner: ex); }
            }
        }
    }

    private static (TextThrottle Throttle, bool PaymentRequired, bool HasUsage) ClassifyRejection(HttpStatusCode status, string response)
    {
        var payment = status == HttpStatusCode.PaymentRequired;
        try
        {
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var container = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object ? error : root;
                string Field(string name) => container.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()! : "";
                static bool BillingCode(string code) => code.Replace("_", "").Replace(".", "").ToLowerInvariant() is
                    "arrearage" or "accountoverdue" or "accountarrearage" or "accountinarrears" or "insufficientbalance"
                    or "paymentrequired" or "overduebalance" or "insufficientcredits" or "balanceinsufficient";
                static bool ShortWindow(string code)
                {
                    var value = code.Replace("_", "").Replace(" ", "").ToLowerInvariant();
                    return value.Contains("perminute") || value.Contains("persecond") || value.Contains("每分钟") || value.Contains("每秒");
                }
                static bool HasUsage(JsonElement value) => value.TryGetProperty("usage", out var usage) && usage.ValueKind != JsonValueKind.Null;
                var code = Field("code");
                var type = Field("type");
                var hasUsage = HasUsage(root) || HasUsage(container);
                payment |= BillingCode(code) || BillingCode(type);
                // Some providers prefix even a requests-per-minute code with "QuotaExceeded".
                static bool QuotaCode(string value) => value.Replace("_", "").Replace("-", "")
                    .Contains("QuotaExceeded", StringComparison.OrdinalIgnoreCase);
                var shortWindow = (QuotaCode(code) || QuotaCode(type)) &&
                    (ShortWindow(code) || ShortWindow(type) || ShortWindow(Field("message")));
                if (payment || !shortWindow && Net.ServiceQuota.IsExhausted(root))
                    return (TextThrottle.QuotaExhausted, payment, hasUsage);
                var concurrent = code.Contains("Concurrent", StringComparison.OrdinalIgnoreCase) ||
                    code.Contains("Concurrency", StringComparison.OrdinalIgnoreCase);
                return (concurrent ? TextThrottle.Concurrency : TextThrottle.Frequency, false, hasUsage);
            }
        }
        catch (JsonException) { }
        return (payment ? TextThrottle.QuotaExhausted : TextThrottle.Frequency, payment, false);
    }

    private string ReadApiKey(string baseUrl, Uri endpoint, string? unsavedKey, bool isTest)
    {
        string? key;
        try
        {
            if (!isTest && TextApiEndpoint.Resolve(settings.TextApiBaseUrl) != endpoint)
                throw Blocked("文字整理服务地址已改变，请重新排队后再试");
            key = string.IsNullOrWhiteSpace(unsavedKey) ? credentials.LoadTextApiKey(baseUrl) : unsavedKey.Trim();
        }
        catch (GenerationFailureException) { throw; }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or IOException or InvalidOperationException)
        { throw Blocked("无法读取当前文字服务的密钥，请在设置中重新保存 API Key", ex); }
        if (string.IsNullOrWhiteSpace(key)) throw Blocked("尚未设置文字整理 API Key");
        return SettingsService.ValidateTextApiKey(key);
    }

    private static async Task<string> ReadBoundedAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength > ResponseByteLimit) throw new InvalidDataException("响应过大");
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var result = new MemoryStream(); var buffer = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (result.Length + read > ResponseByteLimit) throw new InvalidDataException("响应过大");
            result.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(result.GetBuffer(), 0, (int)result.Length);
    }

    private static string ProviderReason(string response, string key)
    {
        try
        {
            using var doc = JsonDocument.Parse(response);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
            {
                var safe = Sanitize(message.GetString() ?? "", key);
                safe = Regex.Replace(safe, @"\s+", " ").Trim();
                return safe.Length == 0 ? "" : "：" + safe[..Math.Min(safe.Length, 400)];
            }
        }
        catch (JsonException) { }
        return "";
    }
    private static string Sanitize(string value, string key)
    {
        foreach (var secret in new[] { key, Uri.EscapeDataString(key), Convert.ToBase64String(Encoding.UTF8.GetBytes(key)) })
            value = value.Replace(secret, "[已隐藏密钥]", StringComparison.Ordinal);
        return Regex.Replace(value, @"(?i)Bearer\s+[^\s\""'<>]+", "Bearer [已隐藏密钥]");
    }
    public void Dispose()
    {
        limiter.Dispose();
        if (ownsHttp) http.Dispose();
    }
}
