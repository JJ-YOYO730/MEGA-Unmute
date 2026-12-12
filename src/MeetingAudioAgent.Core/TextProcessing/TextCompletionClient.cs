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
        for (var attempt = 0; ; attempt++)
        {
            using var lease = await limiter.AcquireAsync(ct);
            var key = ReadApiKey(configuration.BaseUrl, endpoint, unsavedKey, isTest);
            var modelForUsage = usageStore is null ? null : Sanitize(model, key);
            if (context?.BeforeSend is { } beforeSend) await beforeSend(ct);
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
                var uncertain = status >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout;
                Record(status, response.IsSuccessStatusCode ? ApiRequestOutcome.Response : uncertain ? ApiRequestOutcome.Uncertain : ApiRequestOutcome.Rejected, received);
                if (!response.IsSuccessStatusCode)
                {
                    var reason = ProviderReason(received, key);
                    if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        var throttle = ClassifyThrottle(received);
                        limiter.OnThrottle(throttle);
                        if (throttle == TextThrottle.QuotaExhausted)
                            throw new GenerationFailureException("文字服务额度已用尽（HTTP 429）"
                                + Net.ServiceQuota.ResetHint(received, response.Headers.RetryAfter)
                                + "。额度恢复后请手动重试失败的整理任务。" + reason);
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
                    return answer;
                }
                catch (Exception ex) when (ex is FormatException or JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException)
                { throw new GenerationFailureException("文字服务返回无效结果：" + (ex is InvalidDataException ? ex.Message : "响应不符合 chat/completions 格式"), invalidResponse: true, inner: ex); }
            }
        }
    }

    private static TextThrottle ClassifyThrottle(string response)
    {
        try
        {
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return TextThrottle.Frequency;
            if (Net.ServiceQuota.IsExhausted(root)) return TextThrottle.QuotaExhausted;
            var container = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object ? error : root;
            if (!container.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.String) return TextThrottle.Frequency;
            var value = code.GetString()!;
            if (value.Contains("Concurrent", StringComparison.OrdinalIgnoreCase) || value.Contains("Concurrency", StringComparison.OrdinalIgnoreCase))
                return TextThrottle.Concurrency;
        }
        catch (JsonException) { }
        return TextThrottle.Frequency;
    }

    private string ReadApiKey(string baseUrl, Uri endpoint, string? unsavedKey, bool isTest)
    {
        string? key;
        try
        {
            if (!isTest && TextApiEndpoint.Resolve(settings.TextApiBaseUrl) != endpoint)
                throw new GenerationFailureException("文字整理服务地址已改变，请重新排队后再试");
            key = string.IsNullOrWhiteSpace(unsavedKey) ? credentials.LoadTextApiKey(baseUrl) : unsavedKey.Trim();
        }
        catch (GenerationFailureException) { throw; }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or IOException or InvalidOperationException)
        { throw new GenerationFailureException("无法读取当前文字服务的密钥，请在设置中重新保存 API Key", inner: ex); }
        if (string.IsNullOrWhiteSpace(key)) throw new GenerationFailureException("尚未设置文字整理 API Key");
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
            if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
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
