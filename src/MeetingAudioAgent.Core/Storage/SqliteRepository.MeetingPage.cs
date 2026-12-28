using System.Text.Json;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core.Storage;

public sealed partial class SqliteRepository
{
    // The recording summary only needs metadata to tell imported and captured parts apart.
    internal Recording GetPartWithoutPageSamples(Guid id)
    {
        using var db = Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT json_remove(payload,'$.Capture.DingTalkSpeakerSamples') FROM recordings WHERE id=$id";
        query.Parameters.AddWithValue("$id", id.ToString());
        if (query.ExecuteScalar() is not string metadata) throw new InvalidOperationException("未找到合并录音的原分段。");
        return JsonSerializer.Deserialize<Recording>(metadata)!;
    }

    // Recheck revocation inside the same snapshot as the source read. When names are
    // disabled or revoked, only anonymous route intervals may leave the samples column.
    internal IReadOnlyList<MergedPageSource> ReadMergedPageSources(Guid id, bool includeNames, CancellationToken ct)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = """
            WITH parts AS (
                SELECT s.payload, $names
                    AND COALESCE(json_extract(m.payload,'$.MergedPageCandidatesRevoked'),0)=0
                    AND COALESCE(json_extract(m.payload,'$.Capture.MeetingPageSpeakerLabelsRevoked'),0)=0
                    AND COALESCE(json_extract(s.payload,'$.Capture.MeetingPageSpeakerLabelsRevoked'),0)=0 AS allow_names
                FROM recordings m, json_each(m.payload,'$.SegmentRecordingIds') part
                JOIN recordings s ON s.id=part.value
                WHERE m.id=$id
                  AND (json_array_length(s.payload,'$.Capture.DingTalkSpeakerSamples')>1
                       OR json_extract(s.payload,'$.Capture.DingTalkSpeakerSamples[0].WrongOutputUntilMs')>0)
                  AND NOT EXISTS(SELECT 1 FROM recording_exclusions WHERE recording_id IN (m.id,s.id))
                  AND NOT EXISTS(SELECT 1 FROM recording_speaker_exclusions WHERE recording_id=s.id)
            )
            SELECT CASE WHEN allow_names THEN payload ELSE
                json_set(payload,'$.Capture.DingTalkSpeakerSamples',json((
                    SELECT json_group_array(json_object('AtMs',json_extract(f.value,'$.AtMs'),
                        'WrongOutputUntilMs',json_extract(f.value,'$.WrongOutputUntilMs')))
                    FROM json_each(parts.payload,'$.Capture.DingTalkSpeakerSamples') f
                    WHERE json_extract(f.value,'$.WrongOutputUntilMs')>json_extract(f.value,'$.AtMs')
                ))) END
            FROM parts WHERE allow_names OR instr(payload,'"WrongOutputUntilMs"')>0
            """;
        query.Parameters.AddWithValue("$id", id.ToString());
        query.Parameters.AddWithValue("$names", includeNames);
        var parts = new List<Recording>();
        using (var rows = query.ExecuteReader())
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                parts.Add(JsonSerializer.Deserialize<Recording>(rows.GetString(0))!);
            }
        var result = new List<MergedPageSource>(parts.Count);
        foreach (var part in parts)
        {
            ct.ThrowIfCancellationRequested();
            result.Add(new(part, ReadRecordingRows<Chunk>(db, tx, "chunks", part.Id),
                part.Capture?.HasPageNames == true ? ReadRecordingRows<Utterance>(db, tx, "utterances", part.Id) : []));
        }
        tx.Commit();
        return result;
    }

    internal bool RevokeMeetingPageSpeakerLabels(Guid recordingId)
    {
        lock (gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE recordings
                SET payload=CASE WHEN json_array_length(payload,'$.SegmentRecordingIds')>0
                    THEN json_set(payload,'$.MergedPageCandidatesRevoked',json('true'))
                    ELSE json_set(payload,'$.Capture.MeetingPageSpeakerLabelsRevoked',json('true')) END
                WHERE id=$recording
                  AND (json_type(payload,'$.Capture')='object' OR json_array_length(payload,'$.SegmentRecordingIds')>0)
                  AND COALESCE(json_extract(payload,'$.Capture.MeetingPageSpeakerLabelsRevoked'),0)=0
                  AND COALESCE(json_extract(payload,'$.MergedPageCandidatesRevoked'),0)=0
                """;
            command.Parameters.AddWithValue("$recording", recordingId.ToString());
            return command.ExecuteNonQuery() == 1;
        }
    }
}
