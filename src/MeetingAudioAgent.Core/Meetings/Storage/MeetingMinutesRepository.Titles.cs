using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Meetings.Storage;

public sealed partial class MeetingMinutesRepository
{
    internal event Action<Guid>? TranscriptMetadataChanged;

    internal void NotifyTranscriptMetadataChanged(StoredMeeting before, StoredMeeting after)
    {
        if (TranscriptMetadataChanged is { } changed && (before.StartUtc != after.StartUtc
            || MeetingTitles.Display(before, null).Title != MeetingTitles.Display(after, null).Title))
            changed(after.Id);
    }

    private StoredMeeting ApplyTitle(StoredMeeting meeting, MinutesVersion version)
    {
        return backfillTitles && MeetingTitles.FromVersion(meeting, version) is { } backfill
            ? meeting with { TitleBackfill = backfill } : meeting;
    }

    internal (int Updated, bool Changed) BackfillMeetingTitles(IReadOnlySet<Guid> excluded, CancellationToken ct)
    {
        if (!backfillTitles) return (0, false);
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            using var query = connection.CreateCommand();
            query.Transaction = transaction;
            query.CommandText = """
                SELECT json_remove(meeting.payload, '$.Source.Lines'), version.payload, json_extract(version.payload, '$.IsManualEdit'),
                    CASE WHEN json_extract(version.payload, '$.IsManualEdit') THEN
                        (SELECT json_extract(earlier.payload, '$.Artifact.Auxiliary.Title') FROM versions AS earlier
                         WHERE earlier.meeting_id = meeting.id AND earlier.rowid < version.rowid
                         ORDER BY earlier.rowid DESC LIMIT 1)
                    END
                FROM meetings AS meeting JOIN versions AS version
                    ON version.meeting_id = meeting.id AND version.id = json_extract(meeting.payload, '$.CurrentVersionId')
                WHERE json_extract(meeting.payload, '$.UserTitle') IS NULL
                    AND json_extract(meeting.payload, '$.ManualMinutesTitle') IS NULL
                    AND COALESCE(json_extract(meeting.payload, '$.TitleBackfill.Undone'), 0) = 0
                    AND COALESCE(json_extract(meeting.payload, '$.TitleBackfill.VersionId'), '') <> version.id
                """;

            var updatedTitles = 0;
            var renamed = new List<Guid>();
            var updates = new List<(Guid Id, MeetingTitleBackfill? Backfill, string? ManualTitle)>();
            using (var reader = query.ExecuteReader())
            {
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    var meeting = JsonSerializer.Deserialize<StoredMeeting>(reader.GetString(0))!;
                    if (excluded.Contains(meeting.Id)) continue;
                    var original = MeetingTitles.Original(meeting);
                    var manualVersion = !reader.IsDBNull(2) && reader.GetBoolean(2);
                    if (!manualVersion && !MeetingTitles.IsDefault(meeting, original)) continue;
                    // A body edit may have started from an older version. Preserve the prior
                    // title decision instead of inferring a rename from version order.
                    if (manualVersion && meeting.TitleBackfill is { SuggestedTitle: not null } previous
                        && previous.SourceSpeakerExclusionVersion == meeting.Source.SpeakerExclusionVersion) continue;
                    var version = JsonSerializer.Deserialize<MinutesVersion>(reader.GetString(1))!;
                    // Historic document edits had no separate title field. Preserve a changed title
                    // before considering a suggestion. Update only metadata so transcript hashes stay valid.
                    if (manualVersion && (reader.IsDBNull(3) || version.Artifact.Auxiliary.Title != reader.GetString(3))
                        && version.SourceSpeakerExclusionVersion == meeting.Source.SpeakerExclusionVersion)
                    {
                        var edited = version.Artifact.Auxiliary.Title;
                        var manual = string.IsNullOrWhiteSpace(edited) ? original : edited;
                        updates.Add((meeting.Id, null, manual));
                        if (manual != MeetingTitles.Display(meeting, null).Title) renamed.Add(meeting.Id);
                        continue;
                    }
                    if (MeetingTitles.FromVersion(meeting, version) is not { } title) continue;
                    updates.Add((meeting.Id, title, null));
                    if (MeetingTitles.Display(meeting, null).Title != MeetingTitles.Display(meeting with { TitleBackfill = title }, null).Title)
                        renamed.Add(meeting.Id);
                    if (title.SuggestedTitle is not null && title.SuggestedTitle != meeting.TitleBackfill?.SuggestedTitle)
                        updatedTitles++;
                }
            }
            foreach (var (id, backfill, manual) in updates)
            {
                ct.ThrowIfCancellationRequested();
                if (backfill is not null)
                    Execute(connection, transaction, "UPDATE meetings SET payload = json_set(payload, '$.TitleBackfill', json($title)) WHERE id = $id",
                        ("$title", JsonSerializer.Serialize(backfill)), ("$id", id.ToString()));
                else
                    Execute(connection, transaction, "UPDATE meetings SET payload = json_set(payload, '$.ManualMinutesTitle', $title) WHERE id = $id",
                        ("$title", manual), ("$id", id.ToString()));
            }
            transaction.Commit();
            foreach (var id in renamed) TranscriptMetadataChanged?.Invoke(id);
            return (updatedTitles, updates.Count > 0);
        }
    }
}
