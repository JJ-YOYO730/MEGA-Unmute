using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MeetingAudioAgent.Core.Calendar;

public sealed class CalendarStore(string dataRoot)
{
    public string DirectoryPath { get; } = Path.Combine(dataRoot, "calendar");
    private string ConfigurationPath => Path.Combine(DirectoryPath, "settings.dpapi");
    public string SnapshotPath => Path.Combine(DirectoryPath, "snapshot.dpapi");

    public CalendarConfiguration ReadConfiguration() => Read<CalendarConfiguration>(ConfigurationPath) ?? new();
    public CalendarSnapshot ReadSnapshot(CalendarConfiguration? configuration = null)
    {
        SavedSnapshot? saved;
        try { saved = Read<SavedSnapshot>(SnapshotPath); }
        catch (Exception error) when (error is CryptographicException or JsonException) { return CalendarSnapshot.Empty; }
        if (saved?.Snapshot is not { } snapshot || saved.Accounts is not { } identities) return CalendarSnapshot.Empty;
        var active = AccountIdentities(configuration ?? ReadConfiguration());
        bool Matches(CalendarProvider provider) => active.TryGetValue(provider, out var current)
            && identities.TryGetValue(provider, out var previous) && current == previous;
        return new((snapshot.Events ?? []).Where(item => Matches(item.Provider)).ToArray(),
            (snapshot.Providers ?? []).Where(item => Matches(item.Provider)).ToArray(),
            (snapshot.Copies ?? []).Where(item => Matches(item.Source) && Matches(item.Target)).ToArray());
    }

    public FileStream? TryAcquire()
    {
        Directory.CreateDirectory(DirectoryPath);
        try { return new FileStream(Path.Combine(DirectoryPath, "sync.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
        catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33) { return null; }
    }

    /// <summary>Call under the same lease used for synchronization.</summary>
    public CalendarConfiguration SaveConfiguration(CalendarConfiguration draft)
    {
        CalendarConfiguration previous;
        try { previous = ReadConfiguration(); }
        catch (Exception error) when (error is CryptographicException or JsonException) { previous = new(); }
        var configuration = Normalize(draft, previous);
        Write(ConfigurationPath, configuration);
        return configuration;
    }

    public void SaveSnapshot(CalendarSnapshot snapshot, CalendarConfiguration? configuration = null) =>
        Write(SnapshotPath, new SavedSnapshot(AccountIdentities(configuration ?? ReadConfiguration()), snapshot));

    private static Dictionary<CalendarProvider, string> AccountIdentities(CalendarConfiguration configuration) =>
        (configuration.Accounts ?? []).ToDictionary(account => account.Provider, account => Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(account.CalendarUrl.TrimEnd('/') + "\n" + account.UserName))));

    private sealed record SavedSnapshot(Dictionary<CalendarProvider, string> Accounts, CalendarSnapshot Snapshot);

    private static CalendarConfiguration Normalize(CalendarConfiguration draft, CalendarConfiguration previous)
    {
        var accounts = new List<CalendarAccount>();
        var providers = new HashSet<CalendarProvider>();
        foreach (var row in draft.Accounts ?? [])
        {
            if (!Enum.IsDefined(row.Provider) || !providers.Add(row.Provider))
                throw new InvalidOperationException("每个平台只能配置一个日历账户。");
            var url = row.CalendarUrl?.Trim() ?? "";
            var name = row.UserName?.Trim() ?? "";
            var password = row.Password ?? "";
            if (url.Length == 0 && name.Length == 0 && password.Length == 0 && !row.WriteBusy) continue;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps
                || !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Fragment)
                || !string.IsNullOrEmpty(endpoint.Query) || url.Length > 4096)
                throw new InvalidOperationException("请输入完整的 HTTPS 日历地址，账号和密码需要填写在各自的输入框。");
            if (name.Length == 0 || name.Contains(':') || name.Any(char.IsControl) || name.Length > 1024)
                throw new InvalidOperationException("请输入有效的 CalDAV 账号。");
            var account = row with { CalendarUrl = endpoint.AbsoluteUri, UserName = name, Password = password,
                WriteBusy = row.Provider != CalendarProvider.Feishu && row.WriteBusy };
            if (password.Length == 0)
                account = account with { Password = (previous.Accounts ?? []).FirstOrDefault(old => SameAccount(old, account))?.Password ?? "" };
            if (account.Password.Length is 0 or > 4096 || account.Password.Any(char.IsControl))
                throw new InvalidOperationException("请填写有效的 CalDAV 授权密码。更换账号或日历地址后需重新填写。");
            accounts.Add(account);
        }
        if (draft.Enabled && accounts.Count == 0) throw new InvalidOperationException("请先配置至少一个日历账户。");
        return draft with { Accounts = accounts.ToArray() };
    }

    private static bool SameAccount(CalendarAccount left, CalendarAccount right) => left.Provider == right.Provider
        && string.Equals(left.CalendarUrl.TrimEnd('/'), right.CalendarUrl.TrimEnd('/'), StringComparison.Ordinal)
        && string.Equals(left.UserName, right.UserName, StringComparison.Ordinal);

    private static T? Read<T>(string path) where T : class
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var buffer = new MemoryStream();
            input.CopyTo(buffer);
            var clear = ProtectedData.Unprotect(buffer.ToArray(), null, DataProtectionScope.CurrentUser);
            try { return JsonSerializer.Deserialize<T>(clear); }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void Write<T>(string path, T value)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(value);
        try { AtomicFile.WriteAllBytes(path, ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
}
