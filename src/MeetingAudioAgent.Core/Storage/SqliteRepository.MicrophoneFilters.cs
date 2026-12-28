using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Storage;

public sealed partial class SqliteRepository
{
    internal IReadOnlyDictionary<Guid, MicrophoneFilterFacts> ReadMicrophoneFilterFacts(Guid[] ids,
        IReadOnlyDictionary<Guid, MicrophoneFilterFacts> previous)
    {
        var results = new Dictionary<Guid, MicrophoneFilterFacts>(ids.Length);
        if (ids.Length == 0) return results;

        // The stamp and the data it describes must come from the same SQLite snapshot.
        // A missing stamp or a legacy/incomplete revision schema disables reuse.
        using var db = SqliteDatabase.Open(Paths.DatabasePath, readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='recording_source_revisions')
                AND (SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name IN (
                    'add_source_revision','clear_source_revision','refresh_source_revision',
                    'revision_chunks_INSERT','revision_chunks_UPDATE','revision_chunks_DELETE',
                    'revision_utterances_INSERT','revision_utterances_UPDATE','revision_utterances_DELETE'))=9,
                EXISTS(SELECT 1 FROM sqlite_master WHERE type='index' AND name='recordings_list_brief')
            """;
        bool revisions, brief;
        using (var schema = cmd.ExecuteReader())
        {
            schema.Read();
            revisions = schema.GetBoolean(0);
            brief = schema.GetBoolean(1);
        }

        cmd.CommandText = $"""
            SELECT target.value, r.id, e.recording_id, {(revisions ? "s.revision" : "NULL")}
            FROM json_each($ids) target
            LEFT JOIN recordings r ON r.id = target.value
            LEFT JOIN recording_exclusions e ON e.recording_id = target.value
            {(revisions ? "LEFT JOIN recording_source_revisions s ON s.recording_id = target.value" : "")}
            """;
        cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
        var changed = new List<(Guid Id, string? Revision)>();
        using (var rows = cmd.ExecuteReader())
        {
            while (rows.Read())
            {
                if (rows.IsDBNull(1)) throw new InvalidOperationException(AgentEngine.MissingTranscriptRecordingMessage);
                if (!rows.IsDBNull(2)) throw new KeyNotFoundException("这条录音当前不在录音库");
                var id = rows.GetGuid(0);
                var revision = rows.IsDBNull(3) ? null : rows.GetString(3);
                if (!string.IsNullOrEmpty(revision) && previous.TryGetValue(id, out var cached) && cached.Revision == revision)
                    results.Add(id, cached);
                else changed.Add((id, revision));
            }
        }

        if (changed.Count > 0)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = $"""
                SELECT json_remove(payload,'$.Capture.DingTalkSpeakerSamples')
                FROM recordings {(brief ? "INDEXED BY recordings_list_brief" : "")} WHERE id=$id
                """;
            var key = cmd.Parameters.Add("$id", SqliteType.Text);
            using var chunks = db.CreateCommand();
            chunks.Transaction = tx;
            chunks.CommandText = "SELECT payload FROM chunks WHERE recording_id=$id ORDER BY ordinal";
            var chunkKey = chunks.Parameters.Add("$id", SqliteType.Text);
            foreach (var (id, revision) in changed)
            {
                key.Value = chunkKey.Value = id.ToString();
                var recording = JsonSerializer.Deserialize<Recording>((string)cmd.ExecuteScalar()!)!;
                var parts = new List<Chunk>();
                using (var reader = chunks.ExecuteReader())
                    while (reader.Read()) parts.Add(JsonSerializer.Deserialize<Chunk>(reader.GetString(0))!);

                // Incomplete segments cannot contribute evidence. A merged recording can
                // still contain a complete pair, so never infer completion from its status.
                var needsLines = recording.MicrophoneSelfOnlyRequested != false &&
                    parts.Any(c => c.Channel == AudioChannel.Microphone && c.State == ChunkState.Completed) &&
                    parts.Any(c => c.Channel == AudioChannel.Computer && c.State == ChunkState.Completed);
                var raw = needsLines ? ReadRecordingRows<Utterance>(db, tx, "utterances", id) : [];
                var speech = TranscriptSpeechProjection.Build(recording, parts, raw);
                results.Add(id, new(revision, parts.Any(c => c.Channel == AudioChannel.Microphone),
                    parts.Any(c => c.Channel == AudioChannel.Mixed || c.State != ChunkState.Completed),
                    speech.MicrophoneFilterApplied, speech.Note?.Contains("无法核实本人发言") == true,
                    speech.MicrophoneFilterSafetyReason));
            }
        }
        tx.Commit();
        return results;
    }
}
