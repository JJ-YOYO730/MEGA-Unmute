using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Settings;
namespace MeetingAudioAgent.Core.Asr;

public sealed class AsrConfigurationException(string message) : Exception(message);
public sealed class DashScopeClient : IAsrClient, IDisposable
{
    private readonly AppSettings settings; private readonly SettingsService settingsService; private readonly HttpClient http; private readonly bool ownsHttp;
    internal bool IsConfigured => settingsService.SpeechConfigured(settings);
    public DashScopeClient(AppSettings settings, SettingsService settingsService, HttpClient? httpClient = null) { this.settings = settings; this.settingsService = settingsService; ownsHttp = httpClient is null; http = httpClient ?? new HttpClient(MeetingAudioAgent.Core.Net.ApiHttp.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan }; }
    public async Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default)
    {
        var (message, key) = await CreateRequestAsync(request, ct).ConfigureAwait(false);
        using (message) return await SendAsync(message, key, ct).ConfigureAwait(false);
    }

    internal async Task<AsrResponse?> TranscribeScheduledAsync(AsrRequest request,
        Func<Func<Task<AsrResponse>>, Task<AsrResponse?>> submit, CancellationToken ct, Action? beforeSend = null)
    {
        var (message, key) = await CreateRequestAsync(request, ct).ConfigureAwait(false);
        using (message) return await submit(() => SendAsync(message, key, ct, beforeSend)).ConfigureAwait(false);
    }

    private async Task<(HttpRequestMessage Message, string Key)> CreateRequestAsync(AsrRequest request, CancellationToken ct)
    {
        var endpoint = ResolveEndpoint(request.Configuration?.ApiBaseUrl ?? settings.ApiBaseUrl);
        var workspace = (request.Configuration?.Workspace ?? settings.Workspace).Trim();
        var key = ReadScopedKey(endpoint, workspace);
        var wave = WavePcm.Read(request.Chunk.WavPath); if (wave.SampleRate != 16000 || wave.Channels != 1 || wave.BitsPerSample != 16 || wave.SampleCount > 3840000) throw new InvalidDataException("请求音频必须为不超过 240 秒的单声道 16k PCM16 WAV");
        var bytes = await File.ReadAllBytesAsync(request.Chunk.WavPath, ct); if (bytes.Length > 10 * 1024 * 1024) throw new InvalidDataException("音频分片超过接口大小上限");
        var model = request.Configuration?.Model ?? settings.Model;
        var parameters = new Dictionary<string, object> { ["format"] = "wav", ["speaker_diarization_enabled"] = true };
        if (AsrVocabulary.Supports(model))
        {
            var words = AsrVocabulary.Clean(request.Configuration is null ? settings.AsrHotwords : request.Configuration.Hotwords);
            if (words.Length > 0) parameters["vocabulary"] = words.ToDictionary(word => word, _ => 4, StringComparer.Ordinal);
        }
        var body = new { model, input = new { messages = new[] { new { role = "user", content = new[] { new { type = "input_audio", input_audio = new { data = "data:audio/wav;base64," + Convert.ToBase64String(bytes) } } } } } }, parameters };
        var message = new HttpRequestMessage(HttpMethod.Post, endpoint);
        try
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            message.Headers.Add("X-DashScope-SSE", "disable");
            if (!string.IsNullOrWhiteSpace(workspace)) message.Headers.Add("X-DashScope-WorkSpace", workspace);
            message.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            return (message, key);
        }
        catch { message.Dispose(); throw; }
    }

    internal static Uri ResolveEndpoint(string? baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme != Uri.UriSchemeHttps
            || baseUri.UserInfo.Length != 0 || baseUri.Query.Length != 0 || baseUri.Fragment.Length != 0)
            throw new AsrConfigurationException("请配置有效的 HTTPS ASR 终端");
        return baseUri.AbsolutePath.TrimEnd('/').EndsWith("/generation", StringComparison.Ordinal)
            ? baseUri
            : new Uri(baseUri.GetLeftPart(UriPartial.Authority) + "/api/v1/services/aigc/multimodal-generation/generation");
    }

    private string ReadScopedKey(Uri endpoint, string workspace)
    {
        var current = settings.ApiBaseUrl;
        if (ResolveEndpoint(current) != endpoint || settings.Workspace.Trim() != workspace)
            throw new AsrConfigurationException("录音的语音服务地址或工作空间已变更，已阻止提交。请核对配置后重新转写。");
        try
        {
            return settingsService.LoadApiKey(current, workspace) ?? throw new AsrConfigurationException("尚未设置语音转写密钥。");
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or IOException or JsonException
            or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            throw new AsrConfigurationException("当前地址或工作空间的语音密钥不可用，请在设置中重新保存。");
        }
    }

    private async Task<AsrResponse> SendAsync(HttpRequestMessage message, string key, CancellationToken ct, Action? beforeSend = null)
    {
        var endpoint = message.RequestUri!;
        // The request can wait behind the pacer while the user changes credentials.
        var workspace = message.Headers.TryGetValues("X-DashScope-WorkSpace", out var scopes) ? scopes.Single() : "";
        if (ReadScopedKey(endpoint, workspace) != key)
            throw new AsrConfigurationException("等待发送期间语音密钥已变更，请核对后重试。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.RequestTimeoutSeconds, 1, 3600)));
        ct.ThrowIfCancellationRequested();
        beforeSend?.Invoke();
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.RequestMessage?.RequestUri is { } actual && (!actual.Host.Equals(endpoint.Host, StringComparison.OrdinalIgnoreCase) || actual.Port != endpoint.Port || actual.Scheme != "https")) throw new HttpRequestException("终端发生跨主机重定向，已停止");
        var received = await response.Content.ReadAsStringAsync(timeout.Token);
        var raw = RedactResponse(received, key); var wasRedacted = raw != received;
        string? requestId = null, usage = null; try { using var doc = JsonDocument.Parse(raw); if (doc.RootElement.TryGetProperty("request_id", out var id) && id.ValueKind == JsonValueKind.String) requestId = id.GetString(); if (doc.RootElement.TryGetProperty("usage", out var u)) usage = u.GetRawText(); } catch (JsonException) { }
        var retry = response.Headers.RetryAfter?.Delta; if (retry is null && response.Headers.RetryAfter?.Date is { } date) retry = date - DateTimeOffset.UtcNow;
        return new((int)response.StatusCode, raw, requestId, usage, retry, wasRedacted);
    }
    private static string RedactResponse(string raw, string key)
    {
        string Sanitize(string value) => Regex.Replace(value.Replace(key, "[REDACTED_API_KEY]", StringComparison.Ordinal), @"data:audio/[^;,\s]+;base64,[A-Za-z0-9+/=\s]*", "[REDACTED_AUDIO]", RegexOptions.IgnoreCase);
        var direct = Sanitize(raw);
        try
        {
            var node = JsonNode.Parse(direct); var changed = false;
            JsonNode? Visit(JsonNode? current)
            {
                if (current is JsonObject obj)
                {
                    foreach (var property in obj.ToArray())
                    {
                        var replacement = Visit(property.Value);
                        // A visited container is already attached; only assign newly redacted values.
                        if (!ReferenceEquals(replacement, property.Value)) obj[property.Key] = replacement;
                    }
                    return obj;
                }
                if (current is JsonArray array)
                {
                    for (var i = 0; i < array.Count; i++)
                    {
                        var original = array[i]; var replacement = Visit(original);
                        if (!ReferenceEquals(replacement, original)) array[i] = replacement;
                    }
                    return array;
                }
                if (current is JsonValue value && value.TryGetValue<string>(out var text)) { var safe = Sanitize(text); if (safe != text) { changed = true; return JsonValue.Create(safe); } }
                return current;
            }
            Visit(node); return changed ? node!.ToJsonString() : direct;
        }
        catch (JsonException) { return direct; }
    }
    public void Dispose() { if (ownsHttp) http.Dispose(); }
}

