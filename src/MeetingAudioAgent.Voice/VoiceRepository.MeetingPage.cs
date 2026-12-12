using MeetingAudioAgent.Core.Contracts;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Voice;

internal sealed partial class VoiceRepository
{
    // Previous releases can read the table and see automatic samples as paused.
    private const string AutomaticActiveReason = "会议页面自动学习（当前版本启用）";
    private static string SampleIsActiveSql(string alias = "") => $"""
        (({alias}user_confirmed=1 AND {alias}is_paused=0)
          OR ({alias}user_confirmed=0 AND {alias}is_paused=1 AND {alias}review_reason='{AutomaticActiveReason}'))
        """;

    private void AllowAutomaticMeetingPageSamples()
    {
        using var tx = db.BeginTransaction(deferred: false);
        using var check = db.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "SELECT sql FROM sqlite_schema WHERE type='table' AND name='voice_samples'";
        if (check.ExecuteScalar() is not string schema)
            throw new InvalidOperationException("声音样本表不存在。");
        if (!schema.Contains("CHECK(user_confirmed IN (0,1))", StringComparison.Ordinal))
        {
            if (!schema.Contains("CHECK(user_confirmed=1)", StringComparison.Ordinal))
                throw new InvalidOperationException("声音样本表版本无法自动更新。");
            // Keep the v3 table layout and user_version readable by the previous release.
            Execute("""
                CREATE TABLE voice_samples_meeting_page(
                    id TEXT PRIMARY KEY, person_id TEXT NOT NULL REFERENCES persons(id), recording_id TEXT NOT NULL,
                    chunk_id TEXT NOT NULL, file_name TEXT NOT NULL UNIQUE, source_path TEXT NOT NULL, ranges_json TEXT NOT NULL,
                    model_version TEXT NOT NULL, preprocessing_version TEXT NOT NULL, created_at TEXT NOT NULL,
                    quality_json TEXT NOT NULL, embedding BLOB NOT NULL, dimensions INTEGER NOT NULL, source_hash TEXT NOT NULL,
                    user_confirmed INTEGER NOT NULL DEFAULT 1 CHECK(user_confirmed IN (0,1)),
                    is_paused INTEGER NOT NULL DEFAULT 0 CHECK(is_paused IN (0,1)), review_reason TEXT NOT NULL DEFAULT '');
                INSERT INTO voice_samples_meeting_page(id,person_id,recording_id,chunk_id,file_name,source_path,ranges_json,
                    model_version,preprocessing_version,created_at,quality_json,embedding,dimensions,source_hash,user_confirmed,is_paused,review_reason)
                SELECT id,person_id,recording_id,chunk_id,file_name,source_path,ranges_json,
                    model_version,preprocessing_version,created_at,quality_json,embedding,dimensions,source_hash,user_confirmed,is_paused,review_reason
                FROM voice_samples;
                DROP TABLE voice_samples;
                ALTER TABLE voice_samples_meeting_page RENAME TO voice_samples;
                CREATE INDEX samples_person ON voice_samples(person_id);
                CREATE INDEX voice_samples_source_hash ON voice_samples(source_hash COLLATE NOCASE);
                """, tx);
        }
        tx.Commit();
    }

    internal void ConfirmMeetingPageSample(VoiceSampleInfo sample) => Mutate(tx =>
    {
        Execute($"UPDATE voice_samples SET user_confirmed=1,is_paused=0,review_reason='' WHERE id=$id AND person_id=$person AND user_confirmed=0 AND ({SampleIsActiveSql()} OR review_reason=$waiting)",
            tx, ("$id", sample.Id.ToString()), ("$person", sample.PersonId.ToString()), ("$waiting", VoiceSampleInfo.MeetingCandidateReason));
        History("meeting_page_sample_confirmed", sample.PersonId, sample.Id, tx);
    });

    internal void PauseLearning(Guid personId, bool paused)
    {
        EnsurePerson(personId);
        Mutate(tx => History(paused ? "page_learning_paused" : "page_learning_resumed", personId, null, tx));
    }

