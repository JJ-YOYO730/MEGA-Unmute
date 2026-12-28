using System.Net;
using System.Text;
using System.Text.Json;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Tests;

public sealed class TextServiceHistoryTests : IDisposable
{
    private const string Key = "synthetic-test-credential";
    private const string OtherKey = "synthetic-other-credential";
    private const string Address = "https://test.invalid/plan/v3";
    private const string OtherAddress = "https://test.invalid/another/v3";
    private const string Model = "configured-test-model";
    private const string Backup = "manual-backup";
    private const string Valid = """{"choices":[{"finish_reason":"stop","message":{"content":"valid text"}}],"usage":{"total_tokens":31}}""";
    private const string Quota = """{"error":{"code":"QuotaExceeded.AgentPlanQuotaExceeded","message":"sensitive-account-name"}}""";
    private readonly DirectoryInfo profile = Directory.CreateTempSubdirectory("unmute-text-history-");
    private readonly SettingsService credentials;
    private readonly AppSettings settings = new() { TextApiBaseUrl = Address, TextApiModel = Model, TextBackupModel = Backup };
    private TextApiConfiguration Configuration => TextApiConfiguration.From(settings);
    private string HistoryFile => Path.Combine(profile.FullName, "text-service-status.dpapi");

    public TextServiceHistoryTests()
    {
        credentials = new(AppPaths.CreateDefault(profile.FullName));
        credentials.SaveTextApiKey(Key, Address);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_failed_history_read_preserves_disk_and_retries_even_at_the_same_timestamp(bool corrupt)
    {
        var scope = TextServiceHistory.SavedScope(credentials, Address)!;
        var binding = TextServiceHistory.SavedBinding(credentials, Address, create: true);
        Assert.NotNull(binding);
        TextServiceHistory.For(credentials).Observe(scope, Model, false, DateTimeOffset.UtcNow);
        var good = File.ReadAllBytes(HistoryFile);
        var stamp = File.GetLastWriteTimeUtc(HistoryFile);
        var reopened = TextServiceHistory.For(new SettingsService(credentials.Paths));
        byte[] bad = [0, 1, 2, 3];
        if (corrupt)
        {
            File.WriteAllBytes(HistoryFile, bad);
            File.SetLastWriteTimeUtc(HistoryFile, stamp);
        }
        var pause = new TextServicePause(DateTimeOffset.UtcNow, 402, true, "");
        using (corrupt ? null : new FileStream(HistoryFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var error = Assert.Throws<InvalidOperationException>(() => reopened.Binding(scope, create: true));
            Assert.Equal(TextServiceHistory.BindingStorageError, error.Message);
            reopened.Pause(scope, pause);
            Assert.True(reopened.SessionOnly);
            Assert.Null(reopened.Binding(scope));
        }
        Assert.Equal(corrupt ? bad : good, File.ReadAllBytes(HistoryFile));
        if (corrupt)
        {
            File.WriteAllBytes(HistoryFile, good);
            File.SetLastWriteTimeUtc(HistoryFile, stamp);
        }
        Assert.Equal(binding, reopened.Binding(scope, create: true));
        Assert.Equal(Model, Assert.Single(reopened.KnownModels(scope)).Model);
        Assert.Equal(pause, reopened.Paused(scope));
        Assert.Equal(good, File.ReadAllBytes(HistoryFile));
    }

    [Fact]
    public void An_unwritable_history_cannot_issue_a_temporary_account_binding()
    {
        var scope = TextServiceHistory.SavedScope(credentials, Address)!;
        var history = TextServiceHistory.For(credentials);
        history.Observe(scope, Model, false, DateTimeOffset.UtcNow);
        var previous = File.ReadAllBytes(HistoryFile);
        var original = File.GetAttributes(HistoryFile);
        File.SetAttributes(HistoryFile, original | FileAttributes.ReadOnly);
        try
        {
            var error = Assert.Throws<InvalidOperationException>(() => history.Binding(scope, create: true));
            Assert.Equal(TextServiceHistory.BindingStorageError, error.Message);
            Assert.Null(history.Binding(scope));
            Assert.Equal(previous, File.ReadAllBytes(HistoryFile));
        }
        finally { File.SetAttributes(HistoryFile, original); }
        var durable = history.Binding(scope, create: true);
        Assert.NotNull(durable);
        Assert.Equal(durable, TextServiceHistory.SavedBinding(new(credentials.Paths), Address));
    }

    private static HttpResponseMessage Reply(int status, string json) =>
        new((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Count);
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public async Task Live_directory_wins_and_does_not_infer_save_or_expose_credentials()
    {
        var handler = new Handler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Address + "/models", request.RequestUri!.AbsoluteUri);
            Assert.Equal(Key, request.Headers.Authorization!.Parameter);
            return Reply(200, JsonSerializer.Serialize(new { data = new[]
            {
                new { id = "listed-model" }, new { id = Key }, new { id = Convert.ToBase64String(Encoding.UTF8.GetBytes(Key)) },
                new { id = "spoof\u202e" }
            }}));
        });
        using var http = new HttpClient(handler);
        var catalog = new ApiModelCatalog(settings, credentials, http);
        var result = await catalog.DiscoverTextModelsAsync(Address, null, savedConnectionSuccess: DateTimeOffset.UtcNow);
        Assert.Null(result.DirectoryProblem);
        var listed = Assert.Single(result.Models);
        Assert.Equal("listed-model", listed.Id);
        Assert.Equal(TextModelSource.Directory, listed.Source);
        Assert.NotNull(listed.ObservedUtc);
        Assert.Equal(1, handler.Count);
        Assert.False(File.Exists(HistoryFile));
        Assert.Equal(Model, settings.TextApiModel);
        Assert.False(File.Exists(credentials.Paths.SettingsPath));
    }

