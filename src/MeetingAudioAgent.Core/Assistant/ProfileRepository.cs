using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Assistant;

internal sealed class ProfileRepository(string path, bool readOnly)
{
    internal ProfileState Read(Guid personId)
    {
        if (!File.Exists(path)) return ProfileState.Empty;
        using var connection = Open(write: false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM profiles WHERE id=$id";
        command.Parameters.AddWithValue("$id", personId.ToString("N"));
        return command.ExecuteScalar() is string json ? Deserialize(json) : ProfileState.Empty;
    }

    internal void Change(Guid personId, Func<ProfileState, ProfileState> change)
    {
        if (readOnly) throw new InvalidOperationException("离线预览中的档案只读。");
        using var connection = Open(write: true);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "CREATE TABLE IF NOT EXISTS profiles(id TEXT PRIMARY KEY, payload TEXT NOT NULL)";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT payload FROM profiles WHERE id=$id";
        command.Parameters.AddWithValue("$id", personId.ToString("N"));
        var previous = command.ExecuteScalar() is string json ? Deserialize(json) : ProfileState.Empty;
        var updated = change(previous) with { Revision = previous.Revision + 1 };
        command.CommandText = """
            INSERT INTO profiles(id,payload) VALUES($id,$json)
            ON CONFLICT(id) DO UPDATE SET payload=excluded.payload
            """;
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(updated));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static ProfileState Deserialize(string json) => JsonSerializer.Deserialize<ProfileState>(json) ?? ProfileState.Empty;

    private SqliteConnection Open(bool write)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, DefaultTimeout = 10,
            Mode = write ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly
        }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }
}
