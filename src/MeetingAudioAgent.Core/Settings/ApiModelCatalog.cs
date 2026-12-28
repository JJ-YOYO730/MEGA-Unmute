using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Core.Settings;

public sealed class ApiModelCatalogException(string message) : Exception(message);

public enum TextModelSource { Directory, Inference, ConnectionTest, Configured, Backup }
public sealed record TextModelChoice(string Id, TextModelSource Source, DateTimeOffset? ObservedUtc);
public sealed record TextModelDiscovery(IReadOnlyList<TextModelChoice> Models, string? DirectoryProblem);

/// <summary>Reads the model catalog using the credentials for the corresponding inference service.</summary>
public sealed class ApiModelCatalog(AppSettings settings, SettingsService credentials, HttpClient? httpClient = null)
{
    private const int PageSize = 50;
    private const int PageLimit = 32;
    private const int ResponseByteLimit = 4 * 1024 * 1024;
    private const string ChatSuffix = "/chat/completions";
    private const string DashScopeChatBase = "/compatible-mode/v1";
    private static readonly HttpClient SharedClient = new(MeetingAudioAgent.Core.Net.ApiHttp.CreateHandler(useCookies: false)) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient _http = httpClient ?? SharedClient;
    private enum CatalogKind { OpenAi, DashScopeSpeech, DashScopeText }

    public Task<IReadOnlyList<string>> ListSpeechModelsAsync(string baseUrl, string workspace, string? draftApiKey,
        CancellationToken cancellationToken = default)
    {
        Uri inference;
        try { inference = DashScopeClient.ResolveEndpoint(baseUrl?.Trim()); }
        catch (AsrConfigurationException)
        { throw new ApiModelCatalogException("请填写有效的 HTTPS 转写服务地址，再拉取模型。"); }

        var key = ReadKey(draftApiKey, () =>
        {
            if (!credentials.HasApiKey) return null;
            if (!IsSameSpeechEndpoint(settings.ApiBaseUrl, baseUrl) || workspace.Trim() != settings.Workspace.Trim())
                throw new ApiModelCatalogException("转写服务地址或工作空间已改变，请重新填写 API 密钥。");
            return credentials.LoadApiKey(baseUrl, workspace);
        });

        var path = inference.AbsolutePath.TrimEnd('/');
        var services = path.LastIndexOf("/services/", StringComparison.Ordinal);
        var catalog = new UriBuilder(inference) { Path = path[..(services >= 0 ? services : path.LastIndexOf('/'))] + "/models" }.Uri;
        return ReadAsync(catalog, key, workspace.Trim(), CatalogKind.DashScopeSpeech, cancellationToken);
    }

    public Task<IReadOnlyList<string>> ListTextModelsAsync(string baseUrl, string? draftApiKey,
        CancellationToken cancellationToken = default)
    {
        var (endpoint, key) = TextCredentials(baseUrl, draftApiKey);
        return ReadTextDirectoryAsync(endpoint, key, cancellationToken);
    }

