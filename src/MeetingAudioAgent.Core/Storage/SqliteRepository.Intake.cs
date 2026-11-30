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

    internal (Dictionary<Guid, Recording> Recordings,
        ILookup<string, (Guid RecordingId, SourceVersion Source)> SourcesByPath) ReadIntakeIndex()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT payload FROM recordings ORDER BY rowid";
        var recordings = new Dictionary<Guid, Recording>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                var recording = JsonSerializer.Deserialize<Recording>(rows.GetString(0))!;
                recordings.Add(recording.Id, recording);
            }
        }

        command.CommandText = "SELECT recording_id, payload FROM sources ORDER BY rowid";
        var sources = new List<(Guid RecordingId, SourceVersion Source)>();
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read()) sources.Add((Guid.Parse(rows.GetString(0)), JsonSerializer.Deserialize<SourceVersion>(rows.GetString(1))!));
        }

        transaction.Commit();
        var sourcesByRecording = sources.ToLookup(item => item.RecordingId);
        var sourcesByPath = recordings.Keys.SelectMany(id => sourcesByRecording[id])
            .ToLookup(item => item.Source.Path, StringComparer.OrdinalIgnoreCase);
        return (recordings, sourcesByPath);
    }

    internal bool TrySaveScannedRecording(Recording next, SourceVersion source,
        IReadOnlyList<(Recording Recording, SourceVersion Source)> expected,
        IReadOnlyDictionary<Guid, RecordingExclusion> expectedExclusions, SourceVersion? expectedConfirmation,
        bool revisedAfterSend, bool imported, Guid? knownDuplicateId, Recording? expectedDuplicate,
        RecordingExclusion? exclusion, out Recording saved)
    {
        lock (gate)
        {
            saved = next;
            using var connection = Open();
            connection.CreateCollation("intake_path", StringComparer.OrdinalIgnoreCase.Compare);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT recordings.payload, sources.payload, recording_exclusions.payload
                FROM sources JOIN recordings ON recordings.id = sources.recording_id
                LEFT JOIN recording_exclusions ON recording_exclusions.recording_id = recordings.id
                WHERE sources.path = $path COLLATE intake_path
                """;
            command.Parameters.AddWithValue("$path", source.Path);
            var current = new Dictionary<Guid, (Recording Recording, SourceVersion Source, RecordingExclusion? Exclusion)>();
            using (var rows = command.ExecuteReader())
            {
                while (rows.Read())
                {
                    var rowSource = JsonSerializer.Deserialize<SourceVersion>(rows.GetString(1))!;
                    current.Add(rowSource.Id, (JsonSerializer.Deserialize<Recording>(rows.GetString(0))!, rowSource,
                        rows.IsDBNull(2) ? null : JsonSerializer.Deserialize<RecordingExclusion>(rows.GetString(2))));
                }
            }
            if (current.Count != expected.Count || expected.Any(item =>
                !current.TryGetValue(item.Source.Id, out var row) || row.Source != item.Source
                || !SamePayload(row.Recording, item.Recording)
                || !SamePayload(row.Exclusion, expectedExclusions.GetValueOrDefault(item.Recording.Id))))
                return false;
            if (GetConfirmation(source.Path) != expectedConfirmation
                || (!revisedAfterSend && expected.Any(item => !SourceSnapshot.SameVersion(item.Source, source)
                    && HasAsrAttempts(item.Recording.Id)))) return false;

            if (knownDuplicateId is { } target && (expectedDuplicate is null
                || FindRecording(target) is not { } duplicate || duplicate.ContentHash != expectedDuplicate.ContentHash
                || GetRecordingExclusion(target) is not null))
                return false;
            if (!expected.Any(item => item.Recording.Id == next.Id)
                && (FindRecording(next.Id) is not null || RecordingWasRemoved(connection, next.Id))) return false;
            if (!imported && SourceWasRemoved(connection, source)) return false;

            saved = SaveRecording(next, source, knownDuplicateId, exclusion);
            return true;
        }
    }

    internal bool TrySaveScannedDuration(Recording expected, long duration)
    {
        lock (gate)
        {
            var current = FindRecording(expected.Id);
            if (current is not { State: RecordingState.Ready, DurationMs: null }
                || current.SnapshotPath != expected.SnapshotPath || current.ContentHash != expected.ContentHash
                || GetRecordingExclusion(expected.Id) is not null)
                return false;
            SaveRecording(current with { DurationMs = duration });
            return true;
        }
    }

    private static bool SamePayload<T>(T first, T second) =>
        JsonSerializer.Serialize(first) == JsonSerializer.Serialize(second);

    private static bool SourceWasRemoved(SqliteConnection connection, SourceVersion source)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM removed_source_versions WHERE stamp=$stamp)";
        command.Parameters.AddWithValue("$stamp", SourceStamp(source));
        return Convert.ToInt32(command.ExecuteScalar()) != 0;
    }

    private static bool RecordingWasRemoved(SqliteConnection connection, Guid id)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM removed_recording_ids WHERE id=$id)";
        command.Parameters.AddWithValue("$id", id.ToString());
        return Convert.ToInt32(command.ExecuteScalar()) != 0;
    }

    internal bool HasAsrAttempts(Guid recordingId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS (
                SELECT 1 FROM chunks JOIN attempts ON attempts.chunk_id = chunks.id
                WHERE chunks.recording_id = $recording)
            """;
        command.Parameters.AddWithValue("$recording", recordingId.ToString());
        return Convert.ToInt32(command.ExecuteScalar()) != 0;
    }
}
