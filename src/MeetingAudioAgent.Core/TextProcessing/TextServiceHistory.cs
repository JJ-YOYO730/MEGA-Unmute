using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Core.TextProcessing;

internal sealed record TextServicePause(DateTimeOffset AtUtc, int HttpStatus, bool PaymentRequired, string ResetHint)
{
    internal string Description => (PaymentRequired ? "文字服务额度不足，可能欠费或余额不足" : "文字服务额度已用尽") +
        $"（HTTP {HttpStatus}）{ResetHint}。当前服务与密钥已暂停新请求。请在额度或余额恢复后，到设置 → 纪要 → 恢复文字请求，再手动重试失败项。";
}

internal sealed record TextModelObservation(string Model, DateTimeOffset AtUtc, bool ConnectionTest);

/// <summary>
/// An inference observation requires validated text, not a catalog entry, a 2xx response or a token count.
/// No prompt, reply, account name, URL or credential is saved. Protect even the scope digest with DPAPI.
/// </summary>
internal sealed class TextServiceHistory
{
    private sealed record Profile(string Scope, TextServicePause? Pause, TextModelObservation[] Models)
    {
        // Only this opaque random identifier is allowed outside the DPAPI store. Neither
        // the credential nor a deterministic digest is included in jobs or request keys.
        public Guid? Binding { get; init; }
    }
    private static readonly ConditionalWeakTable<SettingsService, TextServiceHistory> Instances = new();
    private static readonly object Gate = new();
    private readonly string path;
    private Profile[] profiles = [];
    private DateTime? lastWrite;
    private bool readFailed;
    internal const string BindingStorageError = "无法安全读取或保存文字服务的账号记录，已停止发送。请检查数据目录权限、磁盘空间和 Windows 登录账号后重试。";
    internal bool SessionOnly { get; private set; }

    private TextServiceHistory(SettingsService settings) =>
        path = Path.Combine(settings.Paths.DataRoot, "text-service-status.dpapi");

    internal static TextServiceHistory For(SettingsService settings) => Instances.GetValue(settings, static s => new(s));