    [Theory]
    [InlineData(401, "private-account-name")]
    [InlineData(403, "private-account-name")]
    [InlineData(404, "private-account-name")]
    [InlineData(200, "invalid-json")]
    [InlineData(200, """{"data":[]}""")]
    public async Task Empty_or_inaccessible_directory_keeps_configured_ids_distinct_from_verified_results(int status, string body)
    {
        var handler = new Handler(request => { Assert.Equal(HttpMethod.Get, request.Method); return Reply(status, body); });
        using var http = new HttpClient(handler);
        var catalog = new ApiModelCatalog(settings, credentials, http);
        var result = await catalog.DiscoverTextModelsAsync(Address, null);
        Assert.NotNull(result.DirectoryProblem);
        Assert.DoesNotContain("private-account-name", result.DirectoryProblem);
        if (status != 200) Assert.Contains($"HTTP {status}", result.DirectoryProblem);
        Assert.Equal([new TextModelChoice(Model, TextModelSource.Configured, null),
            new TextModelChoice(Backup, TextModelSource.Backup, null)], result.Models);
        var previous = DateTimeOffset.UtcNow.AddHours(-2);
        var legacy = await catalog.DiscoverTextModelsAsync(Address, null, savedConnectionSuccess: previous);
        Assert.Equal(new TextModelChoice(Model, TextModelSource.ConnectionTest, previous), legacy.Models[0]);
        Assert.Empty((await catalog.DiscoverTextModelsAsync(Address, OtherKey, savedConnectionSuccess: previous)).Models);
        Assert.Empty((await catalog.DiscoverTextModelsAsync(OtherAddress, Key, savedConnectionSuccess: previous)).Models);
        await Assert.ThrowsAsync<ApiModelCatalogException>(() => catalog.DiscoverTextModelsAsync(OtherAddress, null));
        Assert.Equal(4, handler.Count);
        Assert.False(File.Exists(HistoryFile));
    }