    /// <summary>Discovery is GET-only. Local suggestions never supplement a non-empty live directory.</summary>
    public async Task<TextModelDiscovery> DiscoverTextModelsAsync(string baseUrl, string? draftApiKey,
        CancellationToken cancellationToken = default, DateTimeOffset? savedConnectionSuccess = null)
    {
        var (endpoint, key) = TextCredentials(baseUrl, draftApiKey);
        var scope = TextServiceHistory.Scope(endpoint, key);
        var modelAtStart = settings.TextApiModel;
        string problem;
        try
        {
            var models = await ReadTextDirectoryAsync(endpoint, key, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var fetched = DateTimeOffset.UtcNow;
            if (models.Count != 0)
                return new(models.Select(id => new TextModelChoice(id, TextModelSource.Directory, fetched)).ToArray(), null);
            problem = "服务返回的模型目录为空。";
        }
        catch (ApiModelCatalogException error) { problem = error.Message; }

        cancellationToken.ThrowIfCancellationRequested();
        var choices = new Dictionary<string, TextModelChoice>(StringComparer.Ordinal);
        var safeModel = ModelIdFilter(key);
        void Suggest(string? model, TextModelSource source, DateTimeOffset? observed = null)
        {
            if (model?.Trim() is not { } id || !safeModel(id)) return;
            if (!choices.TryGetValue(id, out var current) || observed > current.ObservedUtc)
                choices[id] = new(id, source, observed);
        }

        foreach (var observation in TextServiceHistory.For(credentials).KnownModels(scope))
            Suggest(observation.Model, observation.ConnectionTest ? TextModelSource.ConnectionTest : TextModelSource.Inference,
                observation.AtUtc);

        // Previous versions stored a connection-test stamp but did not scope the usage ledger to credentials.
        // Never infer account availability from that ledger or from a different saved key.
        if (TextServiceHistory.SavedScope(credentials, settings.TextApiBaseUrl) == scope)
        {
            if (savedConnectionSuccess is not null && string.IsNullOrWhiteSpace(draftApiKey) && settings.TextApiModel == modelAtStart)
                Suggest(modelAtStart, TextModelSource.ConnectionTest, savedConnectionSuccess);
            Suggest(settings.TextApiModel, TextModelSource.Configured);
            Suggest(settings.TextBackupModel, TextModelSource.Backup);
        }
        return new(choices.Values.OrderByDescending(c => c.ObservedUtc).ToArray(), problem);
    }

    private (Uri Endpoint, string Key) TextCredentials(string baseUrl, string? draftApiKey)
    {
        Uri inference;
        try { inference = TextApiEndpoint.Resolve(baseUrl); }
        catch (ArgumentException)
        { throw new ApiModelCatalogException("请填写有效的 HTTPS 纪要服务地址，再拉取模型。"); }

        return (inference, ReadKey(draftApiKey, () => credentials.LoadTextApiKey(baseUrl)));
    }

    private Task<IReadOnlyList<string>> ReadTextDirectoryAsync(Uri inference, string key, CancellationToken cancellationToken)
    {
        var path = inference.AbsolutePath[..^ChatSuffix.Length];
        if (IsDashScope(inference) && path.EndsWith(DashScopeChatBase, StringComparison.Ordinal))
        {
            var native = new UriBuilder(inference) { Path = path[..^DashScopeChatBase.Length] + "/api/v1/models" }.Uri;
            return ReadAsync(native, key, "", CatalogKind.DashScopeText, cancellationToken);
        }

        var catalog = new UriBuilder(inference) { Path = path + "/models" }.Uri;
        return ReadAsync(catalog, key, "", CatalogKind.OpenAi, cancellationToken);
    }

    public static bool IsSameSpeechEndpoint(string? savedUrl, string? currentUrl)
    {
        try { return DashScopeClient.ResolveEndpoint(savedUrl?.Trim()) == DashScopeClient.ResolveEndpoint(currentUrl?.Trim()); }
        catch (AsrConfigurationException) { return false; }
    }

    internal static bool IsSafeId(string id, string key) => ModelIdFilter(key)(id);

    private static Func<string, bool> ModelIdFilter(string key)
    {
        var escaped = Uri.EscapeDataString(key);
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(key));
        return id => id.Length is > 0 and <= 512 && !id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) &&
            !id.Contains(key, StringComparison.Ordinal) && !id.Contains(escaped, StringComparison.OrdinalIgnoreCase) &&
            !id.Contains(encoded, StringComparison.Ordinal);
    }

    private static string ReadKey(string? draftApiKey, Func<string?> loadSaved)
    {
        string? key;
        try { key = string.IsNullOrWhiteSpace(draftApiKey) ? loadSaved() : draftApiKey; }
        catch (Exception error) when (error is CryptographicException or IOException or UnauthorizedAccessException
            or JsonException or ArgumentException or InvalidOperationException)
        { throw new ApiModelCatalogException("请为当前服务地址重新填写 API 密钥，再拉取模型。"); }

        if (string.IsNullOrWhiteSpace(key))
            throw new ApiModelCatalogException("请填写 API 密钥，再拉取模型。");
        try { return SettingsService.ValidateTextApiKey(key); }
        catch (ArgumentException)
        { throw new ApiModelCatalogException("API 密钥须为单行英文字符，请检查粘贴内容。"); }
    }

    private async Task<IReadOnlyList<string>> ReadAsync(Uri endpoint, string key, string workspace, CatalogKind kind,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var models = new SortedSet<string>(StringComparer.Ordinal);
        var safeModel = ModelIdFilter(key);
        var filterDashScopeSpeech = kind == CatalogKind.DashScopeSpeech && IsDashScope(endpoint);
        var rowsRead = 0;
        try
        {
            for (var page = 1; page <= PageLimit; page++)
            {
                var url = kind == CatalogKind.OpenAi ? endpoint : new UriBuilder(endpoint)
                {
                    Query = FormattableString.Invariant(
                        $"capabilities={(kind == CatalogKind.DashScopeSpeech ? "ASR" : "TG&capabilities=Reasoning")}&page_no={page}&page_size={PageSize}")
                }.Uri;
                using var document = await GetPageAsync(url, key, workspace, timeout.Token).ConfigureAwait(false);
                var (rows, total, native) = ReadPage(document.RootElement, kind);
                foreach (var row in rows.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(native ? "model" : "id", out var value)
                        || value.ValueKind != JsonValueKind.String || value.GetString()?.Trim() is not { Length: > 0 and <= 512 } id
                        || !safeModel(id))
                        continue;
                    // The native ASR catalog also includes models with a different request or result format.
                    if (filterDashScopeSpeech &&
                        (!id.StartsWith("qwen-audio-", StringComparison.OrdinalIgnoreCase)
                         || !id.Contains("-asr-", StringComparison.OrdinalIgnoreCase)
                         || id.Contains("realtime", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    models.Add(id);
                }

                var count = rows.GetArrayLength();
                rowsRead += count;
                if (total is null || rowsRead >= total || count == 0) return models.ToArray();
            }
            throw new ApiModelCatalogException("服务返回的模型列表超过查询上限，可以手动输入模型 ID。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new ApiModelCatalogException("拉取模型超时，可以重试或手动输入模型 ID。"); }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        { throw new ApiModelCatalogException("服务返回的模型列表格式无法识别，可以手动输入模型 ID。"); }
        catch (Exception error) when (error is HttpRequestException or IOException)
        { throw new ApiModelCatalogException("未能读取模型列表，请检查服务地址和网络，或手动输入模型 ID。"); }
    }

    private async Task<JsonDocument> GetPageAsync(Uri url, string key, string workspace, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.Accept.ParseAdd("application/json");
        if (workspace.Length != 0)
        {
            if (workspace.Any(char.IsControl))
                throw new ApiModelCatalogException("请检查工作空间后再拉取模型。");
            request.Headers.Add("X-DashScope-WorkSpace", workspace);
        }
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if ((response.RequestMessage?.RequestUri is { } actual && actual != url) || status is >= 300 and < 400)
            throw new ApiModelCatalogException("模型列表地址发生重定向，请填写服务的最终 HTTPS 地址。");
        if (!response.IsSuccessStatusCode)
            throw new ApiModelCatalogException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => $"无法读取模型目录（HTTP {status}）。目录访问权限和推理权限可能不同，请检查密钥和目录权限。",
                HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented => $"该地址未提供模型列表（HTTP {status}），可以手动输入模型 ID。",
                _ => $"模型列表请求失败（HTTP {status}），可以重试或手动输入模型 ID。"
            });

        await response.Content.LoadIntoBufferAsync(ResponseByteLimit, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static (JsonElement Rows, int? Total, bool Native) ReadPage(JsonElement root, CatalogKind kind)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException();
        if (kind != CatalogKind.OpenAi && root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
            throw new ApiModelCatalogException("服务未返回可用的模型列表，请检查 API 密钥和权限，或手动输入模型 ID。");
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            return (data, null, false);
        if (kind != CatalogKind.OpenAi && root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Object
            && output.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
        {
            int? total = output.TryGetProperty("total", out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var size) ? size : null;
            return (models, total, true);
        }
        throw new InvalidDataException();
    }

    private static bool IsDashScope(Uri url) =>
        url.IdnHost is "dashscope.aliyuncs.com" or "dashscope-intl.aliyuncs.com" or "dashscope-us.aliyuncs.com"
        || url.IdnHost.EndsWith(".maas.aliyuncs.com", StringComparison.Ordinal);
}
