using System.Globalization;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.App.Presentation;

internal static class MeetingDisplayTitles
{
    internal static MeetingSummary Show(MeetingSummary meeting, TimeZoneInfo zone, AppPaths paths)
    {
        if (meeting.HasExplicitTitle || MeetingTitles.GenericLabel(meeting.Title) is not { } label) return meeting;
        string? title = null;
        if (meeting.HasMinutes && meeting.CurrentVersionId is { } version)
        {
            using var db = SqliteDatabase.Open(paths.MeetingsDatabasePath, readOnly: true);
            using var query = db.CreateCommand();
            query.CommandText = """
                SELECT json_extract(payload, '$.Artifact.Auxiliary.Title'),
                       CASE WHEN json_valid(json_extract(payload, '$.Artifact.DataJson'))
                            THEN json_extract(json_extract(payload, '$.Artifact.DataJson'), '$.title') END
                FROM versions WHERE id=$version AND meeting_id=$meeting
                """;
            query.Parameters.AddWithValue("$meeting", meeting.Id.ToString());
            query.Parameters.AddWithValue("$version", version.ToString());
            using var result = query.ExecuteReader();
            if (result.Read())
                title = new[] { result.GetValue(0) as string, result.GetValue(1) as string }
                    .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value) && MeetingTitles.GenericLabel(value) is null);
        }
        var fallback = meeting.StartUtc is { } start
            ? TimeZoneInfo.ConvertTime(start, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " 会议"
            : "时间待确认的会议";
        return meeting with { Title = title?.Trim() ?? fallback, SourceLabel = meeting.SourceLabel ?? (label.Length == 0 ? null : label) };
    }
}
