namespace MeetingAudioAgent.Core.Storage;

public sealed partial class SqliteRepository
{
    internal bool RevokeMeetingPageSpeakerLabels(Guid recordingId)
    {
        lock (gate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE recordings
                SET payload=json_set(payload,'$.Capture.MeetingPageSpeakerLabelsRevoked',json('true'))
                WHERE id=$recording AND json_type(payload,'$.Capture')='object'
                  AND COALESCE(json_extract(payload,'$.Capture.MeetingPageSpeakerLabelsRevoked'),0)=0
                """;
            command.Parameters.AddWithValue("$recording", recordingId.ToString());
            return command.ExecuteNonQuery() == 1;
        }
    }
}
