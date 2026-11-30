using System.Security.Cryptography;

namespace MeetingAudioAgent.RealApiRunner;

/// <summary>
/// Uses the exact main database and WAL bytes observed during one stable interval.
/// Never opens the source with SQLite, and never copies credentials or shm files.
/// </summary>
internal sealed class ReadOnlyDatabaseSnapshot : IDisposable
{
    private readonly string temporaryParent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "MeetingAudioAgent.ReadOnlySnapshots"));
    private string? temporaryRoot;
    public string Capture(string source)
    {
        if (!File.Exists(source)) return Path.Combine(temporaryParent, "missing-" + Guid.NewGuid().ToString("N"), Path.GetFileName(source));
        temporaryRoot ??= Path.Combine(temporaryParent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryRoot);
        var target = Path.Combine(temporaryRoot, Path.GetFileName(source));
        Exception? failure = null;
        for (var attempt = 0; attempt < 12; attempt++)
        {
            try
            {
                var sourceBefore = Hash(source);
                var walBefore = Hash(source + "-wal");
                CopyShared(source, target);
                if (walBefore is not null) CopyShared(source + "-wal", target + "-wal");
                else if (File.Exists(target + "-wal")) File.Delete(target + "-wal");
                var sourceAfter = Hash(source);
                var walAfter = Hash(source + "-wal");
                if (sourceBefore is not null && sourceBefore == sourceAfter && sourceBefore == Hash(target)
                    && walBefore == walAfter && walBefore == Hash(target + "-wal")) return target;
                failure = new IOException("Database changed during the read-only snapshot; retrying.");
            }
            catch (IOException ex) { failure = ex; }
            if (attempt < 11) Thread.Sleep(25);
        }
        throw new IOException("Could not obtain a stable read-only database snapshot without touching the source.", failure);
    }
    private static string? Hash(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(input));
        }
        catch (FileNotFoundException) { return null; }
    }
    private static void CopyShared(string source, string target)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
        input.CopyTo(output); output.Flush(flushToDisk: true);
    }
    public void Dispose()
    {
        if (temporaryRoot is null) return;
        var resolved = Path.GetFullPath(temporaryRoot);
        var allowed = temporaryParent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!resolved.StartsWith(allowed, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Temporary snapshot cleanup target escaped its dedicated parent.");
        if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
    }
}
