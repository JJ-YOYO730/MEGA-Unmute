using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Storage;

public sealed partial class SqliteRepository
{
    private const string RecordingLibrarySchema = """
        CREATE TABLE IF NOT EXISTS recording_exclusions(
            recording_id TEXT PRIMARY KEY REFERENCES recordings(id) ON DELETE CASCADE,
            visibility INTEGER NOT NULL, payload TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS recordings_queue_state ON recordings(
            json_extract(payload,'$.State'),json_extract(payload,'$.CombinedRecordingId'),id);
        CREATE INDEX IF NOT EXISTS chunks_queue_state ON chunks(CAST(json_extract(payload,'$.State') AS TEXT),ordinal);
        CREATE INDEX IF NOT EXISTS recordings_list_brief ON recordings(id,json_remove(payload,'$.Capture.DingTalkSpeakerSamples'));
        CREATE INDEX IF NOT EXISTS sources_by_recording ON sources(recording_id);
        CREATE TABLE IF NOT EXISTS removed_recording_ids(id TEXT PRIMARY KEY);
        CREATE TABLE IF NOT EXISTS removed_source_versions(stamp TEXT PRIMARY KEY);
        """;

    internal sealed record AsrWorkItem(Guid Id, RecordingState State);

    // Only the next recording selected for preparation needs the full observations.
    // Keep these expressions identical to the covering index, including the parent check.
    private static readonly string AsrWorkRows = FormattableString.Invariant($"""
        SELECT id, json_extract(payload,'$.State') FROM recordings
        WHERE json_extract(payload,'$.State') IN ({(int)RecordingState.Queued},{(int)RecordingState.Transcribing},
            {(int)RecordingState.Matching},{(int)RecordingState.Uncertain})
          AND json_extract(payload,'$.CombinedRecordingId') IS NULL
          AND id NOT IN (SELECT recording_id FROM recording_exclusions)
        ORDER BY rowid
        """);

    internal IReadOnlyList<AsrWorkItem> GetAsrWorkRecordings()
    {
        using var db = Open();
        using var query = db.CreateCommand();
        query.CommandText = AsrWorkRows;
        using var rows = query.ExecuteReader();
        var work = new List<AsrWorkItem>();
        while (rows.Read()) work.Add(new(rows.GetGuid(0), (RecordingState)rows.GetInt32(1)));
        return work;
    }

    // SQLite maintains this small projection alongside the full payload, including
    // writes from earlier clients. No destructive migration or separate cache to invalidate.
    // These rows are display-only. A command must always re-read the full recording.
    internal sealed record ListedRecording(Recording Metadata, IReadOnlyList<SourceVersion> Sources);

