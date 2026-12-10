using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Storage;

public sealed partial class SqliteRepository
{
    private const string SpeakerExclusionSchema = """
        CREATE TABLE IF NOT EXISTS recording_speaker_exclusions (
            recording_id TEXT NOT NULL REFERENCES recordings(id) ON DELETE CASCADE,
            speaker_key TEXT NOT NULL, payload TEXT NOT NULL,
            PRIMARY KEY(recording_id,speaker_key));
        -- Per-recording reads (transcripts, follow-up evidence) otherwise scan every utterance.
        CREATE INDEX IF NOT EXISTS utterances_recording ON utterances(recording_id);
        CREATE INDEX IF NOT EXISTS utterances_suggested_person ON utterances(json_extract(payload,'$.SuggestedPersonId'),recording_id)
        WHERE json_extract(payload,'$.SuggestedPersonId') IS NOT NULL;
        """;

    internal IReadOnlyList<SpeakerExclusion> GetSpeakerExclusions(Guid recordingId) =>
        Read<SpeakerExclusion>("recording_speaker_exclusions", "recording_id", recordingId.ToString());

    private static void CopyCombinedTranscript(SqliteConnection connection, SqliteTransaction transaction,
        Guid recordingId, IReadOnlyList<Guid> parts, IReadOnlyList<Chunk> chunks,
        IReadOnlyDictionary<Guid, (Guid DestinationId, long OffsetMs)> transcriptChunks)
    {
        var idMap = new Dictionary<Guid, Guid>();
        var copied = new List<Utterance>();
        var inherited = new List<SpeakerExclusion>();
        foreach (var part in parts)
        {
            var lines = ReadRecordingRows<Utterance>(connection, transaction, "utterances", part);
            foreach (var line in lines.Where(line => transcriptChunks.ContainsKey(line.ChunkId)))
                idMap.Add(line.Id, Guid.NewGuid());
            foreach (var line in lines)
            {
                if (!transcriptChunks.TryGetValue(line.ChunkId, out var destination)) continue;
                var copy = line with
                {
                    Id = idMap[line.Id], RecordingId = recordingId, ChunkId = destination.DestinationId,
                    StartMs = line.StartMs + destination.OffsetMs, EndMs = line.EndMs + destination.OffsetMs,
                    MeetingSpeakerKey = null, MeetingSpeakerNumber = null,
                    GroupInheritedPersonId = null, MeetingMatchedPersonId = null,
                    IdentitySource = line.IdentitySource == IdentitySource.GroupInherited ? IdentitySource.Unknown : line.IdentitySource,
                    AdvisoryPersonId = null, VoiceAdvisedAtUnixMs = null,
                    ConfirmedEchoOfUtteranceId = line.ConfirmedEchoOfUtteranceId is { } echo && idMap.TryGetValue(echo, out var mapped)
                        ? mapped : null,
                    PossibleStereoEchoOfUtteranceId = line.PossibleStereoEchoOfUtteranceId is { } possible && idMap.TryGetValue(possible, out var counterpart)
                        ? counterpart : null,
                    ManualEchoOfUtteranceId = line.ManualEchoOfUtteranceId is { } manual && idMap.TryGetValue(manual, out var manualCopy)
                        ? manualCopy : null
                };
                SaveUtterance(connection, transaction, copy);
                copied.Add(copy);
            }
            inherited.AddRange(ReadRecordingRows<SpeakerExclusion>(connection, transaction, "recording_speaker_exclusions", part)
                .Where(exclusion => !exclusion.IsMeetingNoise));
        }
        using (var cache = connection.CreateCommand())
        {
            cache.Transaction = transaction;
            cache.CommandText = """
                INSERT INTO speaker_embeddings(chunk_id,speaker_key,input_version,embedding)
                SELECT $destination,speaker_key,input_version,embedding FROM speaker_embeddings WHERE chunk_id=$original
                """;
            var original = cache.Parameters.Add("$original", SqliteType.Text);
            var destination = cache.Parameters.Add("$destination", SqliteType.Text);
            foreach (var (part, copy) in transcriptChunks)
            {
                original.Value = part.ToString();
                destination.Value = copy.DestinationId.ToString();
                cache.ExecuteNonQuery();
            }
        }
        if (inherited.Count == 0) return;

        // Read source turns and rules within the same write transaction. The merged transcript must
        // never be visible from another connection before those rules have been remapped.
        var ordinals = chunks.ToDictionary(chunk => chunk.Id, chunk => chunk.Index);
        var remapped = new List<SpeakerExclusion>();
        foreach (var source in inherited)
        {
            var key = source.Key;
            var name = source.Name;
            if (key.StartsWith("chunk:", StringComparison.Ordinal))
            {
                var scope = key.Split(':', 3);
                if (scope.Length != 3 || !Guid.TryParseExact(scope[1], "N", out var original)
                    || !transcriptChunks.TryGetValue(original, out var destination)) continue;
                key = $"chunk:{destination.DestinationId:N}:{scope[2]}";
                name = $"片段 {ordinals[destination.DestinationId] + 1} · 说话人 {scope[2]}";
            }
            remapped.Add(new SpeakerExclusion(recordingId, key, name,
                source.UtteranceIds.Where(idMap.ContainsKey).Select(id => idMap[id]).ToArray()));
        }

        var targets = copied.ToLookup(TranscriptSpeechFilter.Key, StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO recording_speaker_exclusions(recording_id,speaker_key,payload) VALUES($recording,$key,$payload)";
        command.Parameters.AddWithValue("$recording", recordingId.ToString());
        var keyParameter = command.Parameters.Add("$key", SqliteType.Text);
        var payloadParameter = command.Parameters.Add("$payload", SqliteType.Text);
        foreach (var group in remapped.GroupBy(exclusion => exclusion.Key, StringComparer.Ordinal))
        {
            // Known-person keys stay valid across both parts. Only anonymous keys change scope.
            var pinned = group.SelectMany(exclusion => exclusion.UtteranceIds)
                .Concat(targets[group.Key].Select(line => line.Id)).Distinct().ToArray();
            keyParameter.Value = group.Key;
            payloadParameter.Value = JsonSerializer.Serialize(group.First() with { UtteranceIds = pinned });
            command.ExecuteNonQuery();
        }
    }

    internal (IReadOnlyList<Utterance> Raw, IReadOnlyList<SpeakerExclusion> Exclusions) ReadTranscriptSpeech(Guid recordingId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var raw = ReadRecordingRows<Utterance>(connection, transaction, "utterances", recordingId);
        var exclusions = ReadRecordingRows<SpeakerExclusion>(connection, transaction, "recording_speaker_exclusions", recordingId);
        transaction.Commit();
        return (raw, exclusions);
    }

    internal bool SaveConfirmedStereoEchoes(IReadOnlyDictionary<Guid, Guid> echoes, IReadOnlySet<Guid> verifiedWeak,
        IReadOnlySet<Guid>? recheckedMicrophoneIds = null, Guid? recordingId = null,
        IReadOnlyDictionary<Guid, Guid>? possibleEchoes = null)
    {
        var ids = recheckedMicrophoneIds ?? echoes.Keys.Concat(possibleEchoes?.Keys ?? []).ToHashSet();
        return MutateUtterances(ids, line =>
        {
            if (!ids.Contains(line.Id)) return null;
            Guid? reference = echoes.TryGetValue(line.Id, out var target) ? target : null;
            var weak = reference.HasValue && verifiedWeak.Contains(line.Id);
            Guid? possible = !reference.HasValue && possibleEchoes is not null && possibleEchoes.TryGetValue(line.Id, out var counterpart)
                ? counterpart : null;
            if (line.ConfirmedEchoOfUtteranceId == reference && line.IsVerifiedWeakEcho == weak && line.PossibleStereoEchoOfUtteranceId == possible)
                return null;
            return line with { ConfirmedEchoOfUtteranceId = reference, IsVerifiedWeakEcho = weak, PossibleStereoEchoOfUtteranceId = possible };
        }, recordingId: ids.Count > 500 ? recordingId : null).Count > 0;
    }

    internal bool ConfirmPossibleStereoEcho(Guid recordingId, Guid microphoneId, Guid computerId) =>
        MutateUtterances(new HashSet<Guid> { microphoneId }, line =>
            line.RecordingId == recordingId && line.PossibleStereoEchoOfUtteranceId == computerId
            && TranscriptSpeechProjection.CanEditEchoDecision(line)
                ? line with { ManualEchoOfUtteranceId = computerId, MicrophoneFilterRestored = false } : null).Count > 0;

    internal bool SaveMeetingNoise(Guid recordingId, IReadOnlySet<Guid> ids)
    {
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            var raw = ReadRecordingRows<Utterance>(connection, transaction, "utterances", recordingId);
            var exclusions = ReadRecordingRows<SpeakerExclusion>(connection, transaction, "recording_speaker_exclusions", recordingId);
            var selected = new TranscriptSpeechFilter(exclusions).Visible(raw).Where(line => ids.Contains(line.Id)).ToArray();
            if (selected.Length == 0 || !ids.SetEquals(selected.Select(line => line.Id))) return false;

            var start = selected.Where(line => line.StartMs is >= 0).Select(line => line.StartMs).Min();
            var name = "路人杂音";
            if (start is { } ms)
            {
                var seconds = ms / 1000;
                name += FormattableString.Invariant($" · {seconds / 3600:D2}:{seconds / 60 % 60:D2}:{seconds % 60:D2}");
            }
            var key = SpeakerExclusion.MeetingNoisePrefix + Guid.NewGuid().ToString("N");
            var noise = new SpeakerExclusion(recordingId, key, name, selected.Select(line => line.Id).ToArray());

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO recording_speaker_exclusions(recording_id,speaker_key,payload) VALUES($recording,$key,$payload)";
            command.Parameters.AddWithValue("$recording", recordingId.ToString());
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(noise));
            command.ExecuteNonQuery();
            transaction.Commit();
            return true;
        }
    }

    internal bool SetSpeakerExclusion(Guid recordingId, string key, bool excluded, IReadOnlyDictionary<Guid, string> names)
    {
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.Parameters.AddWithValue("$recording", recordingId.ToString());
            command.Parameters.AddWithValue("$key", key);
            if (excluded)
            {
                var current = ReadRecordingRows<SpeakerExclusion>(connection, transaction, "recording_speaker_exclusions", recordingId);
                if (current.Any(exclusion => exclusion.Key == key)) return false;
                var raw = ReadRecordingRows<Utterance>(connection, transaction, "utterances", recordingId);
                var matching = new TranscriptSpeechFilter(current).Visible(raw).Where(line => TranscriptSpeechFilter.HasKey(line, key)).ToArray();
                if (matching.Length == 0) throw new InvalidOperationException("该人物的发言归属已更新，请刷新后重新选择。");
                var first = matching[0];
                var chunks = ReadRecordingRows<Chunk>(connection, transaction, "chunks", recordingId);
                var ordinal = chunks.FirstOrDefault(chunk => chunk.Id == first.ChunkId)?.Index ?? 0;
                var exclusion = new SpeakerExclusion(recordingId, key, TranscriptSpeechFilter.SpeakerName(first, ordinal, names),
                    matching.Select(line => line.Id).ToArray());
                command.CommandText = "INSERT INTO recording_speaker_exclusions(recording_id,speaker_key,payload) VALUES($recording,$key,$payload)";
                command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(exclusion));
            }
            else command.CommandText = "DELETE FROM recording_speaker_exclusions WHERE recording_id=$recording AND speaker_key=$key";

            var changed = command.ExecuteNonQuery() != 0;
            transaction.Commit();
            return changed;
        }
    }

    private static IReadOnlyList<T> ReadRecordingRows<T>(SqliteConnection connection, SqliteTransaction transaction, string table, Guid recordingId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT payload FROM {table} WHERE recording_id=$recording";
        command.Parameters.AddWithValue("$recording", recordingId.ToString());
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(JsonSerializer.Deserialize<T>(reader.GetString(0))!);
        return rows;
    }
}
