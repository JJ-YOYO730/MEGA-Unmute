using System.Net;
using System.Text;
using System.Text.Json;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Tests;

public sealed class DashScopeClientTests : IDisposable
{
    private const string DummyKey = "dummy-asr-key-for-redaction-tests-987";
    private const string Audio = "data:audio/wav;base64,QUFBQUFBQUFB";
    private readonly string root = Path.Combine(Path.GetTempPath(), "dashscope-response-tests-" + Guid.NewGuid());

    [Fact]
    public async Task Native_vocabulary_uses_the_recording_snapshot_and_reports_invalid_batch_terms()
    {
        var imported = AsrVocabulary.Import("词条\r\n接口复测\r\nASC-9\r\n接口复测\r\n123456789012345六\r\n", ["ASC-9"], csv: true);
        Assert.Equal("接口复测", Assert.Single(imported.Added));
        Assert.Equal(2, imported.Duplicates.Count);
        Assert.Single(imported.Failed);
        var credentials = new SettingsService(new AppPaths(root));
        credentials.SaveApiKey(DummyKey);
        var wav = Path.Combine(root, "hotwords.wav");
        WavePcm.Write(wav, new(16000, 1, 16, new byte[32_000]));
        var handler = new ResponseHandler("{}", HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var settings = new AppSettings { ApiBaseUrl = "https://asr.invalid", AsrHotwords = ["后来修改"] };
        using var client = new DashScopeClient(settings, credentials, http);
        var chunk = new Chunk(Guid.NewGuid(), Guid.NewGuid(), 0, "fixture", wav, 0, 16000, 16000, "dummy-hash");
        var config = new ProcessingConfig(settings.ApiBaseUrl, "", "qwen-audio-3.1-asr-flash", "pcm") { Hotwords = imported.Added };

        await client.TranscribeAsync(new(chunk, config));
        using var native = JsonDocument.Parse(handler.RequestBody!);
        var word = Assert.Single(native.RootElement.GetProperty("parameters").GetProperty("vocabulary").EnumerateObject());
        Assert.Equal("接口复测", word.Name);
        Assert.Equal(4, word.Value.GetInt32());
        await client.TranscribeAsync(new(chunk, config with { Model = "fixture-unsupported" }));
        using var unsupported = JsonDocument.Parse(handler.RequestBody!);
        Assert.False(unsupported.RootElement.GetProperty("parameters").TryGetProperty("vocabulary", out _));
    }

    [Fact]
    public async Task Nested_sentence_response_without_sensitive_data_is_retained_verbatim()
    {
        const string raw = """
            {
              "request_id": "dummy-request-id",
              "output": {
                "sentences": [
                  { "text": "测试 alpha。", "speaker_id": 0,
                    "words": [
                      { "text": "测试", "speaker_id": 0, "begin_time": 0, "end_time": 100 },
                      { "text": "alpha", "speaker_id": 0, "begin_time": 100, "end_time": 250 }
                    ] },
                  { "text": "第二句。", "speaker_id": 1,
                    "words": [ { "text": "第二句", "speaker_id": 1, "begin_time": 300, "end_time": 500 } ] }
                ],
                "metadata": { "nested": [ null, true, 1.00e+2, [], {} ] }
              },
              "usage": { "input_tokens": 123, "output_tokens": 45, "duration": 240 }
            }
            """;

        var response = await TranscribeAsync(raw, seconds: 240);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(raw, response.RawJson);
        Assert.False(response.WasRedacted);
        Assert.Equal("dummy-request-id", response.RequestId);
        Assert.Equal("{ \"input_tokens\": 123, \"output_tokens\": 45, \"duration\": 240 }", response.UsageJson);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sensitive_strings_in_nested_objects_and_arrays_are_redacted(bool escaped)
    {
        var key = escaped ? "\\u0064" + DummyKey[1..] : DummyKey;
        var audio = escaped ? "d\\u0061ta:audio\\/wav;base64,QUFBQUFBQUFB" : Audio;
        var raw = $$"""
            {
              "request_id": "dummy-request-id",
              "message": "prefix {{key}} suffix",
              "output": {
                "sentences": [ {
                  "text": "{{key}}",
                  "words": [ { "text": "keep text", "echo": "{{key}}", "audio": "{{audio}}", "speaker_id": 1 } ]
                } ],
                "metadata": [ "{{key}}", "{{audio}}", { "deeper": [ { "key": "{{key}}", "audio": "{{audio}}" } ] }, null, 42, true, [], {} ]
              },
              "usage": { "duration": 1 }
            }
            """;

        var response = await TranscribeAsync(raw);

        Assert.True(response.WasRedacted);
        Assert.DoesNotContain(DummyKey, response.RawJson);
        Assert.DoesNotContain("QUFBQUFBQUFB", response.RawJson);
        using var json = JsonDocument.Parse(response.RawJson);
        var top = json.RootElement;
        Assert.Equal("prefix [REDACTED_API_KEY] suffix", top.GetProperty("message").GetString());
        var output = top.GetProperty("output");
        var sentence = output.GetProperty("sentences")[0];
        Assert.Equal("[REDACTED_API_KEY]", sentence.GetProperty("text").GetString());
        var word = sentence.GetProperty("words")[0];
        Assert.Equal("keep text", word.GetProperty("text").GetString());
        Assert.Equal(1, word.GetProperty("speaker_id").GetInt32());
        Assert.Equal("[REDACTED_API_KEY]", word.GetProperty("echo").GetString());
        Assert.Equal("[REDACTED_AUDIO]", word.GetProperty("audio").GetString());
        var metadata = output.GetProperty("metadata");
        Assert.Equal(8, metadata.GetArrayLength());
        Assert.Equal("[REDACTED_API_KEY]", metadata[0].GetString());
        Assert.Equal("[REDACTED_AUDIO]", metadata[1].GetString());
        var deeper = metadata[2].GetProperty("deeper")[0];
        Assert.Equal("[REDACTED_API_KEY]", deeper.GetProperty("key").GetString());
        Assert.Equal("[REDACTED_AUDIO]", deeper.GetProperty("audio").GetString());
        Assert.Equal(JsonValueKind.Null, metadata[3].ValueKind);
        Assert.Equal(42, metadata[4].GetInt32());
        Assert.True(metadata[5].GetBoolean());
        Assert.Equal(0, metadata[6].GetArrayLength());
        Assert.Empty(metadata[7].EnumerateObject());
        Assert.Equal("dummy-request-id", response.RequestId);
        using var usage = JsonDocument.Parse(response.UsageJson!);
        Assert.Equal(1, usage.RootElement.GetProperty("duration").GetInt32());
    }

    [Fact]
    public async Task Non_json_error_response_still_redacts_sensitive_strings()
    {
        var response = await TranscribeAsync($"service error: {DummyKey}; audio={Audio}", status: HttpStatusCode.BadRequest);

        Assert.Equal(400, response.StatusCode);
        Assert.Equal("service error: [REDACTED_API_KEY]; audio=[REDACTED_AUDIO]", response.RawJson);
        Assert.True(response.WasRedacted);
        Assert.Null(response.RequestId);
        Assert.Null(response.UsageJson);
    }

    private async Task<AsrResponse> TranscribeAsync(string raw, int seconds = 1, HttpStatusCode status = HttpStatusCode.OK)
    {
        var paths = AppPaths.CreateDefault(root);
        var credentials = new SettingsService(paths);
        credentials.SaveApiKey(DummyKey);
        var wav = Path.Combine(root, "fixture.wav");
        WavePcm.Write(wav, new(16000, 1, 16, new byte[16000 * seconds * 2]));
        var handler = new ResponseHandler(raw, status);
        using var http = new HttpClient(handler);
        using var client = new DashScopeClient(new() { ApiBaseUrl = "https://asr.invalid" }, credentials, http);
        var chunk = new Chunk(Guid.NewGuid(), Guid.NewGuid(), 0, "fixture", wav, 0, 16000 * seconds, 16000, "dummy-hash");

        var response = await client.TranscribeAsync(new(chunk));

        Assert.Equal(1, handler.Count);
        return response;
    }

    private sealed class ResponseHandler(string raw, HttpStatusCode status) : HttpMessageHandler
    {
        public int Count { get; private set; }
        public string? RequestBody { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Count++;
            Assert.Equal("asr.invalid", request.RequestUri!.Host);
            Assert.Equal(DummyKey, request.Headers.Authorization!.Parameter);
            RequestBody = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(status) { Content = new StringContent(raw, Encoding.UTF8, "application/json") };
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    [Theory]
    [InlineData("address")]
    [InlineData("workspace")]
    [InlineData("key")]
    [InlineData("removed")]
    [InlineData("unchanged")]
    public async Task Scheduled_request_rechecks_scope_before_recording_an_attempt(string change)
    {
        var paths = new AppPaths(root);
        var service = new SettingsService(paths);
        var settings = new AppSettings { ApiBaseUrl = "https://asr.invalid", Workspace = "original" };
        service.Save(settings);
        service.SaveApiKey(DummyKey);
        var wav = Path.Combine(root, "pending.wav");
        WavePcm.Write(wav, new(16000, 1, 16, new byte[32_000]));
        var handler = new ResponseHandler("{}", HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        using var client = new DashScopeClient(settings, service, http);
        var chunk = new Chunk(Guid.NewGuid(), Guid.NewGuid(), 0, "fixture", wav, 0, 16000, 16000, "dummy-hash");
        var attempts = 0;
        async Task<AsrResponse?> WaitThenSend(Func<Task<AsrResponse>> send)
        {
            if (change == "address") settings.ApiBaseUrl = "https://new.invalid";
            if (change == "workspace") settings.Workspace = "new";
            if (change == "key") service.SaveApiKey(DummyKey + "-new");
            if (change == "removed") File.Delete(paths.CredentialPath);
            return await send();
        }

        Task<AsrResponse?> Dispatch() => client.TranscribeScheduledAsync(new(chunk, null), WaitThenSend, default, () =>
        {
            Assert.Equal(0, handler.Count);
            attempts++;
        });
        if (change == "unchanged") Assert.NotNull(await Dispatch());
        else await Assert.ThrowsAsync<AsrConfigurationException>(Dispatch);
        Assert.Equal(change == "unchanged" ? 1 : 0, attempts);
        Assert.Equal(attempts, handler.Count);
    }
}
