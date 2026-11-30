using System.Text.Json;

namespace MeetingAudioAgent.Core.Meetings.Storage;

public sealed partial class MeetingMinutesRepository
{
    internal IReadOnlySet<Guid> MeetingIdsWithSavedContent(IReadOnlyList<Guid> ids)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT meeting.id FROM json_each($ids) AS requested
            JOIN meetings AS meeting ON meeting.id = requested.value
            WHERE json_array_length(meeting.payload, '$.Source.Lines') > 0
                OR EXISTS(SELECT 1 FROM versions WHERE meeting_id = meeting.id)
                OR EXISTS(SELECT 1 FROM questions WHERE meeting_id = meeting.id)
            """;
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
        using var reader = command.ExecuteReader();
        var saved = new HashSet<Guid>();
        while (reader.Read()) saved.Add(Guid.Parse(reader.GetString(0)));
        return saved;
    }

    internal IReadOnlySet<Guid> ProcessingMeetingIds()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT target FROM jobs WHERE state IN ($queued,$running) AND kind IN ($meeting,$segment)
            UNION SELECT json_extract(item.value, '$.MeetingId') FROM jobs,
                json_each(json_extract(jobs.payload,'$.InputJson'), '$.Meetings') AS item
                WHERE state=$running AND kind=$day
            """;
        command.Parameters.AddWithValue("$queued", (int)MinutesJobState.Queued);
        command.Parameters.AddWithValue("$running", (int)MinutesJobState.Generating);
        command.Parameters.AddWithValue("$meeting", (int)MinutesJobKind.Meeting);
        command.Parameters.AddWithValue("$segment", (int)MinutesJobKind.MeetingSegment);
        command.Parameters.AddWithValue("$day", (int)MinutesJobKind.Day);
        using var reader = command.ExecuteReader();
        var ids = new HashSet<Guid>();
        while (reader.Read())
            if (!reader.IsDBNull(0) && Guid.TryParse(reader.GetString(0), out var id)) ids.Add(id);
        return ids;
    }

    internal void PurgeLibraryMeetings(IReadOnlySet<Guid> ids)
    {
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            const string jobs = """
                SELECT id FROM jobs WHERE target IN (SELECT value FROM json_each($ids))
                OR (kind=$day AND state NOT IN ($running,$queued) AND EXISTS(
                    SELECT 1 FROM json_each(json_extract(jobs.payload,'$.InputJson'), '$.Meetings')
                    WHERE json_extract(value, '$.MeetingId') IN (SELECT value FROM json_each($ids))))
                """;
            var parameters = new (string, object?)[]
            {
                ("$ids", JsonSerializer.Serialize(ids)), ("$day", (int)MinutesJobKind.Day),
                ("$running", (int)MinutesJobState.Generating), ("$queued", (int)MinutesJobState.Queued)
            };
            Execute(connection, transaction,
                $"DELETE FROM steps WHERE job_id IN ({jobs}); DELETE FROM day_versions WHERE job_id IN ({jobs}); DELETE FROM jobs WHERE id IN ({jobs});",
                parameters);
            Execute(connection, transaction, """
                DELETE FROM questions WHERE meeting_id IN (SELECT value FROM json_each($ids));
                DELETE FROM versions WHERE meeting_id IN (SELECT value FROM json_each($ids));
                DELETE FROM meetings WHERE id IN (SELECT value FROM json_each($ids));
                DELETE FROM days WHERE EXISTS(SELECT 1 FROM json_each(days.payload, '$.Digest.Highlights') AS highlight,
                    json_each(highlight.value, '$.MeetingIds') AS meeting WHERE meeting.value IN (SELECT value FROM json_each($ids)));
                """, ("$ids", parameters[0].Item2));
            transaction.Commit();
        }
    }
}
