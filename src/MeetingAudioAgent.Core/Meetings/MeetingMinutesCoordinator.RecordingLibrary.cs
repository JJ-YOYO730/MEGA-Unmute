using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings.Storage;

namespace MeetingAudioAgent.Core.Meetings;

public sealed partial class MeetingMinutesCoordinator
{
    internal IReadOnlySet<Guid> ProcessingMeetingIds() =>
        initialized && !disposed ? repository.ProcessingMeetingIds() : new HashSet<Guid>();

    internal IReadOnlySet<Guid> DeletedMeetingIds() => initialized ? engine.DeletedMeetingIds() : new HashSet<Guid>();

    internal Task ChangeRecordingVisibilityAsync(Action<IReadOnlySet<Guid>?> change, CancellationToken ct) =>
        ChangeRecordingVisibilityAsync(ids => { change(ids); return Task.CompletedTask; }, ct);

    internal async Task ChangeRecordingVisibilityAsync(Func<IReadOnlySet<Guid>?, Task> change, CancellationToken ct)
    {
        await operations.WaitAsync(ct).ConfigureAwait(false);
        try { await change(ProcessingMeetingIds()).ConfigureAwait(false); }
        finally { operations.Release(); }
        Wake();
        RaiseChanged();
    }

    internal async Task RetirePreviewsAsync(Guid id, IReadOnlyList<MinutesVersion> versions, CancellationToken ct)
    {
        StoredMeeting? meeting = null;
        IReadOnlyList<MeetingPersonName>? roster = null;
        foreach (var version in versions)
        {
            if (minutesArchive.HasLegacyPreview(version.Id) && (meeting ??= repository.GetMeeting(id)) is { } stored)
            {
                var presented = PresentVersion(stored, version);
                try { roster ??= await ReadNameRosterAsync(ct).ConfigureAwait(false); }
                catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
                {
                    // A missing roster leaves unrecognized legacy bytes with the user.
                    roster = [];
                }
                var named = roster.Count > 0
                    ? PresentPersonNames(stored, presented, Fingerprint(roster), new(() => new(roster))) : presented;
                minutesArchive.RetirePreview(version, presented.Version.Artifact.Html, named.Version.Artifact.Html);
            }
            else minutesArchive.RetirePreview(version);
        }
    }

    private IReadOnlyList<StoredMeeting> VisibleMeetingHeaders()
    {
        var headers = repository.GetMeetingSummaryRows().Select(row => row.Meeting).ToArray();
        var hidden = HiddenStoredMeetingIds(headers);
        return headers.Where(item => !hidden.Contains(item.Id)).ToArray();
    }

    private IReadOnlyList<StoredMeeting> VisibleDayMeetings(DateOnly day, string zone)
    {
        // Summaries omit source lines. Fetch full transcripts only for the selected day
        // and the undated section, preserving all speaker and evidence checks.
        var ids = VisibleMeetingHeaders()
            .Where(m => m.StartUtc is null || MeetingTime.GetDay(m.StartUtc, zone) == day)
            .Select(m => m.Id).ToArray();
        return repository.GetMeetingsById(ids);
    }

    private IReadOnlyList<StoredMeeting> VisibleStoredMeetings()
    {
        var meetings = repository.GetMeetings();
        var hidden = HiddenStoredMeetingIds(meetings);
        return meetings.Where(meeting => !hidden.Contains(meeting.Id)).ToArray();
    }

    private IReadOnlySet<Guid> HiddenStoredMeetingIds(IEnumerable<StoredMeeting> meetings)
    {
        var hidden = engine.ExcludedMeetingIds().ToHashSet();
        var provisional = meetings.Where(meeting => !hidden.Contains(meeting.Id) && IsUneditedProvisionalMeeting(meeting))
            .Select(meeting => meeting.Id).ToArray();
        if (provisional.Length == 0) return hidden;

        // Intake can merge a provisional recording into an existing one after its meeting row was created.
        var recorded = engine.RecordedMeetingIds();
        var detached = provisional.Where(id => !recorded.Contains(id)).ToArray();
        if (detached.Length == 0) return hidden;

        // Summary rows omit transcript lines. Check the persisted content before hiding detached rows.
        var saved = repository.MeetingIdsWithSavedContent(detached);
        hidden.UnionWith(detached.Where(id => !saved.Contains(id)));
        return hidden;
    }

    private static bool IsUneditedProvisionalMeeting(StoredMeeting meeting) =>
        (meeting.Capture is not null || meeting.SourceState is (RecordingState.Discovered or RecordingState.WaitingStable
            or RecordingState.WaitingConfirmation or RecordingState.Ready))
        && !meeting.Source.IsComplete && meeting.Source.Lines is not { Count: > 0 } && meeting.Source.SpeakerExclusionVersion is null
        && meeting.StartTimeSource is (MeetingStartTimeSource.Unknown or MeetingStartTimeSource.Filename or MeetingStartTimeSource.Capture)
        && (meeting.EndUtc is null || meeting.EndUtc == meeting.Capture?.EndedAt)
        && meeting.UserTitle is null && meeting.ManualMinutesTitle is null && meeting.TitleBackfill is null
        && meeting.CurrentVersionId is null && meeting.CandidateVersionId is null;

    private void EnsureMeetingVisible(Guid id)
    {
        if (engine.GetRecordingVisibility(id) != RecordingVisibility.Library)
            throw new KeyNotFoundException("这场会议当前不在录音库");
    }

    private async Task<MinutesJob?> ClaimVisibleJobAsync(CancellationToken ct)
    {
        await operations.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (repository.TryClaimNextJob(hold: true) is { } job)
            {
                if (job.Kind == MinutesJobKind.Day || !Guid.TryParse(job.Target, out var id)
                    || engine.GetRecordingVisibility(id) == RecordingVisibility.Library)
                    return job;
                try { repository.SetJobState(job.Id, MinutesJobState.NotRequested); }
                finally { MeetingMinutesRepository.ReleaseJob(job.Id); }
            }
            return null;
        }
        finally { operations.Release(); }
    }
}
