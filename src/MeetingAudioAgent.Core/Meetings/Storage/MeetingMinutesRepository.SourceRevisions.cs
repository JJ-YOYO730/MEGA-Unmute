using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Meetings.Storage;

public sealed partial class MeetingMinutesRepository
{
    // Disposable projection metadata. A changed title, restored meeting or edit via
    // another client must never reuse a matching source stamp by itself.
    private const string ImportedSourcesSchema = """
        CREATE TABLE IF NOT EXISTS meeting_row_versions(
            meeting_id TEXT PRIMARY KEY, row_version TEXT NOT NULL);
        CREATE TRIGGER IF NOT EXISTS meeting_row_update AFTER UPDATE ON meetings BEGIN
            INSERT INTO meeting_row_versions VALUES(NEW.id,hex(randomblob(16)))
            ON CONFLICT(meeting_id) DO UPDATE SET row_version=excluded.row_version;
        END;
        CREATE TRIGGER IF NOT EXISTS meeting_row_insert AFTER INSERT ON meetings BEGIN
            INSERT INTO meeting_row_versions VALUES(NEW.id,hex(randomblob(16)))
            ON CONFLICT(meeting_id) DO UPDATE SET row_version=excluded.row_version;
        END;
        CREATE TRIGGER IF NOT EXISTS meeting_row_delete AFTER DELETE ON meetings BEGIN
            DELETE FROM meeting_row_versions WHERE meeting_id=OLD.id;
        END;
        INSERT OR IGNORE INTO meeting_row_versions(meeting_id,row_version)
            SELECT id,hex(randomblob(16)) FROM meetings
            WHERE id NOT IN (SELECT meeting_id FROM meeting_row_versions);
        CREATE TABLE IF NOT EXISTS imported_sources(
            meeting_id TEXT PRIMARY KEY, revision TEXT NOT NULL, context_key TEXT NOT NULL);
        CREATE TRIGGER IF NOT EXISTS invalidate_import_update AFTER UPDATE ON meetings BEGIN
            DELETE FROM imported_sources WHERE meeting_id=OLD.id;
        END;
        CREATE TRIGGER IF NOT EXISTS invalidate_import_insert AFTER INSERT ON meetings BEGIN
            DELETE FROM imported_sources WHERE meeting_id=NEW.id;
        END;
        CREATE TRIGGER IF NOT EXISTS invalidate_import_delete AFTER DELETE ON meetings BEGIN
            DELETE FROM imported_sources WHERE meeting_id=OLD.id;
        END;
        """;

    // A second importer may already have restored the same recording stamp after
    // a title edit. Compare the lightweight row versions without loading payloads.
    internal Dictionary<Guid, string> ReadMeetingRowVersions()
    {
        using var db = MeetingAudioAgent.Core.Storage.SqliteDatabase.Open(paths.MeetingsDatabasePath, readOnly: true);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT meeting_id,row_version FROM meeting_row_versions";
        return ReadRevisionRows(cmd);
    }

    internal Dictionary<Guid, string> ReadImportedSources(string? contextKey)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT meeting_id,revision FROM imported_sources
            WHERE ($key IS NULL OR context_key=$key) AND meeting_id IN (SELECT id FROM meetings)
            """;
        cmd.Parameters.AddWithValue("$key", (object?)contextKey ?? DBNull.Value);
        return ReadRevisionRows(cmd);
    }

    private static Dictionary<Guid, string> ReadRevisionRows(SqliteCommand cmd)
    {
        using var rows = cmd.ExecuteReader();
        var stamps = new Dictionary<Guid, string>();
        while (rows.Read()) stamps.Add(rows.GetGuid(0), rows.GetString(1));
        return stamps;
    }

    internal (StoredMeeting? Value, string? RowVersion) ReadForImport(Guid id)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT m.payload, v.row_version FROM meetings m
            JOIN meeting_row_versions v ON m.id=v.meeting_id WHERE m.id=$id
            """;
        cmd.Parameters.AddWithValue("$id", id.ToString());
        using var rows = cmd.ExecuteReader();
        return rows.Read() ? (JsonSerializer.Deserialize<StoredMeeting>(rows.GetString(0))!, rows.GetString(1)) : (null, null);
    }

    // A concurrent manual edit or restore must win over a background import.
    // The lock covers this repository instance; the write transaction covers other instances.
    internal bool TrySaveImport(StoredMeeting updated, ref string? expected)
    {
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            using var version = db.CreateCommand();
            version.Transaction = tx;
            version.CommandText = "SELECT row_version FROM meeting_row_versions WHERE meeting_id=$id";
            version.Parameters.AddWithValue("$id", updated.Id.ToString());
            if ((version.ExecuteScalar() as string) != expected) return false;
            SaveMeeting(db, tx, updated);
            expected = (string)version.ExecuteScalar()!;
            tx.Commit();
            return true;
        }
    }

    internal bool MarkImportedSources(Dictionary<Guid, (string Stamp, string RowVersion)> imported, string contextKey)
    {
        if (imported.Count == 0) return true;
        lock (gate)
        {
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO imported_sources(meeting_id,revision,context_key)
                SELECT meeting_id,$revision,$context FROM meeting_row_versions
                WHERE meeting_id=$id AND row_version=$expected
                ON CONFLICT(meeting_id) DO UPDATE SET revision=excluded.revision, context_key=excluded.context_key
                """;
            cmd.Parameters.AddWithValue("$context", contextKey);
            var id = cmd.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
            var revision = cmd.Parameters.Add("$revision", Microsoft.Data.Sqlite.SqliteType.Text);
            var expected = cmd.Parameters.Add("$expected", SqliteType.Text);
            var matched = true;
            foreach (var (key, pair) in imported)
            {
                id.Value = key.ToString();
                revision.Value = pair.Stamp;
                expected.Value = pair.RowVersion;
                if (cmd.ExecuteNonQuery() != 1) matched = false;
            }
            tx.Commit();
            return matched;
        }
    }
}
