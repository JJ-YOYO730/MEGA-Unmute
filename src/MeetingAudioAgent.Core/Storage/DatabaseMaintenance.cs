using System.Security.Cryptography;
using System.Text.Json;
using MeetingAudioAgent.Core.Settings;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Storage;

/// <summary>On-demand checks and independent database copies. Never replaces a live file.</summary>
internal static class DatabaseMaintenance
{
    private sealed record Source(string File, string Label, bool Required, params string[] Tables);
    private static readonly Source[] Databases =
    [
        new("agent.db", "录音和转写", true, "recordings", "utterances", "chunks"),
        new("meetings.db", "会议纪要", true, "meetings", "versions", "jobs"),
        new("voices.db", "人物声音", false, "persons", "voice_samples"),
        new("assistant.db", "跟进任务", false, "followup_tasks"),
        new("profile.db", "人物资料", false, "profiles"),
        new("api-usage.db", "模型用量", false, "text_usage")
    ];
    private const string ManifestFile = "unmute-databases.json";
    private sealed record FileEntry(string Name, long Bytes, string Sha256);
    private sealed record Manifest(int Format, FileEntry[] Files);
    internal sealed record Report(int Checked, IReadOnlyList<string> Failures)
    {
        internal bool Passed => Failures.Count == 0;
        internal string Description => Passed
            ? $"已检查 {Checked} 个现有资料库，结构、快速检查和外键检查通过。"
            : "未通过检查或暂时无法读取的资料库有 " + string.Join("、", Failures) + "。请保留原始文件，空闲时重试。";
    }

    internal static Report Check(AppPaths paths, CancellationToken ct = default) => Inspect(paths.DataRoot, ct);