    internal static string Scope(Uri endpoint, string key)
    {
        var bytes = Encoding.UTF8.GetBytes(endpoint.AbsoluteUri + "\0" + key);
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static string? SavedScope(SettingsService credentials, string address)
    {
        try
        {
            var endpoint = TextApiEndpoint.Resolve(address);
            return credentials.LoadTextApiKey(address) is { Length: > 0 } key ? Scope(endpoint, key) : null;
        }
        catch (Exception ex) when (StorageFailure(ex) || ex is InvalidOperationException or ArgumentException) { return null; }
    }

    internal Guid? Binding(string scope, bool create = false)
    {
        if (create) return TryCapture(scope, out var id) ? id : throw new InvalidOperationException(BindingStorageError);
        lock (Gate)
        {
            var profile = Read(scope);
            return readFailed ? null : profile.Binding;
        }
    }

    // A cached timestamp is sufficient for display only. A file may have become
    // locked or unreadable without changing its timestamp since the previous read.
    internal bool TryCapture(string scope, out Guid binding)
    {
        lock (Gate)
        {
            binding = default;
            var profile = Read(scope, verifyStorage: true);
            if (readFailed) return false;
            var id = profile.Binding ?? Guid.NewGuid();
            if (profile.Binding is null && !Save(profile with { Binding = id }, requireDurable: true)) return false;
            binding = id;
            return true;
        }
    }

    internal bool TryReadForSend(string scope, out Guid? binding, out TextServicePause? pause)
    {
        lock (Gate)
        {
            var current = Read(scope, verifyStorage: true);
            binding = current.Binding;
            pause = current.Pause;
            return !readFailed;
        }
    }

    internal static Guid? SavedBinding(SettingsService settings, string address, bool create = false) =>
        SavedScope(settings, address) is { } scope ? For(settings).Binding(scope, create) : null;

    internal TextServicePause? Paused(string scope) { lock (Gate) return Read(scope).Pause; }
    internal IReadOnlyList<TextModelObservation> KnownModels(string scope) { lock (Gate) return Read(scope).Models; }

    internal bool HasPauses
    {
        get { lock (Gate) { Refresh(); return profiles.Any(p => p.Pause is not null); } }
    }

    internal void Pause(string scope, TextServicePause pause)
    {
        lock (Gate) Save(Read(scope) with { Pause = pause });
    }

    internal bool Resume(string scope, TextServicePause expected)
    {
        lock (Gate)
        {
            var current = Read(scope);
            if (current.Pause != expected) return false;
            Save(current with { Pause = null });
            return true;
        }
    }

    internal void Observe(string scope, string? model, bool isTest, DateTimeOffset startedUtc)
    {
        lock (Gate)
        {
            var current = Read(scope);
            var models = model is null ? current.Models : current.Models.Where(x => x.Model != model)
                .Prepend(new(model, DateTimeOffset.UtcNow, isTest)).Take(32).ToArray();
            // A late response from an earlier request cannot undo a newer rejection.
            var resume = isTest && current.Pause is { } pause && pause.AtUtc <= startedUtc;
            Save(current with { Models = models, Pause = resume ? null : current.Pause });
        }
    }

    private Profile Read(string scope, bool verifyStorage = false)
    {
        Refresh(verifyStorage);
        return profiles.FirstOrDefault(x => x.Scope == scope) ?? new(scope, null, []);
    }

    private void Refresh(bool verifyStorage = false)
    {
        try
        {
            var stamp = File.GetLastWriteTimeUtc(path);
            if (!verifyStorage && !readFailed && stamp == lastWrite) return;
            Profile[] restored;
            try
            {
                var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
                try
                {
                    restored = JsonSerializer.Deserialize<Profile[]>(bytes) ?? throw new JsonException();
                    if (restored.Any(p => p?.Models is null || string.IsNullOrEmpty(p.Scope) || p.Models.Any(m => m is null))
                        || restored.DistinctBy(p => p.Scope).Count() != restored.Length)
                        throw new JsonException();
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Only an actual missing file permits initialization. File.Exists also returns
                // false on access errors, which must not trigger replacement of the old store.
                restored = [];
            }
            if (SessionOnly)
            {
                // A rejection observed while storage was locked must still stop new requests.
                var byScope = restored.ToDictionary(p => p.Scope, StringComparer.Ordinal);
                foreach (var old in profiles.Where(p => p.Pause is not null))
                {
                    var saved = byScope.GetValueOrDefault(old.Scope) ?? new(old.Scope, null, []);
                    if (saved.Pause is null || saved.Pause.AtUtc < old.Pause!.AtUtc)
                        byScope[old.Scope] = saved with { Pause = old.Pause };
                }
                restored = byScope.Values.ToArray();
            }
            profiles = restored;
            lastWrite = stamp;
            readFailed = false;
        }
        catch (Exception ex) when (StorageFailure(ex))
        {
            // Do not advance lastWrite. A temporary lock must be retried even if the
            // file has not changed, and no fallback cache may overwrite unread data.
            readFailed = true;
            SessionOnly = true;
        }
    }

    private bool Save(Profile profile, bool requireDurable = false)
    {
        var updated = profiles.Where(x => x.Scope != profile.Scope).Prepend(profile)
            .Where((x, index) => index < 32 || x.Pause is not null || x.Binding is not null).ToArray();
        if (!readFailed)
        {
            try
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(updated);
                try { AtomicFile.WriteAllBytes(path, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser)); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
                lastWrite = File.GetLastWriteTimeUtc(path);
                profiles = updated;
                SessionOnly = false;
                return true;
            }
            catch (Exception ex) when (StorageFailure(ex)) { }
        }
        SessionOnly = true;
        if (!requireDurable) profiles = updated;
        return false;
    }

    private static bool StorageFailure(Exception error) =>
        error is CryptographicException or IOException or UnauthorizedAccessException or JsonException;
}
