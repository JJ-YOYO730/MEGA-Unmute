using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Storage;

public static class SqliteDatabase
{
    public static SqliteConnection Open(string path, bool readOnly = false)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, DefaultTimeout = 15,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate
        }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout=15000; PRAGMA foreign_keys=ON;"
                + (readOnly ? "" : " PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;");
            command.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }
}