    private static IReadOnlyList<ListedRecording> ReadListing(SqliteConnection db, SqliteTransaction tx, CancellationToken ct)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT recording_id,payload FROM sources
            WHERE recording_id NOT IN (SELECT recording_id FROM recording_exclusions)
            ORDER BY rowid
            """;
        var sources = new Dictionary<Guid, List<SourceVersion>>();
        using (var rows = cmd.ExecuteReader())
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                var id = rows.GetGuid(0);
                if (!sources.TryGetValue(id, out var list)) sources[id] = list = [];
                list.Add(JsonSerializer.Deserialize<SourceVersion>(rows.GetString(1))!);
            }
        cmd.CommandText = """
            SELECT json_remove(payload,'$.Capture.DingTalkSpeakerSamples')
            FROM recordings INDEXED BY recordings_list_brief
            WHERE id NOT IN (SELECT recording_id FROM recording_exclusions)
            ORDER BY rowid
            """;
        var listing = new List<ListedRecording>();
        using (var rows = cmd.ExecuteReader())
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                var metadata = JsonSerializer.Deserialize<Recording>(rows.GetString(0))!;
                listing.Add(new(metadata, sources.GetValueOrDefault(metadata.Id) ?? []));
            }
        return listing;
    }

    internal IReadOnlyList<ListedRecording> GetLibraryListing(CancellationToken ct)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var rows = ReadListing(db, tx, ct);
        tx.Commit();
        return rows;
    }

    internal IReadOnlyList<RecordingSummary> GetLibrarySummaries(
        Func<Recording, IReadOnlyList<Chunk>, IReadOnlyDictionary<Guid, ListedRecording>, RecordingSummary> summarize,
        CancellationToken ct = default)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var listing = ReadListing(db, tx, ct);
        var byId = listing.ToDictionary(item => item.Metadata.Id);
        var result = new List<RecordingSummary>(listing.Count);
        // Reuse the indexed chunk lookup and connection. Discard each recording's chunks
        // after computing its summary rather than retaining all long meetings at once.
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT payload FROM chunks WHERE recording_id=$id ORDER BY ordinal";
        var key = cmd.Parameters.Add("$id", SqliteType.Text);
        foreach (var item in listing)
        {
            ct.ThrowIfCancellationRequested();
            key.Value = item.Metadata.Id.ToString();
            var chunks = new List<Chunk>();
            using (var rows = cmd.ExecuteReader())
                while (rows.Read()) chunks.Add(JsonSerializer.Deserialize<Chunk>(rows.GetString(0))!);
            result.Add(summarize(item.Metadata, chunks, byId));
        }
        tx.Commit();
        return result;
    }

    internal IReadOnlyList<Recording> GetLibraryRecordings() =>
        Read<Recording>("recordings WHERE id NOT IN (SELECT recording_id FROM recording_exclusions)");

    // Older clients put every segment of a deleted parent into the recycle queue. Install the
    // guards in the same transaction that first allows two parents to reference one segment.
    private static void ProtectSharedMergeSegments(SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<Guid> parts)
    {
        using var check = connection.CreateCommand();
        check.Transaction = transaction;
        check.CommandText = """
            SELECT EXISTS(SELECT 1 FROM recordings AS parent, json_each(parent.payload,'$.SegmentRecordingIds') AS segment
                WHERE segment.value IN (SELECT value FROM json_each($parts)))
            """;
        check.Parameters.AddWithValue("$parts", JsonSerializer.Serialize(parts));
        if ((long)check.ExecuteScalar()! == 0) return;

        LibraryWrite(connection, transaction, $"""
            CREATE TRIGGER IF NOT EXISTS protect_shared_merge_segment BEFORE INSERT ON recording_exclusions
            WHEN NEW.visibility={(int)RecordingVisibility.RecentlyDeleted}
                AND json_extract(NEW.payload,'$.DeletionGroup')<>NEW.recording_id
                AND EXISTS(SELECT 1 FROM recordings AS deleting, json_each(deleting.payload,'$.SegmentRecordingIds') AS segment
                    WHERE deleting.id=json_extract(NEW.payload,'$.DeletionGroup') AND segment.value=NEW.recording_id)
                AND EXISTS(SELECT 1 FROM recordings AS parent, json_each(parent.payload,'$.SegmentRecordingIds') AS segment
                    WHERE segment.value=NEW.recording_id AND parent.id<>json_extract(NEW.payload,'$.DeletionGroup'))
            BEGIN
                SELECT RAISE(ABORT,'此分段被多场合并会议共用，请使用 0.31.10 或更高版本删除合并会议。');
            END;
            CREATE TRIGGER IF NOT EXISTS reassign_purged_merge_owner AFTER DELETE ON recordings
            WHEN json_array_length(OLD.payload,'$.SegmentRecordingIds')>0
            BEGIN
                UPDATE recordings SET payload=json_set(payload,'$.CombinedRecordingId',(
                    SELECT parent.id FROM recordings AS parent, json_each(parent.payload,'$.SegmentRecordingIds') AS segment
                    WHERE segment.value=recordings.id
                    ORDER BY EXISTS(SELECT 1 FROM recording_exclusions WHERE recording_id=parent.id), parent.id LIMIT 1))
                WHERE id IN (SELECT value FROM json_each(OLD.payload,'$.SegmentRecordingIds'))
                    AND json_extract(payload,'$.CombinedRecordingId')=OLD.id
                    AND NOT EXISTS(SELECT 1 FROM recording_exclusions WHERE recording_id=recordings.id);
            END;
            """);
    }

    internal IReadOnlySet<Guid> GetRecordingIds()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM recordings";
        using var reader = command.ExecuteReader();
        var ids = new HashSet<Guid>();
        while (reader.Read()) ids.Add(Guid.Parse(reader.GetString(0)));
        return ids;
    }

    internal Recording? FindRecording(Guid id) =>
        Read<Recording>("recordings", "id", id.ToString()).SingleOrDefault();

    internal RecordingExclusion? GetRecordingExclusion(Guid id) =>
        Read<RecordingExclusion>("recording_exclusions", "recording_id", id.ToString()).SingleOrDefault();

    internal Dictionary<Guid, RecordingExclusion> GetRecordingExclusions() =>
        Read<RecordingExclusion>("recording_exclusions").ToDictionary(entry => entry.RecordingId);

    internal IReadOnlySet<Guid> RemovedMeetingIds()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT recording_id FROM recording_exclusions WHERE visibility=$deleted
            UNION ALL SELECT id FROM removed_recording_ids
            """;
        command.Parameters.AddWithValue("$deleted", (int)RecordingVisibility.RecentlyDeleted);
        using var reader = command.ExecuteReader();
        var removed = new HashSet<Guid>();
        while (reader.Read()) removed.Add(Guid.Parse(reader.GetString(0)));
        return removed;
    }

    internal IReadOnlySet<string> RemovedSourceStamps()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT stamp FROM removed_source_versions";
        using var reader = command.ExecuteReader();
        var removed = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) removed.Add(reader.GetString(0));
        return removed;
    }

    internal static string SourceStamp(SourceVersion source) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"{source.Path.ToUpperInvariant()}\n{source.Length}\n{source.LastWriteUtc.UtcTicks}\n{source.FileIdentity}"))));

    private static void SaveExclusion(SqliteConnection connection, SqliteTransaction transaction, RecordingExclusion entry) =>
        LibraryWrite(connection, transaction, """
            INSERT INTO recording_exclusions(recording_id,visibility,payload) VALUES($id,$visibility,$payload)
            ON CONFLICT(recording_id) DO UPDATE SET visibility=excluded.visibility,payload=excluded.payload
            """, ("$id", entry.RecordingId.ToString()), ("$visibility", (int)entry.Visibility),
            ("$payload", JsonSerializer.Serialize(entry)));

    internal void SaveRecordingExclusions(IReadOnlyList<RecordingExclusion> entries, IReadOnlyDictionary<Guid, Guid>? remainingOwners = null)
    {
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            foreach (var entry in entries) SaveExclusion(connection, transaction, entry);
            if (remainingOwners is not null)
                foreach (var (part, parent) in remainingOwners)
                    LibraryWrite(connection, transaction, "UPDATE recordings SET payload=json_set(payload,'$.CombinedRecordingId',$parent) WHERE id=$part",
                        ("$part", part.ToString()), ("$parent", parent.ToString()));
            transaction.Commit();
        }
    }

    internal void RestoreRecordings(IReadOnlyList<(Recording Recording, RecordingExclusion? Exclusion)> entries,
        IReadOnlyList<SourceVersion> sources)
    {
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            foreach (var source in sources)
                LibraryWrite(connection, transaction, "UPDATE sources SET payload=$payload WHERE id=$id",
                    ("$payload", JsonSerializer.Serialize(source)), ("$id", source.Id.ToString()));
            foreach (var (recording, exclusion) in entries)
            {
                var id = recording.Id.ToString();
                LibraryWrite(connection, transaction, "UPDATE recordings SET payload=$payload WHERE id=$id",
                    ("$payload", JsonSerializer.Serialize(recording)), ("$id", id));
                if (exclusion is null)
                    LibraryWrite(connection, transaction, "DELETE FROM recording_exclusions WHERE recording_id=$id", ("$id", id));
                else SaveExclusion(connection, transaction, exclusion);
            }
            transaction.Commit();
        }
    }

    internal void RegisterArchiveCopy(Guid recordingId, SourceVersion original, SourceVersion copy)
    {
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var sources = ReadRecordingRows<SourceVersion>(connection, transaction, "sources", recordingId);
            if (!copy.ArchivedCopy || copy.Sha256 is null || copy.Sha256 != original.Sha256 ||
                !sources.Contains(original) || sources.Any(s => StringComparer.OrdinalIgnoreCase.Equals(s.Path, copy.Path)))
                throw new IOException("录音来源已变更，未登记归档副本。");
            LibraryWrite(connection, transaction,
                "INSERT INTO sources(id,recording_id,path,payload) VALUES($id,$recording,$path,$payload)",
                ("$id", copy.Id.ToString()), ("$recording", recordingId.ToString()),
                ("$path", copy.Path), ("$payload", JsonSerializer.Serialize(copy)));
            transaction.Commit();
        }
    }

    internal void UpdateSourcePath(Guid recordingId, SourceVersion expected, string destination)
    {
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            if (!ReadRecordingRows<SourceVersion>(connection, transaction, "sources", recordingId).Contains(expected))
                throw new IOException("录音来源已变更，原始录音位置待核对。");
            LibraryWrite(connection, transaction, "UPDATE sources SET path=$path, payload=$payload WHERE id=$id AND recording_id=$recording",
                ("$path", destination), ("$payload", JsonSerializer.Serialize(expected with { Path = destination })),
                ("$id", expected.Id.ToString()), ("$recording", recordingId.ToString()));
            transaction.Commit();
        }
    }

    /// <summary>Drop one recording's transcript (chunks, attempts, utterances and their edits) but keep the recording and sources.</summary>
    internal void ResetTranscription(Recording queued)
    {
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            LibraryWrite(connection, transaction, """
                DELETE FROM text_changes WHERE utterance_id IN (SELECT id FROM utterances WHERE recording_id=$id);
                DELETE FROM identity_changes WHERE utterance_id IN (SELECT id FROM utterances WHERE recording_id=$id);
                DELETE FROM voice_match_checkpoints WHERE chunk_id IN (SELECT id FROM chunks WHERE recording_id=$id);
                DELETE FROM attempts WHERE chunk_id IN (SELECT id FROM chunks WHERE recording_id=$id);
                DELETE FROM utterances WHERE recording_id=$id;
                DELETE FROM chunks WHERE recording_id=$id;
                DELETE FROM recording_speaker_exclusions WHERE recording_id=$id;
                UPDATE recordings SET payload=$recording WHERE id=$id;
                """, ("$id", queued.Id.ToString()), ("$recording", JsonSerializer.Serialize(queued)));
            transaction.Commit();
        }
    }

    internal void PurgeRecordingRows(Guid id, IReadOnlyList<SourceVersion> sources, IReadOnlyList<Guid>? parts = null)
    {
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            if (parts is { Count: > 0 })
                LibraryWrite(connection, transaction, """
                    UPDATE recordings AS child SET payload=json_set(payload,'$.CombinedRecordingId',(
                        SELECT parent.id FROM recordings AS parent, json_each(parent.payload,'$.SegmentRecordingIds') AS segment
                        WHERE segment.value=child.id AND parent.id!=$id
                        ORDER BY EXISTS(SELECT 1 FROM recording_exclusions WHERE recording_id=parent.id), parent.id LIMIT 1))
                    WHERE child.id IN (SELECT value FROM json_each($parts)) AND json_extract(child.payload,'$.CombinedRecordingId')=$id
                    """, ("$id", id.ToString()), ("$parts", JsonSerializer.Serialize(parts)));
            foreach (var source in sources)
                LibraryWrite(connection, transaction, "INSERT OR IGNORE INTO removed_source_versions(stamp) VALUES($stamp)",
                    ("$stamp", SourceStamp(source)));
            LibraryWrite(connection, transaction, """
                INSERT OR IGNORE INTO removed_recording_ids(id) VALUES($id);
                DELETE FROM text_changes WHERE utterance_id IN (SELECT id FROM utterances WHERE recording_id=$id);
                DELETE FROM identity_changes WHERE utterance_id IN (SELECT id FROM utterances WHERE recording_id=$id);
                DELETE FROM attempts WHERE chunk_id IN (SELECT id FROM chunks WHERE recording_id=$id);
                DELETE FROM utterances WHERE recording_id=$id;
                DELETE FROM chunks WHERE recording_id=$id;
                DELETE FROM recording_speaker_exclusions WHERE recording_id=$id;
                DELETE FROM sources WHERE recording_id=$id;
                DELETE FROM recordings WHERE id=$id;
                """, ("$id", id.ToString()));
            transaction.Commit();
        }
    }

    private static void LibraryWrite(SqliteConnection connection, SqliteTransaction transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }
}