    [Fact]
    public async Task Catalog_401_returns_only_validated_inferences_for_this_key_and_canonical_endpoint_after_restart()
    {
        var usage = new ApiUsageStore(credentials.Paths);
        using var http = new HttpClient(new Handler(request =>
            request.Method == HttpMethod.Get ? Reply(401, "private-account-name") : Reply(200, Valid)));
        using (var client = new TextCompletionClient(settings, credentials, http, usage))
        {
            Assert.Equal("valid text", await client.CompleteAsync(Configuration with { Model = "inferred" }, "rules", "private-transcript"));
            Assert.True((await client.TestConnectionAsync(Configuration)).Success);
            Assert.True((await client.TestConnectionAsync(Configuration with { Model = "other-key-model" }, OtherKey)).Success);
            Assert.True((await client.TestConnectionAsync(Configuration with { Model = "other-url-model", BaseUrl = OtherAddress }, Key)).Success);
        }
        using var malformed = new HttpClient(new Handler(_ => Reply(200, """{"usage":{"total_tokens":5}}""")));
        using (var invalid = new TextCompletionClient(settings, credentials, malformed, usage))
            await Assert.ThrowsAsync<GenerationFailureException>(() =>
                invalid.CompleteAsync(Configuration with { Model = "invalid" }, "", ""));
        var reopened = new SettingsService(credentials.Paths);
        var catalog = new ApiModelCatalog(settings, reopened, http);
        var result = await catalog.DiscoverTextModelsAsync(Address + "/chat/completions/", null);
        Assert.Contains("HTTP 401", result.DirectoryProblem);
        Assert.Equal(3, result.Models.Count);
        Assert.Contains(result.Models, m => m.Id == "inferred" && m.ObservedUtc is not null && m.Source == TextModelSource.Inference);
        Assert.Contains(result.Models, m => m.Id == Model && m.ObservedUtc is not null && m.Source == TextModelSource.ConnectionTest);
        Assert.Contains(result.Models, m => m.Id == Backup && m.ObservedUtc is null && m.Source == TextModelSource.Backup);
        Assert.Equal("other-key-model", Assert.Single((await catalog.DiscoverTextModelsAsync(Address, OtherKey)).Models).Id);
        Assert.Equal("other-url-model", Assert.Single((await catalog.DiscoverTextModelsAsync(OtherAddress, Key)).Models).Id);
        Assert.Equal(5, usage.GetRequestHistory().Count);
        var bytes = File.ReadAllBytes(HistoryFile);
        var encrypted = Encoding.UTF8.GetString(bytes);
        foreach (var text in new[] { Key, Address, "private-transcript", "inferred", "valid text" }) Assert.DoesNotContain(text, encrypted);
        var clear = Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(bytes, null,
            System.Security.Cryptography.DataProtectionScope.CurrentUser));
        Assert.Contains("inferred", clear);
        foreach (var text in new[] { Key, Address, "private-transcript", "valid text" }) Assert.DoesNotContain(text, clear);
    }

    [Fact]
    public async Task A_model_changed_while_fetching_never_inherits_the_old_connection_test()
    {
        using var http = new HttpClient(new Handler(_ =>
        {
            settings.TextApiModel = "changed-model";
            return Reply(401, "");
        }));
        var catalog = new ApiModelCatalog(settings, credentials, http);
        var result = await catalog.DiscoverTextModelsAsync(Address, null, savedConnectionSuccess: DateTimeOffset.UtcNow);
        Assert.Equal(new TextModelChoice("changed-model", TextModelSource.Configured, null), result.Models[0]);
    }

    [Fact]
    public async Task A_canceled_directory_query_never_returns_stale_local_choices()
    {
        using var cts = new CancellationTokenSource();
        using var http = new HttpClient(new Handler(_ => { cts.Cancel(); return Reply(401, ""); }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ApiModelCatalog(settings, credentials, http).DiscoverTextModelsAsync(Address, null, cts.Token));
    }

    [Theory]
    [InlineData(429, Quota, "额度已用尽")]
    [InlineData(402, "payment required", "余额不足")]
    [InlineData(403, """{"code":"Arrearage"}""", "余额不足")]
    [InlineData(400, """{"error":{"type":"insufficient_balance"}}""", "余额不足")]
    [InlineData(403, """{"error":{"code":"insufficient_quota"}}""", "额度已用尽")]
    public async Task Quota_pauses_only_matching_text_credentials_across_restart_until_local_resume(int status, string body, string reason)
    {
        var usage = new ApiUsageStore(credentials.Paths);
        var handler = new Handler(_ => Reply(status, body));
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, credentials, http, usage);
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(Configuration, "", ""));
        Assert.Contains(reason, failure.Message);
        Assert.Contains("恢复文字请求", failure.Message);
        Assert.DoesNotContain("sensitive-account-name", failure.Message);
        Assert.False(failure.Uncertain);
        Assert.Equal(1, handler.Count);
        var reopened = new SettingsService(credentials.Paths);
        var history = TextServiceHistory.For(reopened);
        var scope = TextServiceHistory.SavedScope(reopened, Address)!;
        var pause = history.Paused(scope)!;
        Assert.NotNull(pause);
        var allowed = new Handler(_ => Reply(200, Valid));
        using var healthy = new HttpClient(allowed);
        using var second = new TextCompletionClient(settings, reopened, healthy, usage);
        var blocked = await Assert.ThrowsAsync<GenerationFailureException>(() =>
            second.CompleteAsync(Configuration with { Model = Backup }, "", "", TextUsagePurpose.DayDigest));
        Assert.Contains(reason, blocked.Message);
        Assert.Equal(0, allowed.Count);
        Assert.Single(usage.GetRequestHistory());
        reopened.SaveTextApiKey(OtherKey, Address);
        Assert.Equal("valid text", await second.CompleteAsync(Configuration, "", ""));
        settings.TextApiBaseUrl = OtherAddress;
        reopened.SaveTextApiKey(Key, OtherAddress);
        Assert.Equal("valid text", await second.CompleteAsync(Configuration, "", ""));
        settings.TextApiBaseUrl = Address;
        reopened.SaveTextApiKey(Key, Address);
        Assert.Equal(pause, history.Paused(scope));
        Assert.True(history.Resume(scope, pause));
        Assert.False(history.Resume(scope, pause));
        Assert.Null(TextServiceHistory.For(new SettingsService(credentials.Paths)).Paused(scope));
        Assert.Equal(2, allowed.Count);
        Assert.Equal("valid text", await second.CompleteAsync(Configuration, "", ""));
        Assert.Equal(3, allowed.Count);
        Assert.Equal(4, usage.GetRequestHistory().Count);
    }

    [Fact]
    public async Task Explicit_test_only_resumes_the_same_account_after_valid_text()
    {
        var responses = new Queue<HttpResponseMessage>([Reply(429, Quota), Reply(200, Valid), Reply(200, "{}"), Reply(200, Valid), Reply(200, Valid)]);
        var handler = new Handler(_ => responses.Dequeue());
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, credentials, http);
        await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(Configuration, "", ""));
        Assert.True((await client.TestConnectionAsync(Configuration, OtherKey)).Success);
        Assert.False((await client.TestConnectionAsync(Configuration)).Success);
        await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(Configuration, "", ""));
        Assert.Equal(3, handler.Count);
        Assert.True((await client.TestConnectionAsync(Configuration)).Success);
        Assert.Equal("valid text", await client.CompleteAsync(Configuration, "", ""));
        Assert.Equal(5, handler.Count);
    }

    [Fact]
    public void An_inflight_success_or_stale_resume_cannot_undo_a_later_pause()
    {
        var history = TextServiceHistory.For(credentials);
        var scope = TextServiceHistory.SavedScope(credentials, Address)!;
        var started = DateTimeOffset.UtcNow.AddMinutes(-1);
        var current = new TextServicePause(DateTimeOffset.UtcNow, 402, true, "");
        history.Pause(scope, current);
        history.Observe(scope, Model, true, started);
        history.Observe(scope, Model, false, current.AtUtc.AddSeconds(1));
        Assert.False(history.Resume(scope, current with { AtUtc = started }));
        Assert.Equal(current, history.Paused(scope));
    }

    [Theory]
    [InlineData(401, """{"error":{"code":"InvalidApiKey"}}""")]
    [InlineData(403, """{"error":{"code":"PermissionDenied"}}""")]
    [InlineData(429, """{"error":{"message":"tokens per minute"},"usage":{"total_tokens":32}}""")]
    [InlineData(500, Quota)]
    public async Task Authentication_transient_or_uncertain_failures_never_switch_models_or_pause_the_account(int status, string body)
    {
        var usage = new ApiUsageStore(credentials.Paths);
        var handler = new Handler(_ => Reply(status, body));
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, credentials, http, usage);
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(Configuration, "", ""));
        Assert.Equal(1, handler.Count);
        Assert.False(TextServiceHistory.For(credentials).HasPauses);
        var row = Assert.Single(usage.GetRequestHistory());
        Assert.Equal(Model, row.Model);
        Assert.Equal(status, row.HttpStatus);
        if (status == 429)
        {
            Assert.True(failure.Uncertain);
            Assert.Equal(ApiRequestOutcome.Uncertain, row.Outcome);
            Assert.Equal(32, row.TotalTokens);
        }
    }

    [Fact]
    public void Backup_is_user_configuration_only_and_does_not_change_job_fingerprints()
    {
        settings.TextBackupModel = null;
        Assert.DoesNotContain("TextBackupModel", JsonSerializer.Serialize(settings));
        var original = JsonSerializer.Serialize(Configuration);
        settings.TextBackupModel = Backup;
        credentials.Save(settings);
        Assert.Equal(Backup, credentials.Load().TextBackupModel);
        Assert.Equal(original, JsonSerializer.Serialize(Configuration));
        settings.TextApiModel = Backup;
        Assert.NotEqual(original, JsonSerializer.Serialize(Configuration));
    }

    [Fact]
    public async Task Hard_quota_with_usage_preserves_uncertainty_and_prevents_replay()
    {
        var usage = new ApiUsageStore(credentials.Paths);
        var handler = new Handler(_ => Reply(429, """{"error":{"code":"insufficient_quota"},"usage":{"total_tokens":3}}"""));
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, credentials, http, usage);
        var first = await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(Configuration, "", ""));
        Assert.True(first.Uncertain);
        Assert.Contains("核对账单", first.Message);
        await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(Configuration, "", ""));
        Assert.Single(usage.GetRequestHistory(), row => row.TotalTokens == 3 && row.Outcome == ApiRequestOutcome.Uncertain);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task A_pause_raised_during_the_pre_send_guard_blocks_the_wire_and_usage_counter()
    {
        var usage = new ApiUsageStore(credentials.Paths);
        var history = TextServiceHistory.For(credentials);
        var scope = TextServiceHistory.SavedScope(credentials, Address)!;
        var context = new TextUsageContext(Guid.NewGuid(), Guid.NewGuid().ToString())
        {
            BeforeSend = _ =>
            {
                history.Pause(scope, new(DateTimeOffset.UtcNow, 402, true, ""));
                return Task.CompletedTask;
            }
        };
        var handler = new Handler(_ => Reply(200, Valid));
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, credentials, http, usage);
        await Assert.ThrowsAsync<GenerationFailureException>(() =>
            client.CompleteAsync(Configuration, "", "", TextUsagePurpose.MeetingWhole, context, CancellationToken.None));
        Assert.Equal(0, handler.Count);
        Assert.Empty(usage.GetRequestHistory());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_minute_limit_retries_only_on_the_original_key(bool changeKey)
    {
        var first = true;
        var handler = new Handler(request =>
        {
            Assert.Equal(Key, request.Headers.Authorization!.Parameter);
            if (!first) return Reply(200, Valid);
            first = false;
            if (changeKey) credentials.SaveTextApiKey(OtherKey, Address);
            var limited = Reply(429, """{"error":{"code":"QuotaExceeded.TokensPerMinute"}}""");
            limited.Headers.RetryAfter = new(TimeSpan.Zero);
            return limited;
        });
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, credentials, http);
        if (changeKey)
        {
            var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(Configuration, "", ""));
            Assert.Contains("密钥已改变", failure.Message);
            Assert.Equal(1, handler.Count);
        }
        else
        {
            Assert.Equal("valid text", await client.CompleteAsync(Configuration, "", ""));
            Assert.Equal(2, handler.Count);
        }
        Assert.False(TextServiceHistory.For(credentials).HasPauses);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unreadable_or_locked_history_is_not_treated_as_an_unpaused_account(bool duringGuard)
    {
        var history = TextServiceHistory.For(credentials);
        var scope = TextServiceHistory.SavedScope(credentials, Address)!;
        var binding = history.Binding(scope, create: true);
        var saved = File.ReadAllBytes(HistoryFile);
        var stamp = File.GetLastWriteTimeUtc(HistoryFile);
        var handler = new Handler(_ => Reply(200, Valid));
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, credentials, http);
        if (!duringGuard)
        {
            using var locked = new FileStream(HistoryFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var rejected = await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(Configuration, "", ""));
            Assert.True(rejected.BlockedBeforeSend);
            Assert.Equal(TextServiceHistory.BindingStorageError, rejected.Message);
            Assert.False((await client.TestConnectionAsync(Configuration)).Success);
        }
        else
        {
            var context = new TextUsageContext(Guid.NewGuid(), "fixture")
            {
                BeforeSend = _ =>
                {
                    File.WriteAllBytes(HistoryFile, [1, 2, 3]);
                    File.SetLastWriteTimeUtc(HistoryFile, stamp);
                    return Task.CompletedTask;
                }
            };
            var rejected = await Assert.ThrowsAsync<GenerationFailureException>(() =>
                client.CompleteAsync(Configuration with { CredentialBinding = binding }, "", "",
                    TextUsagePurpose.MeetingQuestion, context, default));
            Assert.True(rejected.BlockedBeforeSend);
            Assert.Equal(TextServiceHistory.BindingStorageError, rejected.Message);
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(HistoryFile));
            File.WriteAllBytes(HistoryFile, saved);
            File.SetLastWriteTimeUtc(HistoryFile, stamp);
        }
        Assert.Equal(0, handler.Count);
        Assert.Equal("valid text", await client.CompleteAsync(Configuration, "", ""));
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task An_unwritable_cache_keeps_the_pause_in_memory_and_does_not_replay_inferences()
    {
        var calls = 0;
        var handler = new Handler(_ => ++calls == 1 ? Reply(200, Valid) : Reply(429, Quota));
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, credentials, http);
        Assert.Equal("valid text", await client.CompleteAsync(Configuration, "", ""));
        var original = File.GetAttributes(HistoryFile);
        File.SetAttributes(HistoryFile, original | FileAttributes.ReadOnly);
        try
        {
            var error = await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(Configuration, "", ""));
            Assert.Contains("仅本次运行有效", error.Message);
            await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(Configuration, "", ""));
            Assert.Equal(2, handler.Count);
            Assert.True(TextServiceHistory.For(credentials).SessionOnly);
        }
        finally { File.SetAttributes(HistoryFile, original); }
    }

    [Theory]
    [InlineData("""{"error":{"code":"insufficient_quota","usage":{"input_tokens":9,"output_tokens":4}}}""", 13)]
    [InlineData("""{"usage":null,"error":{"usage":{"total_tokens":13}}}""", 13)]
    [InlineData("""{"usage":{"total_tokens":15},"error":{"usage":{"total_tokens":13}}}""", 15)]
    public async Task Rejected_nested_usage_is_counted_once_and_never_replayed(string body, long total)
    {
        var usage = new ApiUsageStore(credentials.Paths);
        var handler = new Handler(_ => Reply(429, body));
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, credentials, http, usage);
        var failure = await Assert.ThrowsAsync<GenerationFailureException>(() => client.CompleteAsync(Configuration, "", ""));
        Assert.True(failure.Uncertain);
        var (report, history) = usage.GetSnapshot();
        Assert.Equal(total, Assert.Single(history).TotalTokens);
        Assert.Equal(total, report.Text[TextUsagePurpose.Other].TotalTokens);
        Assert.Equal(1, handler.Count);
    }

    [Theory]
    [InlineData("quota_exceeded", "tokens per minute exceeded")]
    [InlineData("quota_exceeded", "每秒请求次数超限")]
    public async Task A_short_token_window_never_locks_the_account(string code, string message)
    {
        int calls = 0;
        var handler = new Handler(_ =>
        {
            if (++calls > 1) return Reply(200, Valid);
            var response = Reply(429, JsonSerializer.Serialize(new { error = new { code, message } }));
            response.Headers.RetryAfter = new(TimeSpan.Zero);
            return response;
        });
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, credentials, http);
        Assert.Equal("valid text", await client.CompleteAsync(Configuration, "", ""));
        Assert.False(TextServiceHistory.For(credentials).HasPauses);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Saved_credentials_are_rechecked_after_the_last_before_send_guard()
    {
        var handler = new Handler(_ => Reply(200, Valid));
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, credentials, http);
        var bound = client.BindForGeneration(Configuration);
        Assert.NotNull(bound.CredentialBinding);
        Assert.Equal(JsonSerializer.Serialize(Configuration), JsonSerializer.Serialize(bound));
        var context = new TextUsageContext(Guid.NewGuid(), "test")
        {
            BeforeSend = _ =>
            {
                credentials.SaveTextApiKey(OtherKey, Address);
                return Task.CompletedTask;
            }
        };
        var blocked = await Assert.ThrowsAsync<GenerationFailureException>(() =>
            client.CompleteAsync(bound, "", "", TextUsagePurpose.MeetingWhole, context, CancellationToken.None));
        Assert.Contains("密钥已改变", blocked.Message);
        Assert.False(blocked.Uncertain);
        Assert.Equal(0, handler.Count);
        var other = client.BindForGeneration(Configuration);
        Assert.NotEqual(bound.CredentialBinding, other.CredentialBinding);
        credentials.SaveTextApiKey(Key, Address);
        var restored = TextServiceHistory.SavedBinding(new(credentials.Paths), Address);
        Assert.Equal(bound.CredentialBinding, restored);
        Assert.Equal("valid text", await client.CompleteAsync(bound, "", ""));
        Assert.Equal(1, handler.Count);
    }

    public void Dispose() => profile.Delete(recursive: true);
}
