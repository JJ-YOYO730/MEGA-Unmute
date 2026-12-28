using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Storage;

/// <summary>One process-local read model, tied to commits observed on the same private SQLite connection.
/// No transaction, prepared statement or SQLite reader is kept open between calls.</summary>
internal sealed class SqliteReadCache<T>(string path) : IDisposable where T : class
{
    private readonly object gate = new();
    private SqliteConnection? monitor;
    private T? snapshot;
    private long version;
    private bool disposed;

    public T Read(Func<T> load, Predicate<T>? matches = null)
    {
        lock (gate)
        {
            if (disposed) return load();
            try
            {
                monitor ??= SqliteDatabase.Open(path, readOnly: true);
                using var check = monitor.CreateCommand();
                check.CommandText = "PRAGMA data_version";
                var current = Convert.ToInt64(check.ExecuteScalar());
                if (snapshot is not null && version == current && (matches is null || matches(snapshot))) return snapshot;
                // Read *before* loading. A commit racing the load invalidates the next read too.
                snapshot = load();
                version = current;
                return snapshot;
            }
            catch
            {
                Clear();
                throw;
            }
        }
    }

    private void Clear()
    {
        snapshot = null;
        monitor?.Dispose();
        monitor = null;
    }

    public void Dispose()
    {
        lock (gate) { disposed = true; Clear(); }
    }
}
