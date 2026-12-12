using MeetingAudioAgent.Core.Contracts;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Voice;

internal sealed partial class VoiceRepository
{
    private void MigrateSampleReview(string databasePath, long current)
    {
        if (current == 2) BackupDatabase(databasePath + ".pre-v3-" + Guid.NewGuid().ToString("N") + ".bak");
        using var tx = db.BeginTransaction();
        Execute("""
            ALTER TABLE voice_samples ADD COLUMN is_paused INTEGER NOT NULL DEFAULT 0 CHECK(is_paused IN (0,1));
            ALTER TABLE voice_samples ADD COLUMN review_reason TEXT NOT NULL DEFAULT '';
            CREATE TABLE sample_review_revision(id INTEGER PRIMARY KEY CHECK(id=1),revision INTEGER NOT NULL,applied INTEGER NOT NULL);
            INSERT INTO sample_review_revision VALUES(1,0,0);
            PRAGMA user_version=3;
            """, tx);
        tx.Commit();
    }

    public void Review(VoiceSampleInfo expected, Guid target, bool paused, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 512) throw new ArgumentException("请填写简短复核原因。");
        if (expected.PersonId != target && !paused) throw new InvalidOperationException("更正人物后需复核再启用样本。");
        EnsurePerson(target);
        Mutate(tx =>
        {
            if (!paused)
            {
                using var check = db.CreateCommand();
                check.Transaction = tx;
                check.CommandText = $"""
                    SELECT EXISTS(SELECT 1 FROM voice_samples s JOIN voice_samples t
                        ON s.source_hash=t.source_hash COLLATE NOCASE AND s.id<>t.id AND {SampleIsActiveSql("t.")}
                        JOIN json_each(s.ranges_json) a JOIN json_each(t.ranges_json) b
                        WHERE s.id=$id AND (s.person_id<>t.person_id OR (s.model_version=t.model_version AND s.preprocessing_version=t.preprocessing_version))
                        AND json_extract(a.value,'$.StartMs') < json_extract(b.value,'$.EndMs')
                        AND json_extract(b.value,'$.StartMs') < json_extract(a.value,'$.EndMs'));
                    """;
                check.Parameters.AddWithValue("$id", expected.Id.ToString());
                if ((long)check.ExecuteScalar()! != 0)
                    throw new InvalidOperationException("相同来源区间已有启用样本，请先核对该区间。");
            }
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = $"""
                UPDATE voice_samples SET person_id=$target,is_paused=$paused,review_reason=$reason,
                    user_confirmed=CASE WHEN $paused=0 THEN 1 ELSE user_confirmed END
                WHERE id=$id AND person_id=$expected
                    AND (CASE WHEN {SampleIsActiveSql()} THEN 0 ELSE 1 END)=$prior AND review_reason=$priorReason;
                """;
            command.Parameters.AddWithValue("$target", target.ToString());
            command.Parameters.AddWithValue("$paused", paused);
            command.Parameters.AddWithValue("$reason", reason);
            command.Parameters.AddWithValue("$id", expected.Id.ToString());
            command.Parameters.AddWithValue("$expected", expected.PersonId.ToString());
            command.Parameters.AddWithValue("$prior", expected.IsPaused);
            command.Parameters.AddWithValue("$priorReason", expected.ReviewReason);
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("样本状态已变化，请刷新后重试。");
            History("sample_reviewed", target, expected.Id, tx, new { PreviousPersonId = expected.PersonId, PreviouslyPaused = expected.IsPaused, IsPaused = paused, Reason = reason });
            PauseOrphanedSupplements(tx);
            MarkReviewPending(tx, expected.PersonId, target);
        });
    }

    private void MarkReviewPending(SqliteTransaction tx, params Guid[] affected)
    {
        Execute("UPDATE sample_review_revision SET revision=revision+1 WHERE id=1", tx);
        foreach (var id in affected.Distinct())
            Execute("INSERT INTO sample_review_people SELECT revision,$person FROM sample_review_revision WHERE id=1", tx, ("$person", id.ToString()));
    }

    public IReadOnlySet<Guid> PendingSampleReviewPeople(long revision)
    {
        using var query = db.CreateCommand();
        query.CommandText = "SELECT DISTINCT person_id FROM sample_review_people WHERE revision<=$revision";
        query.Parameters.AddWithValue("$revision", revision);
        using var reader = query.ExecuteReader();
        var people = new HashSet<Guid>();
        while (reader.Read()) people.Add(Guid.Parse(reader.GetString(0)));
        return people;
    }

    public long PendingSampleReview()
    {
        using var q = db.CreateCommand();
        q.CommandText = "SELECT revision FROM sample_review_revision WHERE id=1 AND revision>applied";
        return q.ExecuteScalar() is long revision ? revision : 0L;
    }

    public void CompleteSampleReview(long revision) => Mutate(tx =>
    {
        Execute("UPDATE sample_review_revision SET applied=MAX(applied,$revision) WHERE id=1 AND revision>=$revision",
            tx, ("$revision", revision));
        Execute("DELETE FROM sample_review_people WHERE revision<=(SELECT applied FROM sample_review_revision WHERE id=1)", tx);
    });
}

public sealed partial class LocalVoiceService
{
    public bool IsCompatibleReference(VoiceSampleInfo sample) =>
        sample.ModelVersion == ModelManifest.Version && sample.PreprocessingVersion == PreprocessingVersion;

    public Task ReviewSampleAsync(VoiceSampleInfo expected, Guid personId, bool paused, string reason, CancellationToken ct = default) =>
        Run(() => repository.Review(expected, personId, paused, reason), ct);

    public Task<long> PendingSampleReviewAsync(CancellationToken ct = default) => Run(repository.PendingSampleReview, ct);
    public Task<IReadOnlySet<Guid>> PendingSampleReviewPeopleAsync(long revision, CancellationToken ct = default) =>
        Run(() => repository.PendingSampleReviewPeople(revision), ct);
    public Task CompleteSampleReviewAsync(long revision, CancellationToken ct = default) => Run(() => repository.CompleteSampleReview(revision), ct);

    private string? EnrollmentConflict(Guid target, float[] vector)
    {
        var samples = repository.Vectors().Where(s => s.ModelVersion == ModelManifest.Version && s.PreprocessingVersion == PreprocessingVersion).ToArray();
        if (!samples.Any(s => s.PersonId == target)) return null;
        var assigned = VoiceMatcher.Match(vector, ModelManifest.Version, PreprocessingVersion, samples, .75f, .15f, target);
        if (assigned.PersonId is not { } other || other == target || assigned.MicrophoneSelfScore is not < .55f) return null;
        var name = repository.Persons().Single(p => p.Id == other).Name;
        return $"声音与「{name}」更接近，已暂停。请试听整份样本后确认归属。";
    }
}
