using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Storage;

internal sealed record CachedSpeakerEmbedding(Guid ChunkId, string Speaker, string InputVersion, float[]? Embedding);

internal sealed record MeetingVoiceDecision(string SpeakerKey, int SpeakerNumber, Guid? PersonId,
    Guid? AdvisoryPersonId, Guid? VerifiedMicrophonePersonId, float? MicrophoneSelfScore = null)
{
    public bool MissingInput { get; init; }
    public Guid? MeetingMatchedPersonId { get; init; }
    public IReadOnlyList<Contracts.TimeRange>? PrincipalRanges { get; init; }
    public Contracts.VoiceDecisionEvidence? Evidence { get; init; }
}

public sealed partial class SqliteRepository
{
    private const string VoiceProfilesSchema = """
        CREATE TABLE IF NOT EXISTS speaker_embeddings (
            chunk_id TEXT NOT NULL REFERENCES chunks(id) ON DELETE CASCADE,
            speaker_key TEXT NOT NULL, input_version TEXT NOT NULL, embedding BLOB,
            PRIMARY KEY(chunk_id,speaker_key));
        CREATE TABLE IF NOT EXISTS voice_match_checkpoints (
            chunk_id TEXT PRIMARY KEY REFERENCES chunks(id) ON DELETE CASCADE, revision TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS voice_advised_at ON utterances(json_extract(payload,'$.VoiceAdvisedAtUnixMs'))
            WHERE json_extract(payload,'$.AdvisoryPersonId') IS NOT NULL;
        """;