    internal void VerifyCandidate(VoiceVector candidate, MeetingLearningProof verified)
    {
        Mutate(tx =>
        {
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                UPDATE voice_samples SET review_reason=$active,
                    quality_json=json_set(quality_json,'$.LearningProof',json($proof))
                WHERE id=$id AND person_id=$person AND user_confirmed=0 AND is_paused=1 AND review_reason=$pending
                """;
            command.Parameters.AddWithValue("$id", candidate.SampleId.ToString());
            command.Parameters.AddWithValue("$person", candidate.PersonId.ToString());
            command.Parameters.AddWithValue("$pending", VoiceSampleInfo.MeetingCandidateReason);
            command.Parameters.AddWithValue("$active", AutomaticActiveReason);
            command.Parameters.AddWithValue("$proof", System.Text.Json.JsonSerializer.Serialize(verified));
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("候选样本发生变化，请重新核对。");
            History("meeting_page_verified", candidate.PersonId, candidate.SampleId, tx, new { verified.VerifiedBy });
        });
    }

    // Supplements never train other supplements. Invalidating a root therefore needs one pass.
    private void PauseOrphanedSupplements(SqliteTransaction tx)
    {
        Execute($"""
            UPDATE voice_samples SET review_reason='原参考样本已停用，等待人工确认'
            WHERE user_confirmed=0 AND {SampleIsActiveSql()} AND EXISTS(
                SELECT 1 FROM json_each(voice_samples.quality_json,'$.LearningProof.ReferenceSamples') ref
                WHERE NOT EXISTS(SELECT 1 FROM voice_samples root WHERE root.id=ref.value
                    AND root.person_id=voice_samples.person_id AND {SampleIsActiveSql("root.")}))
            """, tx);
    }

    internal int RevokeMeetingPageSamples(Guid recordingId, bool purge = false)
    {
        using var query = db.CreateCommand();
        query.CommandText = $"""
            SELECT {SampleColumns} FROM voice_samples
            WHERE user_confirmed=0 AND (
                ($purge=1 AND recording_id=$recording) OR (
                    (recording_id=$recording OR json_extract(quality_json,'$.LearningProof.VerifiedBy')=$recording)
                    AND ({SampleIsActiveSql()} OR review_reason=$waiting)
                    AND NOT EXISTS(SELECT 1 FROM identity_changes h WHERE h.related_id=voice_samples.id AND h.kind='sample_reviewed')
                )
            )
            """;
        query.Parameters.AddWithValue("$recording", recordingId.ToString());
        query.Parameters.AddWithValue("$purge", purge ? 1 : 0);
        query.Parameters.AddWithValue("$waiting", VoiceSampleInfo.MeetingCandidateReason);
        var samples = ReadSamples(query);
        if (samples.Count == 0) return 0;
        var remove = samples.Where(s => purge && s.RecordingId == recordingId).ToArray();
        WithStagedDeletes(remove.Select(s => s.AudioPath).ToArray(), () => Mutate(tx =>
        {
            foreach (var sample in samples)
            {
                if (purge && sample.RecordingId == recordingId)
                {
                    Execute("DELETE FROM voice_samples WHERE id=$id AND user_confirmed=0", tx, ("$id", sample.Id.ToString()));
                    History("meeting_page_sample_purged", sample.PersonId, sample.Id, tx);
                    continue;
                }
                Execute("UPDATE voice_samples SET is_paused=1,review_reason=$reason WHERE id=$id AND user_confirmed=0",
                    tx, ("$id", sample.Id.ToString()), ("$reason", VoiceSampleInfo.MeetingPageRevokedReason));
                History("meeting_page_sample_revoked", sample.PersonId, sample.Id, tx);
            }
            PauseOrphanedSupplements(tx);
            MarkReviewPending(tx, samples.Select(sample => sample.PersonId).Distinct().ToArray());
        }));
        return samples.Count;
    }
}
