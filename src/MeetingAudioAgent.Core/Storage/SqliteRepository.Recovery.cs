using System.Text.Json;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core.Storage;

public sealed partial class SqliteRepository
{
    // Only the latest attempt can own a live checkpoint. A completed 400 may still
    // need the no-speech recording to be finalized after an interrupted export.
    internal IReadOnlyList<(Chunk Chunk, Attempt Attempt)> GetRecoveryAttempts(CancellationToken ct)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT c.payload, a.payload
            FROM chunks AS c
            JOIN attempts AS a ON a.id = (
                SELECT id FROM attempts WHERE chunk_id = c.id ORDER BY number DESC LIMIT 1
            )
            WHERE c.recording_id NOT IN (SELECT recording_id FROM recording_exclusions)
              AND (json_extract(c.payload,'$.State') IS NOT $done
                   OR json_extract(a.payload,'$.HttpStatus') = 400)
            ORDER BY a.number, a.rowid
            """;
        cmd.Parameters.AddWithValue("$done", (int)ChunkState.Completed);
        using var rows = cmd.ExecuteReader();
        var result = new List<(Chunk, Attempt)>();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            result.Add((JsonSerializer.Deserialize<Chunk>(rows.GetString(0))!,
                JsonSerializer.Deserialize<Attempt>(rows.GetString(1))!));
        }
        return result;
    }

    internal IReadOnlyList<Recording> GetRecoveryRecordings(RecordingState state, params RecordingState[] additional)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT payload FROM recordings
            WHERE json_extract(payload,'$.State') IN (SELECT value FROM json_each($states))
              AND id NOT IN (SELECT recording_id FROM recording_exclusions)
            ORDER BY rowid
            """;
        cmd.Parameters.AddWithValue("$states", JsonSerializer.Serialize(additional.Prepend(state)));
        using var rows = cmd.ExecuteReader();
        var result = new List<Recording>();
        while (rows.Read()) result.Add(JsonSerializer.Deserialize<Recording>(rows.GetString(0))!);
        return result;
    }
}
