using System.Text.Json;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core.Storage;

public sealed partial class SqliteRepository
{
    internal Chunk GetChunk(Guid id) => Read<Chunk>("chunks", "id", id.ToString()).Single();
    internal IReadOnlyList<Chunk> GetPendingAsrChunks() => Read<Chunk>("chunks",
        "CAST(json_extract(payload,'$.State') AS TEXT)", ((int)ChunkState.Pending).ToString(System.Globalization.CultureInfo.InvariantCulture), "ordinal");

    internal void SaveAsrCheckpoint(Chunk chunk, Attempt attempt)
    {
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            using var write = connection.CreateCommand();
            write.Transaction = transaction;
            write.CommandText = """
                INSERT INTO attempts(id,chunk_id,number,payload) VALUES($id,$chunk,$number,$attempt)
                ON CONFLICT(id) DO UPDATE SET payload=excluded.payload;
                UPDATE chunks SET payload=$state WHERE id=$chunk;
                """;
            write.Parameters.AddWithValue("$id", attempt.Id.ToString());
            write.Parameters.AddWithValue("$chunk", chunk.Id.ToString());
            write.Parameters.AddWithValue("$number", attempt.Number);
            write.Parameters.AddWithValue("$attempt", JsonSerializer.Serialize(attempt));
            write.Parameters.AddWithValue("$state", JsonSerializer.Serialize(chunk));
            write.ExecuteNonQuery();
            transaction.Commit();
        }
    }
}