    internal IReadOnlyList<CachedSpeakerEmbedding> GetSpeakerEmbeddings(Guid recordingId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT e.chunk_id,e.speaker_key,e.input_version,e.embedding FROM chunks c
            JOIN speaker_embeddings e ON e.chunk_id=c.id WHERE c.recording_id=$recording
            """;
        command.Parameters.AddWithValue("$recording", recordingId.ToString());
        using var reader = command.ExecuteReader();
        var rows = new List<CachedSpeakerEmbedding>();
        while (reader.Read())
        {
            float[]? vector = null;
            if (!reader.IsDBNull(3))
            {
                var bytes = (byte[])reader[3];
                if (bytes.Length == 0 || bytes.Length % sizeof(float) != 0) continue;
                vector = new float[bytes.Length / sizeof(float)];
                Buffer.BlockCopy(bytes, 0, vector, 0, bytes.Length);
                if (!vector.Any(value => value != 0) || !vector.All(float.IsFinite)) continue;
            }
            rows.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), vector));
        }
        return rows;
    }

    internal void SaveSpeakerEmbeddings(IReadOnlyList<CachedSpeakerEmbedding> embeddings)
    {
        if (embeddings.Count == 0) return;
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO speaker_embeddings(chunk_id,speaker_key,input_version,embedding)
                SELECT $chunk,$speaker,$version,$embedding WHERE EXISTS (SELECT 1 FROM chunks WHERE id=$chunk)
                ON CONFLICT(chunk_id,speaker_key) DO UPDATE SET input_version=excluded.input_version, embedding=excluded.embedding;
                DELETE FROM voice_match_checkpoints WHERE chunk_id=$chunk;
                """;
            var chunk = command.Parameters.Add("$chunk", SqliteType.Text);
            var speaker = command.Parameters.Add("$speaker", SqliteType.Text);
            var version = command.Parameters.Add("$version", SqliteType.Text);
            var blob = command.Parameters.Add("$embedding", SqliteType.Blob);
            foreach (var entry in embeddings)
            {
                chunk.Value = entry.ChunkId.ToString();
                speaker.Value = entry.Speaker;
                version.Value = entry.InputVersion;
                if (entry.Embedding is { } vector)
                {
                    var bytes = new byte[vector.Length * sizeof(float)];
                    Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
                    blob.Value = bytes;
                }
                else blob.Value = DBNull.Value;
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    internal void InvalidateVoiceMatch(Guid recordingId)
    {
        lock (gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM voice_match_checkpoints WHERE chunk_id IN (SELECT id FROM chunks WHERE recording_id=$id)";
            command.Parameters.AddWithValue("$id", recordingId.ToString());
            command.ExecuteNonQuery();
        }
    }

    internal IReadOnlyList<Utterance> GetRecentVoiceAdvisoryLines(long sinceUnixMs)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT payload FROM utterances
            WHERE json_extract(payload,'$.AdvisoryPersonId') IS NOT NULL
                AND json_extract(payload,'$.VoiceAdvisedAtUnixMs') >= $since
                AND recording_id NOT IN (SELECT recording_id FROM recording_exclusions)
            ORDER BY json_extract(payload,'$.VoiceAdvisedAtUnixMs')
            """;
        command.Parameters.AddWithValue("$since", sinceUnixMs);
        using var reader = command.ExecuteReader();
        var rows = new List<Utterance>();
        while (reader.Read()) rows.Add(JsonSerializer.Deserialize<Utterance>(reader.GetString(0))!);
        return rows;
    }

    internal bool ApplyMeetingVoiceDecisions(Guid recordingId, IReadOnlyDictionary<Guid, MeetingVoiceDecision> decisions,
        bool onlyUnassigned, DateTimeOffset now, IReadOnlySet<Guid>? affected = null) => MutateUtterances(null, line =>
        {
            var withdrawMissing = affected is not null &&
                (line.SuggestedPersonId is { } old && affected.Contains(old)
                 || line.AdvisoryPersonId is { } candidateOwner && affected.Contains(candidateOwner)
                 || line.VoiceEvidence is { } evidence && affected.Contains(evidence.BestPersonId));
            if (!decisions.TryGetValue(line.Id, out var decision))
            {
                var withoutGroupMatch = line.MeetingMatchedPersonId.HasValue ? line with { MeetingMatchedPersonId = null } : null;
                if (affected is null || line.IsLocked || line.ExplicitlyClearedIdentity || line.ManualPersonId.HasValue ||
                    line.IdentitySource == IdentitySource.Manual || (line.SuggestedPersonId ?? line.AdvisoryPersonId) is null) return withoutGroupMatch;
                if (!withdrawMissing) return line.VoiceRecheckPending ? withoutGroupMatch : line with { VoiceRecheckPending = true, MeetingMatchedPersonId = null };
                return line with { SuggestedPersonId = null, AdvisoryPersonId = null, VoiceAdvisedAtUnixMs = null, MeetingMatchedPersonId = null,
                    MicrophoneSelfScore = null, VerifiedMicrophonePersonId = null, PrincipalSpeakerRanges = null,
                    IdentitySource = IdentitySource.Unknown, VoiceEvidence = null, VoiceRecheckPending = true };
            }
            var next = line with { MeetingSpeakerKey = decision.SpeakerKey, MeetingSpeakerNumber = decision.SpeakerNumber,
                MeetingMatchedPersonId = line.IsOverlapping ? decision.MeetingMatchedPersonId : null };
            // Keep explicit corrections, previously recognized speakers and manual locks.
            if (line.IsLocked || line.ExplicitlyClearedIdentity || line.IdentitySource == IdentitySource.Manual)
                return next == line ? null : next;
            if (decision.MissingInput && !withdrawMissing && (line.SuggestedPersonId ?? line.AdvisoryPersonId).HasValue)
            {
                next = next with { VoiceRecheckPending = true };
                return next == line ? null : next;
            }
            if (onlyUnassigned && line.PersonId is not null && line.GroupInheritedPersonId is null && !line.VoiceRecheckPending) return next == line ? null : next;
            var candidate = decision.PersonId ?? decision.AdvisoryPersonId;
            var rejected = candidate is { } person && line.RejectedVoicePersonIds?.Contains(person) == true;
            var lacksOverlapEvidence = line.IsOverlapping && decision.PrincipalRanges is not { Count: > 0 };
            var automatic = rejected || lacksOverlapEvidence ? null : decision.PersonId;
            var advisory = rejected || lacksOverlapEvidence ? null : decision.AdvisoryPersonId;
            next = next with
            {
                PrincipalSpeakerRanges = (automatic ?? advisory) is null ? null :
                    decision.PrincipalRanges?.SequenceEqual(line.PrincipalSpeakerRanges ?? []) == true
                        ? line.PrincipalSpeakerRanges : decision.PrincipalRanges,
                VoiceEvidence = decision.Evidence,
                VoiceRecheckPending = decision.MissingInput,
                SuggestedPersonId = automatic,
                GroupInheritedPersonId = automatic.HasValue ? null : line.GroupInheritedPersonId,
                VerifiedMicrophonePersonId = rejected ? null : decision.VerifiedMicrophonePersonId,
                MicrophoneSelfScore = rejected ? null : decision.MicrophoneSelfScore,
                IdentitySource = automatic.HasValue ? IdentitySource.Suggested
                    : line.GroupInheritedPersonId.HasValue ? IdentitySource.GroupInherited : IdentitySource.Unknown,
                AdvisoryPersonId = advisory,
                VoiceAdvisedAtUnixMs = advisory is null ? null : line.AdvisoryPersonId == advisory && line.VoiceAdvisedAtUnixMs is { } first
                    ? first : now.ToUnixTimeMilliseconds()
            };
            return next == line ? null : next;
        }, recordingId: recordingId, refreshGroupNames: true).Count != 0;

    internal bool RejectVoiceAdvisory(Guid recordingId, IReadOnlySet<Guid> lineIds, Guid personId) => MutateUtterances(null, line =>
        lineIds.Contains(line.Id) && line.AdvisoryPersonId == personId && line.PersonId is null && !line.IsLocked
            ? line with
            {
                AdvisoryPersonId = null,
                VoiceAdvisedAtUnixMs = null,
                RejectedVoicePersonIds = (line.RejectedVoicePersonIds ?? []).Append(personId).Distinct().Order().ToArray()
            }
            : null, recordingId: recordingId, refreshGroupNames: true).Count != 0;
}
