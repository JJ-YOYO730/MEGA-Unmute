using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Storage;

public sealed partial class SqliteRepository
{
    internal Guid? FindSourceRecording(Guid sourceId, string path)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT recording_id, path FROM sources WHERE id=$id";
        command.Parameters.AddWithValue("$id", sourceId.ToString());
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return null;
        if (!rows.GetString(1).Equals(path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("这条录音的标识已有其他文件路径。");
        return Guid.Parse(rows.GetString(0));
    }
}
