using MeetingAudioAgent.Core.Asr;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace MeetingAudioAgent.Core.Settings;

public sealed class SettingsService(AppPaths paths)
{
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    public AppPaths Paths { get; } = paths;
    public AppSettings Load()
    {
        if (!File.Exists(Paths.SettingsPath))
            return new AppSettings { AutoProcessNewRecordings = true, AutoGenerateMinutes = true, ArchiveImportedAudio = true };

        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Paths.SettingsPath)) ?? new();
        if (settings.TextRequestTimeoutSeconds == 180) settings.TextRequestTimeoutSeconds = 600;
        return settings;
    }
    private static readonly object SpeechCredentialLock = new();
    private const string BoundSpeechPrefix = "\0UnmuteSpeech/1\n";
    // A null endpoint is the original DPAPI-only format. It must have a saved destination.
    private sealed record SpeechCredential(string Key, string? Endpoint, string Workspace);

    public void Save(AppSettings settings)
    {
        Paths.EnsureDirectories();
        lock (SpeechCredentialLock)
        {
            // Bind an old, bare DPAPI credential to its original service before changing the
            // persisted destination. A failed save can then never pair two different services.
            if (HasApiKey)
            {
                var previous = Load();
                if ((!string.Equals(previous.ApiBaseUrl, settings.ApiBaseUrl, StringComparison.Ordinal)
                    || !string.Equals(previous.Workspace, settings.Workspace, StringComparison.Ordinal))
                    && ReadSpeechCredential() is { } legacy && string.IsNullOrEmpty(legacy.Endpoint))
                {
                    if (!string.IsNullOrWhiteSpace(previous.ApiBaseUrl))
                        SaveApiKey(legacy.Key, previous.ApiBaseUrl, previous.Workspace);
                    else if (legacy.Endpoint is null || File.Exists(Paths.SettingsPath))
                        throw ChangedSpeechService();
                    else if (!string.IsNullOrWhiteSpace(settings.ApiBaseUrl))
                        SaveApiKey(legacy.Key, settings.ApiBaseUrl, settings.Workspace);
                }
            }
            AtomicFile.WriteAllText(Paths.SettingsPath, JsonSerializer.Serialize(settings, IndentedJson));
        }
    }

    // Replacing an unreadable/migrated key must not require decrypting it. Publish the
    // scoped credential first. A crash between the two files then fails closed.
    public void SaveWithSpeechApiKey(AppSettings settings, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiBaseUrl)) throw ChangedSpeechService();
        var json = JsonSerializer.Serialize(settings, IndentedJson);
        lock (SpeechCredentialLock)
        {
            var prior = HasApiKey ? File.ReadAllBytes(Paths.CredentialPath) : null;
            SaveApiKey(apiKey, settings.ApiBaseUrl, settings.Workspace);
            try { AtomicFile.WriteAllText(Paths.SettingsPath, json); }
            catch
            {
                if (prior is null) DeleteApiKey();
                else AtomicFile.WriteAllBytes(Paths.CredentialPath, prior);
                throw;
            }
        }
    }

    public void SaveApiKey(string apiKey)
    {
        var saved = Load();
        SaveApiKey(apiKey, saved.ApiBaseUrl, saved.Workspace);
    }

    public void SaveApiKey(string apiKey, string baseUrl, string workspace)
    {
        var key = ValidateSpeechApiKey(apiKey);
        var endpoint = string.IsNullOrWhiteSpace(baseUrl) ? "" : DashScopeClient.ResolveEndpoint(baseUrl).AbsoluteUri;
        var credential = new SpeechCredential(key, endpoint, workspace.Trim());
        lock (SpeechCredentialLock)
        {
            Paths.EnsureDirectories();
            var bytes = Encoding.UTF8.GetBytes(BoundSpeechPrefix + JsonSerializer.Serialize(credential));
            try { AtomicFile.WriteAllBytes(Paths.CredentialPath, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    public static string ValidateSpeechApiKey(string? value)
    {
        var key = value?.Trim();
        if (string.IsNullOrEmpty(key) || key.Any(c => c <= 0x20 || c >= 0x7f))
            throw new ArgumentException("语音转写密钥须为单行英文字符，请检查粘贴内容。");
        return key;
    }

    private SpeechCredential? ReadSpeechCredential()
    {
        if (!HasApiKey) return null;
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(Paths.CredentialPath), null, DataProtectionScope.CurrentUser);
        try
        {
            var clear = Encoding.UTF8.GetString(bytes);
            return clear.StartsWith(BoundSpeechPrefix, StringComparison.Ordinal)
                ? JsonSerializer.Deserialize<SpeechCredential>(clear[BoundSpeechPrefix.Length..])
                : new SpeechCredential(clear, null, "");
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public string? LoadApiKey(string? expectedBaseUrl = null, string? workspace = null) =>
        ReadApiKey(expectedBaseUrl, workspace, bindIfUnconfigured: true);

    private string? ReadApiKey(string? expectedBaseUrl, string? workspace, bool bindIfUnconfigured)
    {
        lock (SpeechCredentialLock)
        {
            var saved = ReadSpeechCredential();
            if (saved is null || expectedBaseUrl is null) return saved?.Key;
            var expected = DashScopeClient.ResolveEndpoint(expectedBaseUrl).AbsoluteUri;
            var scope = workspace?.Trim() ?? "";
            if (string.IsNullOrEmpty(saved.Endpoint))
            {
                // An older installation saved only the key. Use the persisted configuration,
                // never the address from an old recording or an unsaved settings form.
                if (File.Exists(Paths.SettingsPath))
                {
                    var previous = Load();
                    if (!ApiModelCatalog.IsSameSpeechEndpoint(previous.ApiBaseUrl, expectedBaseUrl)
                        || previous.Workspace.Trim() != scope) throw ChangedSpeechService();
                }
                else if (saved.Endpoint is null) throw ChangedSpeechService();
                else if (bindIfUnconfigured) SaveApiKey(saved.Key, expectedBaseUrl, scope);
            }
            else if (saved.Endpoint != expected || saved.Workspace != scope) throw ChangedSpeechService();
            return ValidateSpeechApiKey(saved.Key);
        }
    }

    private static InvalidOperationException ChangedSpeechService() =>
        new("语音服务地址或工作空间已改变，请为当前配置重新填写 API 密钥。");

    public bool HasMatchingSpeechKey(AppSettings settings)
    {
        if (!HasApiKey || string.IsNullOrWhiteSpace(settings.ApiBaseUrl)) return false;
        try { return !string.IsNullOrWhiteSpace(ReadApiKey(settings.ApiBaseUrl, settings.Workspace, bindIfUnconfigured: false)); }
        catch (Exception ex) when (ex is AsrConfigurationException or IOException or InvalidOperationException
            or CryptographicException or JsonException or ArgumentException or UnauthorizedAccessException) { return false; }
    }

    public void DeleteApiKey() { lock (SpeechCredentialLock) if (HasApiKey) File.Delete(Paths.CredentialPath); }
    public bool HasApiKey => File.Exists(Paths.CredentialPath);

    // Binding a text credential to its endpoint prevents a changed address receiving an old key.
    private sealed record TextCredential(string ApiKey, string Endpoint);
    public void SaveTextApiKey(string apiKey, string baseUrl)
    {
        apiKey = ValidateTextApiKey(apiKey);
        var endpoint = TextProcessing.TextApiEndpoint.Resolve(baseUrl).AbsoluteUri;
        Paths.EnsureDirectories();
        var clear = JsonSerializer.SerializeToUtf8Bytes(new TextCredential(apiKey.Trim(), endpoint));
        try
        {
            AtomicFile.WriteAllBytes(Paths.TextCredentialPath,
                ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser));
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
    public string? LoadTextApiKey(string? expectedBaseUrl = null)
    {
        if (!HasTextApiKey) return null;
        var clear = ProtectedData.Unprotect(File.ReadAllBytes(Paths.TextCredentialPath), null, DataProtectionScope.CurrentUser);
        try
        {
            var credential = JsonSerializer.Deserialize<TextCredential>(clear);
            if (credential is null) return null;
            if (expectedBaseUrl is not null && !StringComparer.Ordinal.Equals(credential.Endpoint,
                    TextProcessing.TextApiEndpoint.Resolve(expectedBaseUrl).AbsoluteUri))
                throw new InvalidOperationException("文字整理服务地址已改变，请为当前地址重新填写 API Key");
            return credential.ApiKey;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
    public bool HasMatchingTextKey(string baseUrl)
    {
        if (!HasTextApiKey || string.IsNullOrWhiteSpace(baseUrl)) return false;
        try { return !string.IsNullOrWhiteSpace(LoadTextApiKey(baseUrl)); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or CryptographicException
            or JsonException or ArgumentException or UnauthorizedAccessException) { return false; }
    }

    public bool SpeechConfigured(AppSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.Model) && HasMatchingSpeechKey(settings);
    public bool TextConfigured(AppSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.TextApiModel) && HasMatchingTextKey(settings.TextApiBaseUrl);

    // Cache only booleans for UI refreshes, never credentials. Submission always revalidates both services.
    private (string Key, bool Speech, bool Text)? statusCache;
    public AutomaticProcessing AutomaticState(AppSettings settings, bool paused, bool readOnly = false)
    {
        if (readOnly) return AutomaticProcessing.Describe(settings, false, false, paused, true);
        static long Stamp(string path)
        {
            try { return File.GetLastWriteTimeUtc(path).Ticks; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
        }
        var key = string.Join("\n", settings.ApiBaseUrl, settings.Workspace, settings.Model, settings.TextApiBaseUrl,
            settings.TextApiModel, Stamp(Paths.CredentialPath), Stamp(Paths.TextCredentialPath), Stamp(Paths.SettingsPath));
        if (statusCache is not { } status || status.Key != key)
        {
            status = (key, SpeechConfigured(settings), TextConfigured(settings));
            statusCache = status;
        }
        return AutomaticProcessing.Describe(settings, status.Speech, status.Text, paused);
    }

    public void DeleteTextApiKey() { if (HasTextApiKey) File.Delete(Paths.TextCredentialPath); }
    public bool HasTextApiKey => File.Exists(Paths.TextCredentialPath);
    public static string ValidateTextApiKey(string? value)
    {
        var key = value?.Trim();
        if (string.IsNullOrEmpty(key) || key.Any(c => c <= 0x20 || c >= 0x7f))
            throw new ArgumentException("文字服务密钥须为单行英文字符，请检查粘贴内容（密钥不会回显）");
        return key;
    }
}
