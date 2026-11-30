using System.Globalization;
using System.Net;
using System.Text;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Tests;

public sealed class ApiModelCatalogTests : IDisposable
{
    private const string DraftKey = "fixture-draft-catalog-key";
    private const string SpeechKey = "fixture-saved-speech-key";
    private const string TextKey = "fixture-saved-text-key";
    private const string EmptyList = """{"data":[]}""";
    private readonly DirectoryInfo profile = Directory.CreateTempSubdirectory("unmute-model-catalog-tests-");
    private readonly SettingsService credentials;

    public ApiModelCatalogTests() => credentials = new(AppPaths.CreateDefault(profile.FullName));

    [Theory]
    [InlineData("https://text.invalid/v1/", "/v1/models")]
    [InlineData("https://text.invalid/proxy/api/v3/chat/completions/", "/proxy/api/v3/models")]
    public async Task Text_catalog_uses_the_draft_address_and_returns_unique_model_ids(string address, string expectedPath)
    {
        var handler = new Handler((request, _) =>
        {
            AssertRequest(request, "text.invalid", expectedPath, DraftKey);
            Assert.Equal("", request.RequestUri!.Query);
            return Task.FromResult(Reply("""
                {"data":[{"id":" zeta-v1 "},{"id":"alpha-2"},{"id":""},{"id":"alpha-2"}]}
                """));
        });
        using var http = new HttpClient(handler);
        var settings = new AppSettings { TextApiModel = "manual-model" };
        var catalog = new ApiModelCatalog(settings, credentials, http);

        Assert.Equal(["alpha-2", "zeta-v1"], await catalog.ListTextModelsAsync(address, DraftKey));
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal("manual-model", settings.TextApiModel);
        Assert.False(credentials.HasTextApiKey);
        Assert.False(credentials.HasApiKey);
    }

    [Fact]
    public async Task DashScope_catalog_reads_all_pages_and_lists_models_compatible_with_the_speech_transport()
    {
        const string firstPage = """
            {"success":true,"output":{"total":4,"page_no":1,"page_size":2,"models":[
              {"model":"qwen-audio-3.1-asr-flash","capabilities":["ASR"]},
              {"model":"paraformer-v2","capabilities":["ASR"]}
            ]}}
            """;
        const string secondPage = """
            {"success":true,"output":{"total":4,"page_no":2,"page_size":2,"models":[
              {"model":"qwen-audio-3.0-asr-flash","capabilities":["ASR"]},
              {"model":"qwen-audio-3.0-asr-flash-realtime","capabilities":["Realtime-ASR"]}
            ]}}
            """;
        var pages = new Queue<string>([firstPage, secondPage]);
        var pageNumber = 1;
        var handler = new Handler((request, _) =>
        {
            AssertRequest(request, "dashscope.aliyuncs.com", "/api/v1/models", DraftKey);
            Assert.Equal("workspace-fixture", Assert.Single(request.Headers.GetValues("X-DashScope-WorkSpace")));
            var query = ReadQuery(request.RequestUri!);
            Assert.Equal("ASR", query["capabilities"]);
            Assert.Equal(pageNumber.ToString(CultureInfo.InvariantCulture), query["page_no"]);
            Assert.Equal("50", query["page_size"]);
            pageNumber++;
            return Task.FromResult(Reply(pages.Dequeue()));
        });
        using var http = new HttpClient(handler);
        var catalog = new ApiModelCatalog(new AppSettings(), credentials, http);

        var models = await catalog.ListSpeechModelsAsync("https://dashscope.aliyuncs.com", "workspace-fixture", DraftKey);

        Assert.Equal(["qwen-audio-3.0-asr-flash", "qwen-audio-3.1-asr-flash"], models);
        Assert.Empty(pages);
        Assert.False(credentials.HasApiKey);
    }

