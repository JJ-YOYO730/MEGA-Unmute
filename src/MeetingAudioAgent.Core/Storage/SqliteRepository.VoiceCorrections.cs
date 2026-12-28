using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Storage;

public sealed partial class SqliteRepository
{
    private const string VoiceCorrectionSchema = """
        CREATE TABLE IF NOT EXISTS voice_corrections(
            source_hash TEXT NOT NULL COLLATE NOCASE, predicted TEXT NOT NULL, confirmed TEXT NOT NULL,
            reference TEXT NOT NULL, utterance_id TEXT NOT NULL, start_ms INTEGER, end_ms INTEGER,
            corrected_at TEXT NOT NULL, evidence TEXT NOT NULL,
            PRIMARY KEY(source_hash,predicted,confirmed,reference));
        CREATE INDEX IF NOT EXISTS corrections_by_person ON voice_corrections(predicted,reference);
        """;

    private static string? RecordVoiceCorrection(SqliteConnection db, SqliteTransaction tx, Utterance prior, Utterance next)
    {
        if (prior.IdentitySource != IdentitySource.Suggested || prior.SuggestedPersonId is not { } predicted ||
            next.ManualPersonId is not { } actual || predicted == actual ||
            prior.VoiceEvidence is not { BestReference: { } reference } evidence || evidence.BestPersonId != predicted)
            return null;
        // Treat repeated decisions anywhere in the same original audio as one source of evidence per reference.
        // A copied segment can have a new recording id and still point back to the same source recording.
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO voice_corrections
            SELECT r.hash,$predicted,$actual,$reference,$line,$start,$end,$at,$evidence
            FROM chunks c JOIN recordings r ON r.id=COALESCE(json_extract(c.payload,'$.SourceRecordingId'),c.recording_id)
            WHERE c.id=$chunk AND length(r.hash)=64
            """;
        cmd.Parameters.AddWithValue("$predicted", predicted.ToString());
        cmd.Parameters.AddWithValue("$actual", actual.ToString());
        cmd.Parameters.AddWithValue("$reference", reference.SampleId.ToString());
        cmd.Parameters.AddWithValue("$line", prior.Id.ToString());
        cmd.Parameters.AddWithValue("$chunk", prior.ChunkId.ToString());
        cmd.Parameters.AddWithValue("$start", (object?)prior.LocalStartMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$end", (object?)prior.LocalEndMs ?? DBNull.Value);
        var timestamp = DateTimeOffset.UtcNow.ToString("O");
        cmd.Parameters.AddWithValue("$at", timestamp);
        cmd.Parameters.AddWithValue("$evidence", JsonSerializer.Serialize(evidence));
        return cmd.ExecuteNonQuery() == 1 ? timestamp : null;
    }

    internal IReadOnlyDictionary<Guid, int> VoiceReviewSourceCounts(Guid personId)
    {
        lock (gate)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT reference,COUNT(DISTINCT source_hash) FROM voice_corrections WHERE predicted=$person GROUP BY reference";
            cmd.Parameters.AddWithValue("$person", personId.ToString());
            using var reader = cmd.ExecuteReader();
            var counts = new Dictionary<Guid, int>();
            while (reader.Read()) counts.Add(Guid.Parse(reader.GetString(0)), reader.GetInt32(1));
            return counts;
        }
    }
}
