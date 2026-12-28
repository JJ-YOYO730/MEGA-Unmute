using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Storage;

public sealed partial class SqliteRepository
{
    internal SqliteConnection OpenChangeMonitor()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Paths.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // Only the directory scanner consumes these rows. A projected capture has no page
    // samples and must be rehydrated under the same revision before any update.
    internal sealed record IntakeIndex(Dictionary<Guid, Recording> Recordings,
        ILookup<string, (Guid RecordingId, SourceVersion Source)> SourcesByPath,
        IReadOnlyDictionary<Guid, string> ProjectedRevisions, bool IncludesSources);

    internal IntakeIndex ReadIntakeIndex(bool includeSources = true)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Preserve row order, including excluded entries. Missing revision rows fall back
        // to full payloads so the existing full-record comparison still applies.
        command.CommandText = includeSources ? """
            SELECT CASE WHEN nullif(s.revision,'') IS NULL THEN r.payload
                        ELSE json_remove(r.payload,'$.Capture.DingTalkSpeakerSamples') END, nullif(s.revision,'')
            FROM recordings AS r INDEXED BY recordings_list_brief
            LEFT JOIN recording_source_revisions AS s ON s.recording_id=r.id
            ORDER BY r.rowid
            """ : """
            SELECT json_remove(payload,'$.Capture.DingTalkSpeakerSamples') AS brief, NULL
            FROM recordings INDEXED BY recordings_list_brief
            WHERE json_extract(brief,'$.State')=$ready AND json_extract(brief,'$.DurationMs') IS NULL
              AND json_extract(brief,'$.SnapshotPath') IS NOT NULL
            ORDER BY rowid
            """;
        if (!includeSources) command.Parameters.AddWithValue("$ready", (int)RecordingState.Ready);
        var recordings = new Dictionary<Guid, Recording>();
        var projected = new Dictionary<Guid, string>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                var recording = JsonSerializer.Deserialize<Recording>(rows.GetString(0))!;
                recordings.Add(recording.Id, recording);
                if (recording.Capture is not null && !rows.IsDBNull(1)) projected.Add(recording.Id, rows.GetString(1));
            }
        }

        var sources = new List<(Guid RecordingId, SourceVersion Source)>();
        if (includeSources)
        {
            command.CommandText = "SELECT recording_id, payload FROM sources ORDER BY rowid";
            using var rows = command.ExecuteReader();
            while (rows.Read()) sources.Add((Guid.Parse(rows.GetString(0)), JsonSerializer.Deserialize<SourceVersion>(rows.GetString(1))!));
        }

        transaction.Commit();
        var sourcesByRecording = sources.ToLookup(item => item.RecordingId);
        var sourcesByPath = recordings.Keys.SelectMany(id => sourcesByRecording[id])
            .ToLookup(item => item.Source.Path, StringComparer.OrdinalIgnoreCase);
        return new(recordings, sourcesByPath, projected, includeSources);
    }

    internal bool TrySaveScannedRecording(Recording next, SourceVersion source,
        IReadOnlyList<(Recording Recording, SourceVersion Source)> expected, IReadOnlyDictionary<Guid, string> projections,
        IReadOnlyDictionary<Guid, RecordingExclusion> expectedExclusions, SourceVersion? expectedConfirmation,
        bool revisedAfterSend, bool imported, Guid? knownDuplicateId, Recording? expectedDuplicate,
        RecordingExclusion? exclusion, out Recording saved)
    {
        lock (gate)
        {
            saved = next;
            using var connection = Open();
            connection.CreateCollation("intake_path", StringComparer.OrdinalIgnoreCase.Compare);
            // The in-process gate cannot serialize another connection. Reserve the write lock
            // before reading anything to validate, then write through this same transaction.
            using var transaction = connection.BeginTransaction(deferred: false);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT recordings.payload, sources.payload, recording_exclusions.payload, r.revision
                FROM sources JOIN recordings ON recordings.id = sources.recording_id
                LEFT JOIN recording_exclusions ON recording_exclusions.recording_id = recordings.id
                LEFT JOIN recording_source_revisions AS r ON r.recording_id=recordings.id
                WHERE sources.path = $path COLLATE intake_path
                """;
            command.Parameters.AddWithValue("$path", source.Path);
            var current = new Dictionary<Guid, (Recording Recording, SourceVersion Source, RecordingExclusion? Exclusion, string? Revision)>();
            using (var rows = command.ExecuteReader())
            {
                while (rows.Read())
                {
                    var rowSource = JsonSerializer.Deserialize<SourceVersion>(rows.GetString(1))!;
                    current.Add(rowSource.Id, (JsonSerializer.Deserialize<Recording>(rows.GetString(0))!, rowSource,
                        rows.IsDBNull(2) ? null : JsonSerializer.Deserialize<RecordingExclusion>(rows.GetString(2)),
                        rows.IsDBNull(3) ? null : rows.GetString(3)));
                }
            }
            if (current.Count != expected.Count) return false;
            foreach (var item in expected)
            {
                if (!current.TryGetValue(item.Source.Id, out var row) || row.Source != item.Source
                    || !SamePayload(row.Exclusion, expectedExclusions.GetValueOrDefault(item.Recording.Id))) return false;
                var observed = row.Recording;
                if (projections.TryGetValue(item.Recording.Id, out var revision))
                {
                    // This stamp includes page-only edits, even edits from an older client.
                    if (revision != row.Revision || observed.Capture is not { } full) return false;
                    observed = observed with { Capture = full with { DingTalkSpeakerSamples = null } };
                    // Keep an explicit replacement from a new archive receipt intact.
                    if (next.Id == item.Recording.Id && ReferenceEquals(next.Capture, item.Recording.Capture))
                        next = next with { Capture = full };
                }
                if (!SamePayload(observed, item.Recording)) return false;
            }
            var confirmed = ReadScanValue(command, "SELECT payload FROM confirmations WHERE path=$key", source.Path)
                is string json ? JsonSerializer.Deserialize<SourceVersion>(json) : null;
            if (confirmed != expectedConfirmation
                || (!revisedAfterSend && expected.Any(item => !SourceSnapshot.SameVersion(item.Source, source)
                    && HasAsrAttempts(command, item.Recording.Id)))) return false;

            if (knownDuplicateId is { } target && (expectedDuplicate is null
                || ReadAvailableRecording(command, target) is not { } duplicate
                || duplicate.ContentHash != expectedDuplicate.ContentHash)) return false;
            if (!expected.Any(item => item.Recording.Id == next.Id) && ReadScanValue(command, """
                    SELECT 1 FROM recordings WHERE id=$key
                    UNION ALL SELECT 1 FROM removed_recording_ids WHERE id=$key
                    """, next.Id.ToString()) is not null) return false;
            if (!imported && ReadScanValue(command, "SELECT 1 FROM removed_source_versions WHERE stamp=$key",
                    SourceStamp(source)) is not null) return false;

            saved = SaveRecording(connection, transaction, next, source, knownDuplicateId, exclusion);
            transaction.Commit();
            return true;
        }
    }

    internal bool TrySaveScannedDuration(Recording expected, long duration)
    {
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var current = ReadAvailableRecording(command, expected.Id);
            if (current is not { State: RecordingState.Ready, DurationMs: null }
                || current.SnapshotPath != expected.SnapshotPath || current.ContentHash != expected.ContentHash)
                return false;
            SaveRecording(connection, transaction, current with { DurationMs = duration });
            transaction.Commit();
            return true;
        }
    }

    private static bool SamePayload<T>(T first, T second) =>
        JsonSerializer.Serialize(first) == JsonSerializer.Serialize(second);

    private static object? ReadScanValue(SqliteCommand command, string sql, string key)
    {
        command.Parameters.Clear();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar();
    }

    private static Recording? ReadAvailableRecording(SqliteCommand command, Guid id) =>
        ReadScanValue(command, """
            SELECT payload FROM recordings WHERE id=$key
            AND NOT EXISTS (SELECT 1 FROM recording_exclusions WHERE recording_id=$key)
            """, id.ToString()) is string json ? JsonSerializer.Deserialize<Recording>(json) : null;

    internal bool HasAsrAttempts(Guid recordingId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        return HasAsrAttempts(command, recordingId);
    }

    private static bool HasAsrAttempts(SqliteCommand command, Guid recordingId) =>
        ReadScanValue(command, """
            SELECT 1 FROM chunks JOIN attempts ON attempts.chunk_id = chunks.id
            WHERE chunks.recording_id=$key LIMIT 1
            """, recordingId.ToString()) is not null;
}