    [Fact]
    public async Task Speech_gateway_catalog_preserves_the_proxy_prefix_and_custom_model_ids()
    {
        const string gateway = "https://speech.invalid/proxy/api/v1/services/aigc/multimodal-generation/generation";
        var handler = new Handler((request, _) =>
        {
            AssertRequest(request, "speech.invalid", "/proxy/api/v1/models", DraftKey);
            Assert.False(request.Headers.Contains("X-DashScope-WorkSpace"));
            return Task.FromResult(Reply("""{"data":[{"id":"internal-asr-model"}]}"""));
        });
        using var http = new HttpClient(handler);
        var catalog = new ApiModelCatalog(new AppSettings(), credentials, http);

        Assert.Equal("internal-asr-model", Assert.Single(await catalog.ListSpeechModelsAsync(gateway, "", DraftKey)));
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Saved_text_key_is_scoped_to_its_chat_endpoint_and_draft_key_is_not_persisted()
    {
        const string savedAddress = "https://text.invalid/v1";
        const string changedAddress = "https://text.invalid/other/v1";
        credentials.SaveTextApiKey(TextKey, savedAddress);
        credentials.SaveApiKey(SpeechKey);
        var calls = new Queue<(string Path, string Key)>([("/v1/models", TextKey), ("/other/v1/models", DraftKey)]);
        var handler = new Handler((request, _) =>
        {
            var (path, key) = calls.Dequeue();
            AssertRequest(request, "text.invalid", path, key);
            return Task.FromResult(Reply(EmptyList));
        });
        using var http = new HttpClient(handler);
        var catalog = new ApiModelCatalog(new AppSettings { TextApiBaseUrl = savedAddress }, credentials, http);

        Assert.Empty(await catalog.ListTextModelsAsync(savedAddress + "/chat/completions", null));
        await Assert.ThrowsAsync<ApiModelCatalogException>(() => catalog.ListTextModelsAsync(changedAddress, null));
        Assert.Equal(1, handler.RequestCount);
        Assert.Empty(await catalog.ListTextModelsAsync(changedAddress, DraftKey));

        Assert.Empty(calls);
        Assert.Equal(TextKey, credentials.LoadTextApiKey(savedAddress));
        Assert.Equal(SpeechKey, credentials.LoadApiKey());
    }

    [Fact]
    public async Task Saved_speech_key_is_reused_only_for_the_same_runtime_endpoint()
    {
        const string savedAddress = "https://speech.invalid";
        const string generation = "/api/v1/services/aigc/multimodal-generation/generation";
        credentials.SaveApiKey(SpeechKey);
        credentials.SaveTextApiKey(TextKey, "https://text.invalid/v1");
        var handler = new Handler((request, _) =>
        {
            AssertRequest(request, "speech.invalid", "/api/v1/models", SpeechKey);
            return Task.FromResult(Reply(EmptyList));
        });
        using var http = new HttpClient(handler);
        var catalog = new ApiModelCatalog(new AppSettings { ApiBaseUrl = savedAddress }, credentials, http);

        Assert.Empty(await catalog.ListSpeechModelsAsync(savedAddress + generation, "", null));
        await Assert.ThrowsAsync<ApiModelCatalogException>(() => catalog.ListSpeechModelsAsync("https://changed.invalid", "", null));
        await Assert.ThrowsAsync<ApiModelCatalogException>(() => catalog.ListSpeechModelsAsync(savedAddress + "/proxy" + generation, "", null));

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(SpeechKey, credentials.LoadApiKey());
    }

    [Theory]
    [InlineData("http://service.invalid/v1", false)]
    [InlineData("http://service.invalid", true)]
    [InlineData("https://service.invalid/v1?secret=fixture", false)]
    public async Task Invalid_address_is_rejected_before_sending_a_key(string address, bool speech)
    {
        var handler = new Handler((_, _) => throw new InvalidOperationException("Unexpected model request."));
        using var http = new HttpClient(handler);
        var catalog = new ApiModelCatalog(new AppSettings(), credentials, http);

        if (speech)
            await Assert.ThrowsAsync<ApiModelCatalogException>(() => catalog.ListSpeechModelsAsync(address, "", DraftKey));
        else
            await Assert.ThrowsAsync<ApiModelCatalogException>(() => catalog.ListTextModelsAsync(address, DraftKey));

        Assert.Equal(0, handler.RequestCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.OK)]
    public async Task Provider_errors_redirects_and_invalid_json_keep_raw_responses_out_of_user_errors(HttpStatusCode status)
    {
        const string rawMarker = "fixture-provider-private-response";
        var handler = new Handler((_, _) =>
        {
            var response = Reply($"{rawMarker} {DraftKey}", status);
            if (status == HttpStatusCode.Redirect)
                response.Headers.Location = new Uri("https://other.invalid/models");
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        var catalog = new ApiModelCatalog(new AppSettings(), credentials, http);

        var error = await Assert.ThrowsAsync<ApiModelCatalogException>(() =>
            catalog.ListTextModelsAsync("https://text.invalid/v1", DraftKey));

        Assert.DoesNotContain(rawMarker, error.ToString());
        Assert.DoesNotContain(DraftKey, error.ToString());
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Cancellation_interrupts_the_catalog_request()
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Reply(EmptyList);
        });
        using var http = new HttpClient(handler);
        var catalog = new ApiModelCatalog(new AppSettings(), credentials, http);

        var pending = catalog.ListTextModelsAsync("https://text.invalid/v1", DraftKey, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, handler.RequestCount);
    }

    private static void AssertRequest(HttpRequestMessage request, string host, string path, string key)
    {
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(Uri.UriSchemeHttps, request.RequestUri!.Scheme);
        Assert.Equal(host, request.RequestUri.Host);
        Assert.Equal(path, request.RequestUri.AbsolutePath);
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal(key, request.Headers.Authorization?.Parameter);
        Assert.Null(request.Content);
    }

    private static Dictionary<string, string> ReadQuery(Uri address) =>
        address.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Split('=', 2))
            .ToDictionary(parts => Uri.UnescapeDataString(parts[0]), parts => Uri.UnescapeDataString(parts[1]));

    private static HttpResponseMessage Reply(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return respond(request, cancellationToken);
        }
    }

    public void Dispose() => profile.Delete(recursive: true);
}
