using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Tests;

public sealed class TextCompletionClientTests : IDisposable
{
    private const string Secret = "test-text-key-only-abcdef";
    private readonly string root = Path.Combine(Path.GetTempPath(), "meeting-text-tests-" + Guid.NewGuid());
    private readonly AppSettings settings = new() { TextApiBaseUrl = "https://text.invalid/v1", TextApiModel = "configured-model" };
    private SettingsService Credentials
    {
        get { var value = new SettingsService(AppPaths.CreateDefault(root)); value.SaveTextApiKey(Secret, settings.TextApiBaseUrl); return value; }
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Interlocked.Increment(ref Count); return send(request, ct); }
    }
    private static HttpResponseMessage Reply(string content = "OK", string finish = "stop") => new(HttpStatusCode.OK)
    { Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = finish, message = new { content } } } }), Encoding.UTF8, "application/json") };

    [Theory]
    [InlineData("stop")]
    [InlineData("other")]
    [InlineData("length")]
    public async Task Complete_json_respects_finish_reason(string reason)
    {
        var handler = new Handler((_, _) => Task.FromResult(Reply("{}", reason)));
        using var client = new TextCompletionClient(settings, Credentials, new HttpClient(handler));
        if (reason == "length")
            Assert.Contains("长度上限", (await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(TextApiConfiguration.From(settings), "", ""))).Message);
        else Assert.Equal("{}", await client.CompleteAsync(TextApiConfiguration.From(settings), "", ""));
        Assert.Equal(1, handler.Count);
    }

    [Theory]
    [InlineData(180, 600)]
    [InlineData(240, 240)]
    public void Legacy_timeout_migrates_only_old_default(int saved, int expected)
    {
        var service = new SettingsService(new AppPaths(root));
        service.Save(new AppSettings { TextRequestTimeoutSeconds = saved });
        Assert.Equal(expected, service.Load().TextRequestTimeoutSeconds);
        Assert.Equal(600, new AppSettings().TextRequestTimeoutSeconds);
    }

    [Theory]
    [InlineData("说明：\n", "\n说明结束")]
    [InlineData("说明\n```json\n", "\n```\n结束")]
    public void Wrapped_json_and_label_punctuation_are_normalized(string prefix, string suffix)
    {
        var data = ApprovedMinutesTemplate.ReadJsonObject(prefix + """{"label":" 测试： ","nested":{"label":" 测试: ","text":"a}b"}}""" + suffix, generated: true);
        Assert.Equal("测试", data["label"]!.GetValue<string>());
        Assert.Equal("测试", data["nested"]!["label"]!.GetValue<string>());
        Assert.Equal("a}b", data["nested"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Uses_configured_model_endpoint_and_separate_bound_text_key()
    {
        var credentials = Credentials; credentials.SaveApiKey("asr-key-must-not-be-sent");
        var handler = new Handler(async (request, ct) =>
        {
            Assert.Equal("https://text.invalid/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.Equal(Secret, request.Headers.Authorization!.Parameter);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("configured-model", body.RootElement.GetProperty("model").GetString());
            Assert.Equal(6000, body.RootElement.GetProperty("max_tokens").GetInt32());
            Assert.False(body.RootElement.TryGetProperty("max_completion_tokens", out _));
            Assert.False(body.RootElement.TryGetProperty("reasoning_effort", out _));
            Assert.Equal("full original text", body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
            return Reply("complete response");
        });
        using var client = new TextCompletionClient(settings, credentials, new HttpClient(handler));
        Assert.Equal("complete response", await client.CompleteAsync(TextApiConfiguration.From(settings), "rules", "full original text"));
        Assert.Equal(1, handler.Count);
        Assert.Equal("asr-key-must-not-be-sent", credentials.LoadApiKey());
    }

    [Fact]
    public void Saved_configuration_serialization_preserves_the_existing_fingerprint_input()
    {
        settings.TextRequestTimeoutSeconds = 180;
        settings.TextInputCharacterLimit = 24000;
        settings.TextConcurrency = AppSettings.MaxTextConcurrency;
        const string previous = "{\"BaseUrl\":\"https://text.invalid/v1\",\"Model\":\"configured-model\",\"TimeoutSeconds\":180,\"RateLimitRetries\":2,\"InputCharacterLimit\":24000,\"OutputTokenLimit\":6000,\"UseMaxCompletionTokens\":false}";
        Assert.Equal(previous, JsonSerializer.Serialize(TextApiConfiguration.From(settings)));
        Assert.Equal(previous, JsonSerializer.Serialize(JsonSerializer.Deserialize<TextApiConfiguration>(previous)));
    }

    [Fact]
    public async Task Concurrent_requests_respect_the_current_limit_and_share_it_with_connection_tests()
    {
        settings.TextConcurrency = 1;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = Channel.CreateUnbounded<TaskCompletionSource>();
        var handler = new Handler(async (_, ct) =>
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await started.Writer.WriteAsync(release, ct);
            await release.Task.WaitAsync(ct);
            return Reply();
        });
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, Credentials, http);
        var config = TextApiConfiguration.From(settings);
        var first = client.CompleteAsync(config, "rules", "first meeting", deadline.Token);
        var firstRelease = await started.Reader.ReadAsync(deadline.Token);
        var probe = client.TestConnectionAsync(config, ct: deadline.Token);
        Assert.Equal(1, Volatile.Read(ref handler.Count));

        using (var canceled = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
        {
            var queued = client.CompleteAsync(config, "rules", "canceled meeting", canceled.Token);
            await canceled.CancelAsync();
            await Assert.ThrowsAsync<TextRequestNotSentException>(() => queued);
            Assert.Equal(1, Volatile.Read(ref handler.Count));
        }

        settings.TextConcurrency = 2;
        var probeRelease = await started.Reader.ReadAsync(deadline.Token);
        Assert.Equal(2, Volatile.Read(ref handler.Count));

        settings.TextConcurrency = 1;
        var remaining = client.CompleteAsync(config, "rules", "third meeting", deadline.Token);
        firstRelease.SetResult();
        Assert.Equal("OK", await first);
        Assert.Equal(2, Volatile.Read(ref handler.Count));
        probeRelease.SetResult();
        Assert.True((await probe).Success);
        var remainingRelease = await started.Reader.ReadAsync(deadline.Token);
        remainingRelease.SetResult();
        Assert.Equal("OK", await remaining);
        Assert.Equal(3, Volatile.Read(ref handler.Count));
    }

    [Fact]
    public async Task A_direct_question_waiting_on_the_limiter_cannot_follow_a_changed_credential()
    {
        var credentials = Credentials;
        settings.TextConcurrency = 1;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async (_, ct) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Reply();
        });
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, credentials, http);
        var config = TextApiConfiguration.From(settings);
        var first = client.CompleteAsync(config, "", "", deadline.Token);
        await started.Task.WaitAsync(deadline.Token);
        var pending = client.CompleteAsync(config, "", "", TextUsagePurpose.MeetingQuestion, deadline.Token);
        Assert.Equal(1, handler.Count);
        credentials.SaveTextApiKey("synthetic-next-key", config.BaseUrl);
        release.SetResult();
        Assert.Equal("OK", await first);
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() => pending);
        Assert.Contains("未发送", error.Message);
        Assert.False(error.Uncertain);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task Records_reported_text_tokens_even_when_completion_reaches_output_limit()
    {
        var credentials = Credentials;
        var usage = new ApiUsageStore(credentials.Paths);
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"usage":{"prompt_tokens":120,"completion_tokens":80,"total_tokens":200},
                 "choices":[{"finish_reason":"length","message":{"content":"incomplete"}}]}
                """, Encoding.UTF8, "application/json")
        }));
        using var client = new TextCompletionClient(settings, credentials, new HttpClient(handler), usage);
        var configuration = TextApiConfiguration.From(settings);
        await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(configuration, "rules", "source",
            TextUsagePurpose.MeetingExtract));
        Assert.True((await client.TestConnectionAsync(configuration)).Success);

        var stats = new ApiUsageStore(credentials.Paths).GetReport();
        Assert.Equal(new ApiUsageSummary(120, 80, 200, 1, 1), stats.Text[TextUsagePurpose.MeetingExtract]);
        Assert.Equal(new ApiUsageSummary(120, 80, 200, 1, 1), stats.Text[TextUsagePurpose.ConnectionTest]);
    }

    [Fact]
    public async Task Keeps_each_network_attempt_and_purpose_without_counting_rejected_usage()
    {
        var credentials = Credentials;
        var usage = new ApiUsageStore(credentials.Paths);
        var calls = 0;
        var handler = new Handler((_, _) =>
        {
            if (++calls == 1)
            {
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                return Task.FromResult(limited);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"usage":{"prompt_tokens":70,"completion_tokens":30,"total_tokens":100,
                               "prompt_tokens_details":{"cached_tokens":5},"completion_tokens_details":{"reasoning_tokens":18}},
                     "choices":[{"finish_reason":"stop","message":{"content":"answer"}}]}
                    """, Encoding.UTF8, "application/json")
            });
        });
        using var client = new TextCompletionClient(settings, credentials, new HttpClient(handler), usage);
        var context = new TextUsageContext(Guid.NewGuid(), "Asia/Shanghai|2026-11-18", "day-extract-0001");
        var result = await client.CompleteAsync(TextApiConfiguration.From(settings), "rules", "source", TextUsagePurpose.DayDigest,
            context, CancellationToken.None);

        Assert.Equal("answer", result);
        var reopened = new ApiUsageStore(credentials.Paths);
        var requests = reopened.GetRequestHistory();
        Assert.Equal(2, requests.Count);
        Assert.Contains(requests, request => request.Outcome == ApiRequestOutcome.Rejected && request.HttpStatus == 429 && request.TotalTokens is null);
        var accepted = Assert.Single(requests, request => request.Outcome == ApiRequestOutcome.Response);
        Assert.Equal(context.JobId, accepted.JobId);
        Assert.Equal("2026-11-18", accepted.Target);
        Assert.Equal(context.StepKey, accepted.Step);
        Assert.Equal(5, accepted.CachedTokens);
        Assert.Equal(18, accepted.ReasoningTokens);
        Assert.Equal(new ApiUsageSummary(70, 30, 100, 1, 1), reopened.GetReport().Text[TextUsagePurpose.DayDigest]);
    }

    [Theory]
    [InlineData(" none ", "none")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    public void Reasoning_setting_is_trimmed_and_empty_is_omitted(string value, string? expected)
    {
        var configured = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(new
        { TextApiBaseUrl = settings.TextApiBaseUrl, TextApiModel = settings.TextApiModel, TextReasoningEffort = value }))!;
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(TextApiConfiguration.From(configured)));
        if (expected is null) Assert.False(document.RootElement.TryGetProperty("ReasoningEffort", out _));
        else Assert.Equal(expected, document.RootElement.GetProperty("ReasoningEffort").GetString());
    }

    [Theory]
    [InlineData("none")]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("high")]
    [InlineData("service-specific")]
    public async Task Optional_reasoning_effort_is_sent_exactly_for_any_configured_model(string effort)
    {
        var handler = new Handler(async (request, ct) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal(effort, body.RootElement.GetProperty("reasoning_effort").GetString());
            Assert.Equal("configured-model", body.RootElement.GetProperty("model").GetString());
            return Reply();
        });
        using var client = new TextCompletionClient(settings, Credentials, new HttpClient(handler));
        Assert.Equal("OK", await client.CompleteAsync(ConfigurationWithReasoning(effort), "rules", "source"));
        Assert.Equal(1, handler.Count);
    }

    [Theory]
    [InlineData("none high")]
    [InlineData("none\nhigh")]
    [InlineData("none\thigh")]
    [InlineData("none\u0000")]
    [InlineData("none\u007f")]
    [InlineData("none\u00a0high")]
    [InlineData("abcdefghijklmnopqrstuvwxyzabcdefghijklmnopqrstuvwxyzabcdefghijklm")]
    public async Task Invalid_reasoning_token_is_rejected_before_sending_and_not_echoed(string effort)
    {
        var handler = new Handler((_, _) => Task.FromResult(Reply()));
        using var client = new TextCompletionClient(settings, Credentials, new HttpClient(handler));
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(ConfigurationWithReasoning(effort), "rules", "source"));
        Assert.False(error.Uncertain); Assert.DoesNotContain(effort, error.Message); Assert.Equal(0, handler.Count);
    }

    private TextApiConfiguration ConfigurationWithReasoning(string effort) => JsonSerializer.Deserialize<TextApiConfiguration>(
        JsonSerializer.Serialize(new { BaseUrl = settings.TextApiBaseUrl, Model = settings.TextApiModel, ReasoningEffort = effort }))!;

    [Theory]
    [InlineData("http://text.invalid/v1")]
    [InlineData("https://user:pass@text.invalid/v1")]
    [InlineData("https://text.invalid/v1?api_key=secret")]
    [InlineData("https://text.invalid/v1#fragment")]
    public void Rejects_credential_bearing_or_unencrypted_urls(string url) => Assert.Throws<ArgumentException>(() => TextApiEndpoint.Resolve(url));

    [Fact]
    public void Text_key_is_protected_endpoint_bound_and_independent_of_asr()
    {
        var credentials = Credentials; credentials.SaveApiKey("asr-secret"); credentials.Save(settings);
        Assert.Equal(Secret, credentials.LoadTextApiKey("https://text.invalid/v1/chat/completions"));
        Assert.Throws<InvalidOperationException>(() => credentials.LoadTextApiKey("https://other.invalid/v1"));
        Assert.DoesNotContain(Secret, Encoding.UTF8.GetString(File.ReadAllBytes(credentials.Paths.TextCredentialPath)));
        Assert.DoesNotContain(Secret, File.ReadAllText(credentials.Paths.SettingsPath));
        credentials.DeleteTextApiKey(); Assert.False(credentials.HasTextApiKey);
        Assert.Equal("asr-secret", credentials.LoadApiKey());
    }

    [Fact]
    public async Task Rate_limit_retries_are_bounded_and_no_retry_for_ambiguous_server_error()
    {
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        { Content = new StringContent("{}"), Headers = { RetryAfter = new(System.TimeSpan.Zero) } }));
        using var client = new TextCompletionClient(settings, Credentials, new HttpClient(handler));
        var error = await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(TextApiConfiguration.From(settings), "", ""));
        Assert.False(error.Uncertain); Assert.Equal(3, handler.Count);
        var server = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            { Content = new StringContent("{\"error\":{\"message\":\"service unavailable\"}}") }));
        using var second = new TextCompletionClient(settings, Credentials, new HttpClient(server));
        var unknown = await Assert.ThrowsAsync<GenerationFailureException>(() => second.CompleteAsync(TextApiConfiguration.From(settings), "", ""));
        Assert.True(unknown.Uncertain); Assert.Equal(1, server.Count);
        Assert.Contains("HTTP 500", unknown.Message);
    }

    [Theory]
    [InlineData("ModelAccountConcurrentRequestsLimitExceeded", 6, false, false)]
    [InlineData("ModelAccountRpmRateLimitExceeded", 8, true, false)]
    [InlineData("RequestBurstTooFast", 8, true, false)]
    [InlineData("QuotaExceeded.AgentPlanQuotaExceeded", 8, false, true)]
    public async Task Adapts_only_the_limited_dimension_and_does_not_retry_hard_quotas(
        string code, int concurrency, bool paced, bool hardQuota)
    {
        var sentAt = new List<long>();
        var handler = new Handler((_, _) =>
        {
            sentAt.Add(System.Diagnostics.Stopwatch.GetTimestamp());
            return Task.FromResult(sentAt.Count != 1 ? Reply() : new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { error = new { code, message = "synthetic rate response" } })),
                Headers = { RetryAfter = new(System.TimeSpan.Zero) }
            });
        });
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, Credentials, http);
        var request = client.CompleteAsync(TextApiConfiguration.From(settings), "rules", "source");
        if (hardQuota)
        {
            Assert.False((await Assert.ThrowsAsync<GenerationFailureException>(() => request)).Uncertain);
            Assert.Single(sentAt);
        }
        else
        {
            Assert.Equal("OK", await request);
            Assert.Equal(2, sentAt.Count);
            if (paced) Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(sentAt[0], sentAt[1]) >= TimeSpan.FromMilliseconds(90));
        }
        Assert.Equal(concurrency, client.StartWorkload().Concurrency);
    }

    [Fact]
    public void Increases_only_for_comparable_completions_and_retreats_when_probe_slows_the_pipeline()
    {
        using var limiter = new TextRequestLimiter(settings);
        void Sample(string group, int seconds)
            => limiter.CompleteWorkload(group, 30, TimeSpan.FromSeconds(seconds), limiter.StartWorkload());
        Assert.Equal(8, limiter.StartWorkload().Concurrency);
        Sample("same configuration and duration", 50);
        Sample("different duration", 50);
        Assert.Equal(8, limiter.StartWorkload().Concurrency);
        Sample("same configuration and duration", 51);
        Assert.Equal(10, limiter.StartWorkload().Concurrency);
        Sample("same configuration and duration", 66);
        Assert.Equal(8, limiter.StartWorkload().Concurrency);
        for (var index = 0; index < 16; index++)
            Sample("similar success", 50 - index);
        Assert.Equal(16, limiter.StartWorkload().Concurrency);
    }

    [Fact]
    public async Task Timeout_is_uncertain_and_never_automatically_resent()
    {
        var handler = new Handler(async (_, ct) => { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return Reply(); });
        using var client = new TextCompletionClient(settings, Credentials, new HttpClient(handler));
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(TextApiConfiguration.From(settings) with { TimeoutSeconds = 1 }, "", ""));
        Assert.True(failure.Uncertain); Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task Truncation_and_credential_echo_are_not_successful_results()
    {
        var handler = new Handler((_, _) => Task.FromResult(Reply("partial", "length")));
        using var client = new TextCompletionClient(settings, Credentials, new HttpClient(handler));
        Assert.Contains("长度上限", (await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(TextApiConfiguration.From(settings), "", ""))).Message);
        var echo = new Handler((_, _) => Task.FromResult(Reply(Secret)));
        using var echoClient = new TextCompletionClient(settings, Credentials, new HttpClient(echo));
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => echoClient.CompleteAsync(TextApiConfiguration.From(settings), "", ""));
        Assert.DoesNotContain(Secret, failure.Message); Assert.Contains("敏感凭证", failure.Message);
    }

    [Fact]
    public async Task Connection_probe_uses_unsaved_key_and_no_meeting_content()
    {
        var credentials = Credentials;
        var handler = new Handler(async (request, ct) =>
        {
            Assert.Equal("unsaved-test-key", request.Headers.Authorization!.Parameter);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("Connection test.", body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
            Assert.True(body.RootElement.TryGetProperty("max_completion_tokens", out _));
            return Reply();
        });
        using var client = new TextCompletionClient(settings, credentials, new HttpClient(handler));
        Assert.True((await client.TestConnectionAsync(TextApiConfiguration.From(settings) with { UseMaxCompletionTokens = true }, "unsaved-test-key")).Success);
        Assert.Equal(Secret, credentials.LoadTextApiKey(settings.TextApiBaseUrl));
    }

    [Fact]
    public async Task Provider_errors_redact_plain_encoded_and_bearer_credentials()
    {
        var error = JsonSerializer.Serialize(new { error = new { message = $"Bad token {Secret} {Convert.ToBase64String(Encoding.UTF8.GetBytes(Secret))} Bearer other-secret" } });
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent(error) }));
        using var client = new TextCompletionClient(settings, Credentials, new HttpClient(handler));
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(TextApiConfiguration.From(settings), "", ""));
        Assert.DoesNotContain(Secret, failure.Message); Assert.DoesNotContain("other-secret", failure.Message);
        Assert.Contains("HTTP 401", failure.Message);
    }
    [Fact]
    public async Task Limited_probe_reports_connectivity_without_accepting_truncated_minutes()
    {
        var handler = new Handler((_, _) => Task.FromResult(Reply("", "length")));
        using var client = new TextCompletionClient(settings, Credentials, new HttpClient(handler));
        var probe = await client.TestConnectionAsync(TextApiConfiguration.From(settings));
        Assert.True(probe.Success); Assert.Contains("短测试达到输出上限", probe.Message);
        await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(TextApiConfiguration.From(settings), "rules", "source"));
    }
    [Fact]
    public async Task Invalid_key_input_never_enters_header_exception_or_persisted_errors()
    {
        var credentials = Credentials; var bad = Secret + "\nsecond-line";
        var error = Assert.Throws<ArgumentException>(() => credentials.SaveTextApiKey(bad, settings.TextApiBaseUrl));
        Assert.DoesNotContain(Secret, error.Message);
        var handler = new Handler((_, _) => Task.FromResult(Reply()));
        using var client = new TextCompletionClient(settings, credentials, new HttpClient(handler));
        var test = await client.TestConnectionAsync(TextApiConfiguration.From(settings), bad);
        Assert.False(test.Success); Assert.DoesNotContain(Secret, test.Message); Assert.Equal(0, handler.Count);
    }
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }

    [Theory]
    [InlineData("usage_limit_reached", null, "limit exceeded")]
    [InlineData(null, "insufficient_quota", "limit exceeded")]
    [InlineData("rate_limit_error", "insufficient_quota", "limit exceeded")]
    [InlineData(null, null, "You have exceeded your weekly usage quota.")]
    [InlineData(null, null, "Weekly usage limit reached.")]
    [InlineData(null, null, "本周用量已达上限")]
    [InlineData(null, null, "本月额度已耗尽")]
    public async Task Confirmed_plan_exhaustion_stops_immediately_and_displays_known_reset(
        string? code, string? type, string message)
    {
        var reset = DateTimeOffset.UtcNow.AddDays(1);
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { error = new { code, type, message, resets_at = reset.ToUnixTimeSeconds() } })),
            Headers = { RetryAfter = new(TimeSpan.Zero) }
        }));
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, Credentials, http);
        var ex = await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(TextApiConfiguration.From(settings), "test", "fixture"));
        Assert.False(ex.Uncertain);
        Assert.Contains("额度已用尽", ex.Message);
        Assert.Contains(reset.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), ex.Message);
        Assert.Equal(1, handler.Count);
    }

    [Theory]
    [InlineData("Tokens per minute quota exceeded")]
    [InlineData("每分钟请求量已达上限")]
    [InlineData("The weekly quota is not exhausted. Please retry in 5 seconds.")]
    public async Task Short_throttles_are_retried_without_an_account_exhaustion_warning(string message)
    {
        int calls = 0;
        var handler = new Handler((_, _) => Task.FromResult(++calls == 1 ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { error = new { message } })),
            Headers = { RetryAfter = new(TimeSpan.Zero) }
        } : Reply()));
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, Credentials, http);
        Assert.Equal("OK", await client.CompleteAsync(TextApiConfiguration.From(settings), "test", "fixture"));
        Assert.Equal(2, handler.Count);
    }
}
