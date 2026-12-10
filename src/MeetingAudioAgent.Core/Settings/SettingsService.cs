using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace MeetingAudioAgent.Core.Settings;

public sealed class SettingsService(AppPaths paths)
{
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    public AppPaths Paths { get; } = paths;
    private AppSettings LoadSaved() => File.Exists(Paths.SettingsPath) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Paths.SettingsPath)) ?? new() : new();
    public AppSettings Load()
    {
        var settings = LoadSaved();
        if (settings.TextRequestTimeoutSeconds == 180) settings.TextRequestTimeoutSeconds = 600;
        return settings;
    }
    public void Save(AppSettings settings) { Paths.EnsureDirectories(); AtomicFile.WriteAllText(Paths.SettingsPath, JsonSerializer.Serialize(settings, IndentedJson)); }
    public void SaveApiKey(string apiKey) { ArgumentException.ThrowIfNullOrWhiteSpace(apiKey); Paths.EnsureDirectories(); var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(apiKey.Trim()), null, DataProtectionScope.CurrentUser); AtomicFile.WriteAllBytes(Paths.CredentialPath, bytes); }
    public string? LoadApiKey() => File.Exists(Paths.CredentialPath) ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(Paths.CredentialPath), null, DataProtectionScope.CurrentUser)) : null;
    public void DeleteApiKey() { if (File.Exists(Paths.CredentialPath)) File.Delete(Paths.CredentialPath); }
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
