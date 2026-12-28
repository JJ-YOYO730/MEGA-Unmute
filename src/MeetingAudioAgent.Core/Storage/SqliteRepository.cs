using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Domain;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Meetings;
namespace MeetingAudioAgent.Core.Storage;

internal sealed record MergeInput(Recording Recording, IReadOnlyList<Chunk> Chunks, SourceVersion? VerifiedSource);

public sealed class MissingTranscriptLinesException(IReadOnlyList<Guid> missingIds) : KeyNotFoundException("部分转写原句已移除。")
{
    public IReadOnlyList<Guid> MissingIds { get; } = missingIds;
}

public sealed partial class SqliteRepository(AppPaths paths)
{
    public AppPaths Paths { get; } = paths;
    private readonly object gate = new();
    private SqliteConnection Open() => SqliteDatabase.Open(Paths.DatabasePath);
    public void Initialize()
    {
        lock (gate)
        {
            Paths.EnsureDirectories(); using var c = Open(); using var check = c.CreateCommand(); check.CommandText = "PRAGMA user_version"; var version = Convert.ToInt32(check.ExecuteScalar()); if (version > 3) throw new InvalidDataException("数据库由较新版本创建");
            if (version == 3)
            {
                check.CommandText = SpeakerExclusionSchema + RecordingLibrarySchema + VoiceProfilesSchema + VoiceCorrectionSchema + LegacyVoiceReviewSchema + SourceRevisionSchema;
                check.ExecuteNonQuery();
                using var migration = c.BeginTransaction(deferred: false);
                BackfillOverlapGroupNames(c, migration);
                migration.Commit();
                return;
            }
            using (var count = c.CreateCommand()) { count.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table'"; if (Convert.ToInt32(count.ExecuteScalar()) > 0) { using var backup = new SqliteConnection($"Data Source={Paths.DatabasePath}.backup-{DateTime.UtcNow:yyyyMMddHHmmssfff}"); backup.Open(); c.BackupDatabase(backup); } }
            using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = """
        CREATE TABLE IF NOT EXISTS recordings(id TEXT PRIMARY KEY, hash TEXT, config TEXT NOT NULL, payload TEXT NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS recording_content_config ON recordings(hash,config) WHERE hash IS NOT NULL;
        CREATE TABLE IF NOT EXISTS sources(id TEXT PRIMARY KEY, recording_id TEXT NOT NULL REFERENCES recordings(id), path TEXT NOT NULL, payload TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS chunks(id TEXT PRIMARY KEY,recording_id TEXT NOT NULL REFERENCES recordings(id),config TEXT NOT NULL,ordinal INTEGER NOT NULL,payload TEXT NOT NULL,UNIQUE(recording_id,config,ordinal));
        CREATE TABLE IF NOT EXISTS attempts(id TEXT PRIMARY KEY,chunk_id TEXT NOT NULL REFERENCES chunks(id),number INTEGER NOT NULL,payload TEXT NOT NULL,UNIQUE(chunk_id,number));
        CREATE TABLE IF NOT EXISTS utterances(id TEXT PRIMARY KEY,recording_id TEXT NOT NULL REFERENCES recordings(id),chunk_id TEXT NOT NULL REFERENCES chunks(id),ordinal INTEGER NOT NULL,payload TEXT NOT NULL,UNIQUE(chunk_id,ordinal));
        CREATE TABLE IF NOT EXISTS identity_changes(id TEXT PRIMARY KEY,utterance_id TEXT NOT NULL,payload TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS confirmations(path TEXT PRIMARY KEY,payload TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS text_changes(id TEXT PRIMARY KEY,utterance_id TEXT NOT NULL,payload TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS scan_baselines(path TEXT PRIMARY KEY,payload TEXT NOT NULL);
        PRAGMA user_version=3;
        """; cmd.ExecuteNonQuery(); cmd.CommandText = SpeakerExclusionSchema + RecordingLibrarySchema + VoiceProfilesSchema + VoiceCorrectionSchema + LegacyVoiceReviewSchema + SourceRevisionSchema; cmd.ExecuteNonQuery();
            BackfillOverlapGroupNames(c, tx);
            tx.Commit();
        }
    }
    private static void BackfillOverlapGroupNames(SqliteConnection db, SqliteTransaction tx)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT OR IGNORE INTO voice_migrations(name) VALUES('overlap-group-names-v1')";
        if (command.ExecuteNonQuery() == 0) return;
        command.CommandText = """
            SELECT DISTINCT recording_id FROM utterances
            WHERE json_extract(payload,'$.IsOverlapping') = 1 AND json_extract(payload,'$.MeetingSpeakerKey') IS NOT NULL
            """;
        var ids = new List<Guid>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) ids.Add(reader.GetGuid(0));
        foreach (var id in ids) RefreshGroupInheritance(db, tx, id);
    }
    public Recording SaveRecording(Recording recording, SourceVersion? source = null, Guid? knownDuplicateId = null) =>
        SaveRecording(recording, source, knownDuplicateId, null);

    internal Recording SaveRecording(Recording recording, SourceVersion? source, Guid? knownDuplicateId, RecordingExclusion? exclusion)
    {
        lock (gate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            var saved = SaveRecording(c, tx, recording, source, knownDuplicateId, exclusion);
            tx.Commit();
            return saved;
        }
    }

    private static Recording SaveRecording(SqliteConnection c, SqliteTransaction tx, Recording recording,
        SourceVersion? source = null, Guid? knownDuplicateId = null, RecordingExclusion? exclusion = null)
    {
        var incomingId = recording.Id;
        if (knownDuplicateId is not null || recording.ContentHash is not null)
        {
            using var find = c.CreateCommand(); find.Transaction = tx;
            if (knownDuplicateId is { } target)
            {
                find.CommandText = "SELECT payload FROM recordings WHERE id=$target";
                find.Parameters.AddWithValue("$target", target.ToString());
            }
            else
            {
                find.CommandText = "SELECT payload FROM recordings WHERE hash=$h AND config=$c AND id<>$id";
                find.Parameters.AddWithValue("$h", recording.ContentHash!);
                find.Parameters.AddWithValue("$c", recording.ConfigVersion);
                find.Parameters.AddWithValue("$id", recording.Id.ToString());
            }
            if (find.ExecuteScalar() is string existing)
            {
                var old = JsonSerializer.Deserialize<Recording>(existing)!;
                var usableSnapshot = old.ContentHash == recording.ContentHash && !File.Exists(old.SnapshotPath) && File.Exists(recording.SnapshotPath)
                    ? recording.SnapshotPath : old.SnapshotPath;
                recording = old with { DurationMs = old.DurationMs ?? recording.DurationMs, SnapshotPath = usableSnapshot };
            }
            else if (knownDuplicateId is not null) throw new InvalidOperationException("已有录音已变更，请重新导入核对。");
        }
        using (var cmd = c.CreateCommand())
        {
            // Preserve the original insertion time on every update, including its absence in older rows.
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO recordings(id,hash,config,payload) VALUES($id,$hash,$config,$payload)
                ON CONFLICT(id) DO UPDATE SET hash=excluded.hash,config=excluded.config,
                    payload=json_patch(
                        CASE WHEN json_extract(recordings.payload,'$.MergedPageCandidatesRevoked')=1
                             THEN json_set(excluded.payload,'$.MergedPageCandidatesRevoked',json('true'))
                             WHEN json_extract(recordings.payload,'$.Capture.MeetingPageSpeakerLabelsRevoked')=1
                             THEN json_set(excluded.payload,'$.Capture.MeetingPageSpeakerLabelsRevoked',json('true'))
                             ELSE excluded.payload END,
                        json_object('CreatedAt',json_extract(recordings.payload,'$.CreatedAt')))
                RETURNING json_quote(json_extract(payload,'$.CreatedAt'))
                """;
            cmd.Parameters.AddWithValue("$id", recording.Id.ToString());
            cmd.Parameters.AddWithValue("$hash", (object?)recording.ContentHash ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$config", recording.ConfigVersion);
            cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(recording));
            recording = recording with { CreatedAt = JsonSerializer.Deserialize<DateTimeOffset?>((string)cmd.ExecuteScalar()!) };
        }
        if (source is not null) { using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "INSERT INTO sources(id,recording_id,path,payload) VALUES($id,$r,$p,$j) ON CONFLICT(id) DO UPDATE SET recording_id=excluded.recording_id,path=excluded.path,payload=excluded.payload"; cmd.Parameters.AddWithValue("$id", source.Id.ToString()); cmd.Parameters.AddWithValue("$r", recording.Id.ToString()); cmd.Parameters.AddWithValue("$p", source.Path); cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(source)); cmd.ExecuteNonQuery(); }
        if (incomingId != recording.Id)
        {
            using var original = c.CreateCommand(); original.Transaction = tx; original.CommandText = "SELECT payload FROM recordings WHERE id=$id"; original.Parameters.AddWithValue("$id", incomingId.ToString());
            var candidate = original.ExecuteScalar() is string payload ? JsonSerializer.Deserialize<Recording>(payload) : null;
            if (candidate?.State is RecordingState.Discovered or RecordingState.WaitingStable or RecordingState.WaitingConfirmation or RecordingState.Ready)
            {
                using var cleanup = c.CreateCommand(); cleanup.Transaction = tx; cleanup.CommandText = "DELETE FROM recordings WHERE id=$id AND NOT EXISTS(SELECT 1 FROM sources WHERE recording_id=$id) AND NOT EXISTS(SELECT 1 FROM chunks WHERE recording_id=$id)"; cleanup.Parameters.AddWithValue("$id", incomingId.ToString()); cleanup.ExecuteNonQuery();
            }
        }
        if (exclusion is not null && incomingId == recording.Id) SaveExclusion(c, tx, exclusion);
        return recording;
    }

    private IReadOnlyList<T> Read<T>(string table, string? where = null, string? value = null, string? order = null)
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = $"SELECT payload FROM {table}" + (where is null ? "" : $" WHERE {where}=$v") + (order is null ? "" : $" ORDER BY {order}"); if (where is not null) cmd.Parameters.AddWithValue("$v", value!); using var r = cmd.ExecuteReader(); var result = new List<T>(); while (r.Read()) result.Add(JsonSerializer.Deserialize<T>(r.GetString(0))!); return result;
    }
    private void Write<T>(string sql, T item, params (string, object)[] parameters) { lock (gate) { using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(item)); foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value); cmd.ExecuteNonQuery(); } }
    public IReadOnlyList<Recording> GetRecordings() => Read<Recording>("recordings");
    /// <summary>Read an ordered transcript snapshot without changing any ASR state.</summary>
    public IReadOnlyList<RecordingTranscriptSnapshot> GetRecordingTranscriptSnapshots() => GetRecordingTranscriptSnapshots(null);

    internal IReadOnlyList<RecordingTranscriptSnapshot> GetRecordingTranscriptSnapshots(Guid? recordingId,
        IReadOnlyCollection<Guid>? selection = null, bool forMinutesImport = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (selection is { Count: 0 }) return [];
        var selected = selection is null ? null : JsonSerializer.Serialize(selection);
        using var c = Open(); using var tx = c.BeginTransaction(deferred: true);
        IReadOnlyList<T> Rows<T>(string table)
        {
            using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            var recordingKey = table == "recordings" ? "id" : "recording_id";
            // Only the minutes projection can omit the raw ASR envelope. Keep the same
            // transaction and filters as public snapshots, including for merged recordings.
            var lean = forMinutesImport && table == "utterances";
            var readUtf8 = false;
            if (lean)
            {
                // SQLite exposes raw TEXT bytes in the database encoding. UTF-16 libraries
                // must still use the provider's string conversion.
                cmd.CommandText = "PRAGMA encoding";
                readUtf8 = cmd.ExecuteScalar() is "UTF-8";
            }
            var payload = lean ? "json_remove(payload, '$.OriginalWordsJson', '$.OriginalSentenceText')" : "payload";
            cmd.CommandText = $"SELECT {payload} FROM {table} WHERE {recordingKey} NOT IN (SELECT recording_id FROM recording_exclusions)";
            if (recordingId.HasValue)
            {
                cmd.CommandText += $" AND {recordingKey}=$id";
                cmd.Parameters.AddWithValue("$id", recordingId.Value.ToString());
            }
            else if (selected is not null)
            {
                cmd.CommandText += $" AND {recordingKey} IN (SELECT value FROM json_each($selection))";
                cmd.Parameters.AddWithValue("$selection", selected);
            }
            using var reader = cmd.ExecuteReader(); var result = new List<T>();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                result.Add(readUtf8
                    ? JsonSerializer.Deserialize<T>(reader.GetFieldValue<byte[]>(0))!
                    : JsonSerializer.Deserialize<T>(reader.GetString(0))!);
            }
            return result;
        }
        var recordings = Rows<Recording>("recordings"); var chunks = Rows<Chunk>("chunks");
        var utterances = Rows<Utterance>("utterances");
        var exclusions = Rows<SpeakerExclusion>("recording_speaker_exclusions").ToLookup(exclusion => exclusion.RecordingId);
        var chunksByRecording = chunks.ToLookup(chunk => chunk.RecordingId);
        var utterancesByRecording = utterances.ToLookup(line => line.RecordingId);
        var sources = new List<(Guid RecordingId, SourceVersion Source)>();
        using (var sourceCommand = c.CreateCommand())
        {
            sourceCommand.Transaction = tx; sourceCommand.CommandText = "SELECT recording_id,payload FROM sources WHERE recording_id NOT IN (SELECT recording_id FROM recording_exclusions)";
            if (recordingId.HasValue)
            {
                sourceCommand.CommandText += " AND recording_id=$id";
                sourceCommand.Parameters.AddWithValue("$id", recordingId.Value.ToString());
            }
            else if (selected is not null)
            {
                sourceCommand.CommandText += " AND recording_id IN (SELECT value FROM json_each($selection))";
                sourceCommand.Parameters.AddWithValue("$selection", selected);
            }
            using var reader = sourceCommand.ExecuteReader();
            while (reader.Read()) sources.Add((Guid.Parse(reader.GetString(0)), JsonSerializer.Deserialize<SourceVersion>(reader.GetString(1))!));
        }
        var byRecording = sources.ToLookup(item => item.RecordingId, item => item.Source);
        var result = recordings.Select(recording =>
        {
            ct.ThrowIfCancellationRequested();
            var orderedChunks = chunksByRecording[recording.Id].OrderBy(chunk => chunk.Index).ToArray();
            var filter = new TranscriptSpeechFilter(exclusions[recording.Id].ToArray());
            var projection = TranscriptSpeechProjection.Build(recording, orderedChunks, utterancesByRecording[recording.Id].ToArray());
            var orderedLines = filter.Visible(projection.Visible);
            return new RecordingTranscriptSnapshot(recording, orderedChunks, orderedLines,
                byRecording[recording.Id].ToArray())
            {
                SpeakerExclusionVersion = filter.Version,
                MeetingPageAttributionTimeline = recording.Capture?.DingTalkSpeakerSamples is { Count: > 0 }
                    ? projection.Visible : null
            };
        }).ToArray();
        tx.Commit(); return result;
    }
    public bool HasScanBaseline(string inputScope) => Read<string>("scan_baselines", "path", inputScope).Count > 0;
    public void SaveScanBaseline(string inputScope) => Write("INSERT INTO scan_baselines(path,payload) VALUES($path,$payload) ON CONFLICT(path) DO NOTHING", DateTimeOffset.UtcNow.ToString("O"), ("$path", inputScope));
    internal IReadOnlySet<Guid> GetVoiceMatchCheckpoints(string revision)
    {
        lock (gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT chunk_id FROM voice_match_checkpoints WHERE revision=$revision";
            command.Parameters.AddWithValue("$revision", revision);
            using var reader = command.ExecuteReader();
            var completed = new HashSet<Guid>();
            while (reader.Read()) completed.Add(Guid.Parse(reader.GetString(0)));
            return completed;
        }
    }
    internal void SaveVoiceMatchCheckpoints(IReadOnlyList<Guid> chunkIds, string revision)
    {
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO voice_match_checkpoints(chunk_id,revision)
                SELECT $chunk,$revision WHERE EXISTS (SELECT 1 FROM chunks WHERE id=$chunk)
                ON CONFLICT(chunk_id) DO UPDATE SET revision=excluded.revision;
                """;
            var chunk = command.Parameters.Add("$chunk", SqliteType.Text);
            command.Parameters.AddWithValue("$revision", revision);
            foreach (var id in chunkIds)
            {
                chunk.Value = id.ToString();
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }
    public void SaveTextChange(TextChange change) => Write("INSERT INTO text_changes(id,utterance_id,payload) VALUES($id,$u,$payload)", change, ("$id", change.Id.ToString()), ("$u", change.UtteranceId.ToString()));
    public IReadOnlyList<TextChange> GetTextChanges(Guid utteranceId) => Read<TextChange>("text_changes", "utterance_id", utteranceId.ToString(), "rowid");
    public void SavePreparedChunks(Recording recording, IReadOnlyList<Chunk> chunks)
    {
        if (chunks.Count == 0 || chunks.Any(c => c.RecordingId != recording.Id)) throw new ArgumentException("分片清单为空或不属于当前录音");
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            foreach (var chunk in chunks) InsertChunk(c, tx, chunk);
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE recordings SET payload=CASE
                        WHEN json_extract(payload,'$.MergedPageCandidatesRevoked')=1
                        THEN json_set($j,'$.MergedPageCandidatesRevoked',json('true'))
                        WHEN json_extract(payload,'$.Capture.MeetingPageSpeakerLabelsRevoked')=1
                        THEN json_set($j,'$.Capture.MeetingPageSpeakerLabelsRevoked',json('true'))
                        ELSE $j END WHERE id=$id
                    """;
                cmd.Parameters.AddWithValue("$id", recording.Id.ToString());
                var state = chunks.All(chunk => chunk.State == ChunkState.Completed) ? RecordingState.Completed : RecordingState.Transcribing;
                cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(recording with
                {
                    State = state, DurationMs = chunks.Max(chunk => chunk.StartMs + chunk.DurationMs), Error = null
                }));
                if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("录音不存在");
            }
            tx.Commit();
        }
    }
    private static void InsertChunk(SqliteConnection connection, SqliteTransaction transaction, Chunk chunk)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO chunks(id,recording_id,config,ordinal,payload) VALUES($id,$r,$c,$i,$j)";
        command.Parameters.AddWithValue("$id", chunk.Id.ToString());
        command.Parameters.AddWithValue("$r", chunk.RecordingId.ToString());
        command.Parameters.AddWithValue("$c", chunk.ConfigVersion);
        command.Parameters.AddWithValue("$i", chunk.Index);
        command.Parameters.AddWithValue("$j", JsonSerializer.Serialize(chunk));
        command.ExecuteNonQuery();
    }

    internal Recording SaveCombinedRecording(Recording recording, IReadOnlyList<Chunk> chunks,
        IReadOnlyDictionary<Guid, (Guid DestinationId, long OffsetMs)> transcriptChunks, IReadOnlyList<MergeInput>? inputs = null)
    {
        if (recording.SegmentRecordingIds is not { Count: >= 2 } parts || chunks.Count == 0
            || chunks.Any(chunk => chunk.RecordingId != recording.Id || chunk.SourceRecordingId is not { } origin || !parts.Contains(origin)))
            throw new ArgumentException("合并录音缺少对应的原始片段。");
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            if (inputs is not null)
            {
                // Decoding can take time. Claim the write transaction before rechecking the plan
                // and copying the latest edits/exclusions from exactly its original chunks.
                using var existing = connection.CreateCommand();
                existing.Transaction = transaction;
                existing.CommandText = """
                    SELECT r.payload, e.recording_id FROM recordings r LEFT JOIN recording_exclusions e ON e.recording_id=r.id
                    WHERE json_extract(r.payload,'$.SegmentRecordingIds')=json($parts) ORDER BY e.recording_id IS NOT NULL LIMIT 1
                    """;
                existing.Parameters.AddWithValue("$parts", JsonSerializer.Serialize(parts));
                using (var reader = existing.ExecuteReader())
                    if (reader.Read())
                    {
                        if (!reader.IsDBNull(1)) throw new InvalidOperationException("这组录音已有合并会议，请在回收站或已筛除录音中恢复后查看。");
                        return JsonSerializer.Deserialize<Recording>(reader.GetString(0))!;
                    }
                foreach (var input in inputs) ValidateMergeInput(connection, transaction, input);
            }
            ProtectSharedMergeSegments(connection, transaction, parts);
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO recordings(id,hash,config,payload) VALUES($id,$hash,$config,$payload)";
                command.Parameters.AddWithValue("$id", recording.Id.ToString());
                command.Parameters.AddWithValue("$hash", recording.ContentHash!);
                command.Parameters.AddWithValue("$config", recording.ConfigVersion);
                command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(recording));
                command.ExecuteNonQuery();
            }
            foreach (var chunk in chunks) InsertChunk(connection, transaction, chunk);
            CopyCombinedTranscript(connection, transaction, recording.Id, parts, chunks, transcriptChunks);
            // Starting the combined recording processes its pending chunks. Keep individual source entries
            // available for inspection and give their pending audio one queue owner.
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "UPDATE recordings SET payload=json_set(payload,'$.AutoEligible',json('false'),'$.CombinedRecordingId',$combined) WHERE id IN (SELECT value FROM json_each($parts))";
                command.Parameters.AddWithValue("$combined", recording.Id.ToString());
                command.Parameters.AddWithValue("$parts", JsonSerializer.Serialize(parts));
                command.ExecuteNonQuery();
            }
            transaction.Commit();
            return recording;
        }
    }

    private static void ValidateMergeInput(SqliteConnection connection, SqliteTransaction transaction, MergeInput input)
    {
        var id = input.Recording.Id;
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = "SELECT payload FROM recordings WHERE id=$id AND NOT EXISTS(SELECT 1 FROM recording_exclusions WHERE recording_id=$id)";
        query.Parameters.AddWithValue("$id", id.ToString());
        // Deserialization allocates a new list of observations. Compare by value without
        // serializing up to 96,000 samples twice while holding the merge transaction.
        var saved = query.ExecuteScalar() is string json ? JsonSerializer.Deserialize<Recording>(json) : null;
        bool sameRecording = saved == input.Recording;
        if (!sameRecording && saved?.Capture?.DingTalkSpeakerSamples is { } current &&
            input.Recording.Capture?.DingTalkSpeakerSamples is { } expected && current.Count == expected.Count)
        {
            sameRecording = (saved with { Capture = saved.Capture with { DingTalkSpeakerSamples = expected } }) == input.Recording
                && current.SequenceEqual(expected);
        }
        var chunks = ReadRecordingRows<Chunk>(connection, transaction, "chunks", id);
        // Chunk includes list-valued speech ranges; compare their contents as well as the chunk IDs.
        bool sameChunks = chunks.Count == input.Chunks.Count && JsonSerializer.Serialize(chunks.OrderBy(c => c.Index))
            == JsonSerializer.Serialize(input.Chunks.OrderBy(c => c.Index));
        if (!sameRecording || !sameChunks || input.VerifiedSource is { } source
            && !ReadRecordingRows<SourceVersion>(connection, transaction, "sources", id).Contains(source))
            throw new InvalidOperationException("原始录音或片段在合并期间已变化，请刷新后重试。");
    }
    public Recording GetRecording(Guid id) => Read<Recording>("recordings", "id", id.ToString()).Single();
    public IReadOnlyList<SourceVersion> GetSources(Guid recordingId) => Read<SourceVersion>("sources", "recording_id", recordingId.ToString());
    public void SaveChunk(Chunk chunk) => Write("INSERT INTO chunks(id,recording_id,config,ordinal,payload) VALUES($id,$r,$c,$i,$payload) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload", chunk, ("$id", chunk.Id.ToString()), ("$r", chunk.RecordingId.ToString()), ("$c", chunk.ConfigVersion), ("$i", chunk.Index));
    public IReadOnlyList<Chunk> GetChunks(Guid? recordingId = null) => Read<Chunk>("chunks", recordingId.HasValue ? "recording_id" : null, recordingId?.ToString(), "ordinal");
    public void SaveAttempt(Attempt attempt) => Write("INSERT INTO attempts(id,chunk_id,number,payload) VALUES($id,$c,$n,$payload) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload", attempt, ("$id", attempt.Id.ToString()), ("$c", attempt.ChunkId.ToString()), ("$n", attempt.Number));
    public IReadOnlyList<Attempt> GetAttempts(Guid? chunkId = null) => Read<Attempt>("attempts", chunkId.HasValue ? "chunk_id" : null, chunkId?.ToString(), "number");
    public void SaveUtterances(IEnumerable<Utterance> utterances)
    {
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            foreach (var utterance in utterances) SaveUtterance(connection, transaction, utterance);
            transaction.Commit();
        }
    }
    private static void SaveUtterance(SqliteConnection connection, SqliteTransaction transaction, Utterance utterance)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO utterances(id,recording_id,chunk_id,ordinal,payload) VALUES($id,$r,$c,$i,$j) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload";
        command.Parameters.AddWithValue("$id", utterance.Id.ToString());
        command.Parameters.AddWithValue("$r", utterance.RecordingId.ToString());
        command.Parameters.AddWithValue("$c", utterance.ChunkId.ToString());
        command.Parameters.AddWithValue("$i", utterance.Index);
        command.Parameters.AddWithValue("$j", JsonSerializer.Serialize(utterance));
        command.ExecuteNonQuery();
    }
    public IReadOnlyList<Utterance> GetUtterances(Guid recordingId) => Read<Utterance>("utterances", "recording_id", recordingId.ToString(), "rowid");
    public IReadOnlyList<Guid> ApplyVoiceMatch(IEnumerable<Guid> utteranceIds, VoiceMatchResult match, bool onlyUnassigned = false)
        => ApplyVoiceMatch(utteranceIds, match, onlyUnassigned, null);
    internal IReadOnlyList<Guid> ApplyVoiceMatch(IEnumerable<Guid> utteranceIds, VoiceMatchResult match, bool onlyUnassigned,
        Guid? verifiedMicrophonePersonId, float? selfScore = null, IReadOnlySet<Guid>? covered = null)
        => MutateUtterances(utteranceIds.ToHashSet(), current =>
        {
            if (current.IsLocked || current.ExplicitlyClearedIdentity || current.IdentitySource == IdentitySource.Manual
                || (onlyUnassigned && current.PersonId is not null && current.GroupInheritedPersonId is null)) return null;
            var hasEvidence = covered?.Contains(current.Id) == true;
            var next = current with
            {
                SuggestedPersonId = match.PersonId,
                GroupInheritedPersonId = match.PersonId.HasValue ? null : current.GroupInheritedPersonId,
                VerifiedMicrophonePersonId = hasEvidence ? verifiedMicrophonePersonId : null,
                MicrophoneSelfScore = hasEvidence ? selfScore : null,
                IdentitySource = current.ManualPersonId.HasValue ? IdentitySource.Manual : match.PersonId.HasValue ? IdentitySource.Suggested
                    : current.GroupInheritedPersonId.HasValue ? IdentitySource.GroupInherited : IdentitySource.Unknown
            };
            return next == current ? null : next;
        }, refreshGroupNames: true);
    internal bool RestoreMicrophoneSpeech(Guid recordingId, Guid utteranceId) =>
        MutateUtterances(new HashSet<Guid> { utteranceId }, line => line.RecordingId == recordingId && !line.MicrophoneFilterRestored
            ? line with { MicrophoneFilterRestored = true } : null).Count != 0;
    public IReadOnlyList<Guid> UpdateUtteranceText(Guid utteranceId, string? editedText)
        => UpdateUtteranceTexts([(utteranceId, editedText)]);

    internal IReadOnlyList<Guid> UpdateUtteranceTexts(IReadOnlyList<(Guid UtteranceId, string? EditedText)> edits, CancellationToken ct = default)
    {
        var values = new Dictionary<Guid, string?>();
        foreach (var (id, text) in edits) values[id] = text;
        return MutateUtterances(values.Keys.ToHashSet(), current =>
            current with { EditedText = values[current.Id] }, (c, tx, previous, next) =>
        {
            ct.ThrowIfCancellationRequested();
            var change = new TextChange(Guid.NewGuid(), previous.Id, previous.EditedText, next.EditedText, DateTimeOffset.UtcNow);
            InsertChange(c, tx, "text_changes", change.Id, previous.Id, change);
        }, requireAll: true);
    }
    public IReadOnlyList<Guid> AssignUtterancePerson(IEnumerable<Guid> utteranceIds, Guid? personId, bool isLocked,
        bool learnVoice = true, IReadOnlyDictionary<Guid, TimeRange>? coverage = null, string basis = "manual-lines")
        => ApplyPersonAssignment(utteranceIds, personId, isLocked, learnVoice, coverage, basis, null);

    internal IReadOnlyList<Guid> ApplyPersonAssignment(IEnumerable<Guid> utteranceIds, Guid? personId, bool isLocked,
        bool learnVoice, IReadOnlyDictionary<Guid, TimeRange>? coverage, string basis, TranscriptReviewCommit? review)
        => MutateUtterances(utteranceIds.ToHashSet(), current => current with
        {
            VoiceEnrollmentSuppressed = !learnVoice || (coverage is not null && !coverage.ContainsKey(current.Id))
                || (review is not null && (!review.Learn.Contains(current.Id) ||
                    AgentEngine.TranscriptReviewLearningReason(current) is not null)),
            VoiceEnrollmentStartMs = coverage?.GetValueOrDefault(current.Id)?.StartMs,
            VoiceEnrollmentEndMs = coverage?.GetValueOrDefault(current.Id)?.EndMs,
            VoiceRecheckPending = false,
            VoiceConfirmationBasis = basis,
            PrincipalSpeakerRanges = personId is null || !current.IsOverlapping ? null
                : coverage?.GetValueOrDefault(current.Id) is { } clip ? [clip]
                : current.PersonId == personId ? current.PrincipalSpeakerRanges : null,
            ManualPersonId = personId,
            GroupInheritedPersonId = null,
            SuggestedPersonId = null,
            AdvisoryPersonId = null,
            VoiceAdvisedAtUnixMs = null,
            ExplicitlyClearedIdentity = !personId.HasValue,
            VerifiedMicrophonePersonId = null,
            MicrophoneSelfScore = null,
            IdentitySource = personId.HasValue ? IdentitySource.Manual : IdentitySource.Unknown,
            IsLocked = isLocked
        }, (c, tx, previous, next) =>
        {
            var (auditId, correctionAt) = InsertIdentityChange(c, tx, previous, next, "人工指定");
            review?.Record(previous, next, auditId, correctionAt);
        }, refreshGroupNames: true, requireAll: review is not null);
    public IReadOnlyList<Guid> ReplacePersonReferences(Guid sourcePersonId, Guid? targetPersonId, string reason)
        => MutateUtterances(null, current =>
        {
            if (current.ManualPersonId != sourcePersonId && current.SuggestedPersonId != sourcePersonId
                && current.GroupInheritedPersonId != sourcePersonId && current.MeetingMatchedPersonId != sourcePersonId
                && current.AdvisoryPersonId != sourcePersonId && current.RejectedVoicePersonIds?.Contains(sourcePersonId) != true) return null;
            var clearAdvisory = current.AdvisoryPersonId == sourcePersonId;
            var rejected = current.RejectedVoicePersonIds?.Where(id => id != sourcePersonId).ToHashSet();
            if (current.RejectedVoicePersonIds?.Contains(sourcePersonId) == true && targetPersonId is { } target)
                rejected!.Add(target);
            var next = current with
            {
                ManualPersonId = current.ManualPersonId == sourcePersonId ? targetPersonId : current.ManualPersonId,
                SuggestedPersonId = current.SuggestedPersonId == sourcePersonId ? targetPersonId : current.SuggestedPersonId,
                GroupInheritedPersonId = current.GroupInheritedPersonId == sourcePersonId ? targetPersonId : current.GroupInheritedPersonId,
                MeetingMatchedPersonId = current.MeetingMatchedPersonId == sourcePersonId ? targetPersonId : current.MeetingMatchedPersonId,
                AdvisoryPersonId = clearAdvisory ? null : current.AdvisoryPersonId,
                VoiceAdvisedAtUnixMs = clearAdvisory ? null : current.VoiceAdvisedAtUnixMs,
                RejectedVoicePersonIds = rejected is { Count: > 0 } ? rejected.Order().ToArray() : null,
                VerifiedMicrophonePersonId = current.VerifiedMicrophonePersonId == sourcePersonId ? null : current.VerifiedMicrophonePersonId
            };
            return next with { IdentitySource = next.ManualPersonId.HasValue ? IdentitySource.Manual : next.SuggestedPersonId.HasValue ? IdentitySource.Suggested
                : next.GroupInheritedPersonId.HasValue ? IdentitySource.GroupInherited : IdentitySource.Unknown };
        }, (c, tx, previous, next) => InsertIdentityChange(c, tx, previous, next, reason), refreshGroupNames: true);
    private IReadOnlyList<Guid> MutateUtterances(IReadOnlySet<Guid>? ids, Func<Utterance, Utterance?> mutate,
        Action<SqliteConnection, SqliteTransaction, Utterance, Utterance>? audit = null, Guid? recordingId = null,
        bool refreshGroupNames = false, bool requireAll = false)
    {
        if (ids is { Count: 0 }) return [];
        lock (gate)
        {
            using var c = Open();
            // BEGIN IMMEDIATE serializes the read/modify/write across repository instances as well as callers.
            using var tx = c.BeginTransaction(deferred: false);
            var current = new List<Utterance>();
            using (var read = c.CreateCommand())
            {
                read.Transaction = tx; read.CommandText = "SELECT payload FROM utterances";
                if (recordingId is { } recording)
                {
                    read.CommandText += " WHERE recording_id=$recording";
                    read.Parameters.AddWithValue("$recording", recording.ToString());
                }
                else if (ids is not null)
                {
                    read.CommandText += " WHERE id IN (SELECT value FROM json_each($ids))";
                    read.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
                }
                using var reader = read.ExecuteReader(); while (reader.Read()) current.Add(JsonSerializer.Deserialize<Utterance>(reader.GetString(0))!);
            }
            if (requireAll && current.Count != ids!.Count)
                throw new MissingTranscriptLinesException(ids.Except(current.Select(line => line.Id)).ToArray());
            var changed = new HashSet<Guid>();
            foreach (var previous in current)
            {
                var next = mutate(previous); if (next is null) continue;
                using var update = c.CreateCommand(); update.Transaction = tx; update.CommandText = "UPDATE utterances SET payload=$payload WHERE id=$id"; update.Parameters.AddWithValue("$id", previous.Id.ToString()); update.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(next)); update.ExecuteNonQuery();
                audit?.Invoke(c, tx, previous, next); changed.Add(next.RecordingId);
            }
            if (refreshGroupNames)
                foreach (var id in changed) RefreshGroupInheritance(c, tx, id);
            tx.Commit(); return changed.ToArray();
        }
    }
    private static (Guid AuditId, string? CorrectionAt) InsertIdentityChange(SqliteConnection c, SqliteTransaction tx, Utterance previous, Utterance next, string reason)
    {
        var correctionAt = reason == "人工指定" ? RecordVoiceCorrection(c, tx, previous, next) : null;
        var change = new IdentityChange(Guid.NewGuid(), previous.Id, previous.PersonId, next.PersonId, next.IdentitySource, DateTimeOffset.UtcNow, reason);
        InsertChange(c, tx, "identity_changes", change.Id, previous.Id, change);
        return (change.Id, correctionAt);
    }
    private static void InsertChange<T>(SqliteConnection c, SqliteTransaction tx, string table, Guid id, Guid utteranceId, T change)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = $"INSERT INTO {table}(id,utterance_id,payload) VALUES($id,$u,$payload)"; cmd.Parameters.AddWithValue("$id", id.ToString()); cmd.Parameters.AddWithValue("$u", utteranceId.ToString()); cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(change)); cmd.ExecuteNonQuery();
    }
    public Recording RefreshRecordingState(Guid recordingId)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            Recording recording;
            using (var read = c.CreateCommand()) { read.Transaction = tx; read.CommandText = "SELECT payload FROM recordings WHERE id=$id"; read.Parameters.AddWithValue("$id", recordingId.ToString()); recording = read.ExecuteScalar() is string payload ? JsonSerializer.Deserialize<Recording>(payload)! : throw new KeyNotFoundException("录音不存在"); }
            var chunks = new List<Chunk>();
            using (var read = c.CreateCommand()) { read.Transaction = tx; read.CommandText = "SELECT payload FROM chunks WHERE recording_id=$id ORDER BY ordinal"; read.Parameters.AddWithValue("$id", recordingId.ToString()); using var reader = read.ExecuteReader(); while (reader.Read()) chunks.Add(JsonSerializer.Deserialize<Chunk>(reader.GetString(0))!); }
            if (chunks.Count > 0)
            {
                var state = chunks.Any(chunk => chunk.State == ChunkState.SourceChanged) ? RecordingState.SourceChanged : chunks.Any(chunk => chunk.State == ChunkState.Uncertain) ? RecordingState.Uncertain : chunks.All(chunk => chunk.State == ChunkState.Completed) ? RecordingState.Completed : chunks.Any(chunk => chunk.State is ChunkState.Pending or ChunkState.Requesting or ChunkState.ResponseSaved) ? RecordingState.Transcribing : chunks.Any(chunk => chunk.State == ChunkState.Completed) ? RecordingState.Partial : RecordingState.Failed;
                recording = recording with { State = state, Error = chunks.FirstOrDefault(chunk => chunk.Error is not null)?.Error };
                using var update = c.CreateCommand(); update.Transaction = tx; update.CommandText = "UPDATE recordings SET payload=$payload WHERE id=$id"; update.Parameters.AddWithValue("$id", recordingId.ToString()); update.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(recording)); update.ExecuteNonQuery();
            }
            tx.Commit(); return recording;
        }
    }
    public void SaveIdentityChange(IdentityChange change) => Write("INSERT INTO identity_changes(id,utterance_id,payload) VALUES($id,$u,$payload)", change, ("$id", change.Id.ToString()), ("$u", change.UtteranceId.ToString()));
    public void SaveConfirmation(SourceVersion version) => Write("INSERT INTO confirmations(path,payload) VALUES($p,$payload) ON CONFLICT(path) DO UPDATE SET payload=excluded.payload", version, ("$p", version.Path));
    internal SourceVersion? GetConfirmation(string path) => Read<SourceVersion>("confirmations", "path", path).SingleOrDefault();
    public bool IsConfirmed(SourceVersion version) => version.Sha256 is not null && GetConfirmation(version.Path) is { } saved && Intake.SourceSnapshot.SameVersion(saved, version) && saved.Sha256 == version.Sha256;
}


