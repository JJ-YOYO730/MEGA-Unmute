using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
namespace MeetingAudioAgent.Core.Storage;

public sealed partial class SqliteRepository
{
    internal IReadOnlyList<Recording> AutomaticEnrollmentSources(Guid personId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.payload FROM recordings r WHERE r.id IN
              (SELECT recording_id FROM utterances WHERE json_extract(payload,'$.SuggestedPersonId')=$person)
              AND r.id NOT IN (SELECT recording_id FROM recording_exclusions)
            ORDER BY r.rowid DESC;
            """;
        command.Parameters.AddWithValue("$person", personId.ToString());
        using var reader = command.ExecuteReader();
        var records = new List<Recording>();
        while (reader.Read()) records.Add(JsonSerializer.Deserialize<Recording>(reader.GetString(0))!);
        return records;
    }
}