    private static Report Inspect(string folder, CancellationToken ct)
    {
        var failures = new List<string>();
        var count = 0;
        foreach (var source in Databases)
        {
            ct.ThrowIfCancellationRequested();
            var file = Path.Combine(folder, source.File);
            try
            {
                if (!Present(file))
                {
                    if (source.Required) failures.Add(source.Label);
                    continue;
                }
                using var db = SqliteDatabase.Open(file, readOnly: true);
                using var command = db.CreateCommand();
                command.CommandText = "SELECT 1 FROM sqlite_schema WHERE type='table' AND name=$name";
                var name = command.Parameters.AddWithValue("$name", "");
                foreach (var table in source.Tables)
                {
                    name.Value = table;
                    if (command.ExecuteScalar() is null) throw new InvalidDataException();
                }
                command.Parameters.Clear();
                command.CommandText = "PRAGMA quick_check(1)";
                if (command.ExecuteScalar() as string != "ok") throw new InvalidDataException();
                command.CommandText = "PRAGMA foreign_key_check";
                if (command.ExecuteScalar() is not null) throw new InvalidDataException();
                count++;
            }
            catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                failures.Add(source.Label);
            }
        }
        ct.ThrowIfCancellationRequested();
        return new(count, failures);
    }

    private static bool Present(string file)
    {
        try
        {
            var attrs = File.GetAttributes(file);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 || new FileInfo(file).Length == 0)
                throw new InvalidDataException();
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static string BackupRoot(AppPaths paths) => Path.Combine(paths.DataRoot, "database-backups");

    internal static string CreateBackup(AppPaths paths, CancellationToken ct = default, Action? beforeVerify = null) =>
        Produce(paths, "Unmute", (directory, token) =>
        {
            var sources = new List<(Source Descriptor, SqliteConnection Db, long Version)>();
            try
            {
                foreach (var source in Databases)
                {
                    token.ThrowIfCancellationRequested();
                    var file = Path.Combine(paths.DataRoot, source.File);
                    if (!Present(file))
                    {
                        if (source.Required) throw new InvalidDataException();
                        continue;
                    }
                    var db = SqliteDatabase.Open(file, readOnly: true);
                    try { sources.Add((source, db, DataVersion(db))); }
                    catch { db.Dispose(); throw; }
                }
                foreach (var (descriptor, db, _) in sources)
                {
                    token.ThrowIfCancellationRequested();
                    using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
                    {
                        DataSource = Path.Combine(directory, descriptor.File), Pooling = false
                    }.ToString());
                    copy.Open();
                    db.BackupDatabase(copy);
                    using var finalize = copy.CreateCommand();
                    finalize.CommandText = "PRAGMA journal_mode=DELETE";
                    if (finalize.ExecuteScalar() as string != "delete") throw new InvalidDataException();
                }
                // Compare data_version on each original connection, across the entire copy window.
                beforeVerify?.Invoke();
                if (sources.Any(item => item.Version != DataVersion(item.Db)) ||
                    Databases.Any(s => Present(Path.Combine(paths.DataRoot, s.File)) != sources.Any(item => item.Descriptor == s)))
                    throw new IOException("资料库正在更新，请空闲时再备份。");
            }
            finally { foreach (var item in sources) item.Db.Dispose(); }
        }, ct);

    private static long DataVersion(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA data_version";
        return (long)command.ExecuteScalar()!;
    }

    internal static string RestoreCopy(AppPaths paths, string folder, CancellationToken ct = default)
    {
        var file = Path.Combine(Path.GetFullPath(folder), ManifestFile);
        if (!Present(file) || new FileInfo(file).Length > 8192) throw new InvalidDataException();
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(file));
        if (manifest is not { Format: 1, Files.Length: > 0 } || manifest.Files.Length > Databases.Length
            || manifest.Files.Any(entry => entry is null || !Databases.Any(source => source.File == entry.Name))
            || manifest.Files.Select(entry => entry.Name).Distinct().Count() != manifest.Files.Length
            || Databases.Any(s => s.Required && !manifest.Files.Any(entry => entry.Name == s.File)))
            throw new InvalidDataException();
        return Produce(paths, "Unmute-restored", (directory, token) =>
        {
            // Enumerate the fixed allowlist. A path supplied in the manifest never selects the destination.
            foreach (var source in Databases)
            {
                token.ThrowIfCancellationRequested();
                var entry = manifest.Files.SingleOrDefault(e => e.Name == source.File);
                var input = Path.Combine(folder, source.File);
                var present = Present(input);
                if (present != (entry is not null)) throw new InvalidDataException();
                if (entry is null) continue;
                if (entry.Bytes != new FileInfo(input).Length || File.Exists(input + "-wal") || File.Exists(input + "-journal"))
                    throw new InvalidDataException();
                var copy = Path.Combine(directory, source.File);
                File.Copy(input, copy, overwrite: false);
                if (Describe(copy) != entry) throw new InvalidDataException();
            }
        }, ct);
    }

    private static FileEntry Describe(string file)
    {
        using var stream = File.OpenRead(file);
        return new(Path.GetFileName(file), stream.Length, Convert.ToHexString(SHA256.HashData(stream)));
    }

    private static string Produce(AppPaths paths, string prefix, Action<string, CancellationToken> create, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var root = Directory.CreateDirectory(BackupRoot(paths));
        if ((root.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
        var suffix = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(root.FullName, ".partial-" + suffix);
        var output = Path.Combine(root.FullName, $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}-{suffix[..8]}");
        Directory.CreateDirectory(directory);
        try
        {
            create(directory, ct);
            if (!Inspect(directory, ct).Passed) throw new InvalidDataException();
            var entries = Databases.Select(s => Path.Combine(directory, s.File)).Where(Present).Select(Describe).ToArray();
            ct.ThrowIfCancellationRequested();
            File.WriteAllBytes(Path.Combine(directory, ManifestFile), JsonSerializer.SerializeToUtf8Bytes(new Manifest(1, entries)));
            Directory.Move(directory, output);
            return output;
        }
        catch
        {
            // Only remove the files we could have produced. Never walk an unexpected subtree.
            foreach (var name in Databases.SelectMany(s => new[] { s.File, s.File + "-wal", s.File + "-shm", s.File + "-journal" }).Append(ManifestFile))
                try { File.Delete(Path.Combine(directory, name)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            try { Directory.Delete(directory); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
