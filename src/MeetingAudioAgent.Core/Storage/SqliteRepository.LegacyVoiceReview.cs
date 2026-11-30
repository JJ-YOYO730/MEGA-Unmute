namespace MeetingAudioAgent.Core.Storage;

public sealed partial class SqliteRepository
{
    // Snapshot legacy references before any cache preparation replaces their version keys.
    // Retain completed rows so a crash, concurrent open or an old unused scope cannot requeue a meeting.
    private const string LegacyVoiceReviewSchema = """
        CREATE TABLE IF NOT EXISTS legacy_voice_review(
            recording_id TEXT PRIMARY KEY REFERENCES recordings(id) ON DELETE CASCADE, complete INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS voice_migrations(name TEXT PRIMARY KEY);
        INSERT OR IGNORE INTO legacy_voice_review(recording_id)
            SELECT DISTINCT c.recording_id FROM speaker_embeddings e JOIN chunks c ON c.id=e.chunk_id
            WHERE NOT EXISTS(SELECT 1 FROM voice_migrations WHERE name='query-quality-v2')
              AND (e.input_version LIKE '%/scope-ranges-v1'
                   OR (e.input_version LIKE 'campplus-%' AND e.input_version NOT LIKE '%/query-quality-v2/%'));
        INSERT OR IGNORE INTO voice_migrations VALUES('query-quality-v2');
        """;

    internal HashSet<Guid> PendingLegacyVoiceReview()
    {
        lock (gate)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT recording_id FROM legacy_voice_review WHERE complete=0";
            using var reader = command.ExecuteReader();
            var pending = new HashSet<Guid>();
            while (reader.Read()) pending.Add(Guid.Parse(reader.GetString(0)));
            return pending;
        }
    }

    internal void CompleteLegacyVoiceReview(Guid id)
    {
        lock (gate)
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE legacy_voice_review SET complete=1 WHERE recording_id=$id";
            command.Parameters.AddWithValue("$id", id.ToString());
            command.ExecuteNonQuery();
        }
    }
}
