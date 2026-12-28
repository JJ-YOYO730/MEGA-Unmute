using System.Text;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Storage;

public sealed partial class SqliteRepository
{
    // Store one opaque revision per recording, never text. Triggers cover every writer
    // (including older builds) in the same transaction as the underlying change.
    private static readonly string SourceRevisionSchema = BuildSourceRevisionSchema();

    private static string BuildSourceRevisionSchema()
    {
        var sql = new StringBuilder("""
            CREATE INDEX IF NOT EXISTS utterances_lookup_text ON utterances(
                recording_id, id, json_extract(payload,'$.OriginalText'), json_extract(payload,'$.EditedText'));
            CREATE TABLE IF NOT EXISTS recording_source_revisions(
                recording_id TEXT PRIMARY KEY, revision TEXT NOT NULL);
            CREATE TRIGGER IF NOT EXISTS clear_source_revision AFTER DELETE ON recordings BEGIN
                DELETE FROM recording_source_revisions WHERE recording_id=OLD.id;
            END;
            CREATE TRIGGER IF NOT EXISTS add_source_revision AFTER INSERT ON recordings BEGIN
                INSERT INTO recording_source_revisions VALUES(NEW.id,hex(randomblob(16)))
                ON CONFLICT(recording_id) DO UPDATE SET revision=excluded.revision;
            END;
            CREATE TRIGGER IF NOT EXISTS refresh_source_revision AFTER UPDATE ON recordings BEGIN
                UPDATE recording_source_revisions SET revision=hex(randomblob(16)) WHERE recording_id=NEW.id;
            END;
            INSERT OR IGNORE INTO recording_source_revisions(recording_id,revision)
                SELECT id,hex(randomblob(16)) FROM recordings
                WHERE id NOT IN (SELECT recording_id FROM recording_source_revisions);
            """);
        foreach (var table in new[] { "sources", "chunks", "utterances", "recording_exclusions", "recording_speaker_exclusions" })
        {
            foreach (var verb in new[] { "INSERT", "UPDATE", "DELETE" })
            {
                var key = verb switch
                {
                    "INSERT" => "= NEW.recording_id",
                    "DELETE" => "= OLD.recording_id",
                    _ => "IN (OLD.recording_id,NEW.recording_id)"
                };
                sql.Append($"""
                    CREATE TRIGGER IF NOT EXISTS revision_{table}_{verb} AFTER {verb} ON {table} BEGIN
                        UPDATE recording_source_revisions SET revision=hex(randomblob(16)) WHERE recording_id {key};
                    END;
                    """);
            }
        }
        return sql.ToString();
    }

    internal Dictionary<Guid, string> ReadSourceRevisions()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT r.id, s.revision FROM recordings AS r
            LEFT JOIN recording_source_revisions AS s ON r.id=s.recording_id
            WHERE r.id NOT IN (SELECT recording_id FROM recording_exclusions)
            """;
        var stamps = new Dictionary<Guid, string>();
        using var rows = cmd.ExecuteReader();
        while (rows.Read()) stamps.Add(rows.GetGuid(0), rows.IsDBNull(1) ? "" : rows.GetString(1));
        return stamps;
    }
}
