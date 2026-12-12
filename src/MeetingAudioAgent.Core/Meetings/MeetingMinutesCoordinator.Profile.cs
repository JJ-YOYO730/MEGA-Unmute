using MeetingAudioAgent.Core.Assistant;

namespace MeetingAudioAgent.Core.Meetings;

public sealed partial class MeetingMinutesCoordinator
{
    // Use the saved minutes and metadata only. Profile permission for minutes does not read original transcript turns.
    internal async Task<IReadOnlyList<ProfileMinutes>> GetProfileMinutesAsync(CancellationToken ct)
    {
        EnsureInitialized();
        var entries = new List<ProfileMinutes>();
        var excluded = engine.ExcludedMeetingIds();
        foreach (var (meeting, brief, _) in repository.GetMeetingSummaryRows())
        {
            ct.ThrowIfCancellationRequested();
            if (excluded.Contains(meeting.Id) || brief is null || brief.IsProvisional || brief.InputVersion != meeting.Source.InputVersion
                || brief.SourceSpeakerExclusionVersion != await engine.GetSpeakerExclusionVersionAsync(meeting.Id, ct).ConfigureAwait(false)) continue;
            if (repository.GetVersion(brief.Id)?.Artifact.Auxiliary is { ActionEvidence.Count: > 0 } summary)
                entries.Add(new(meeting.Id, MeetingTitles.Display(meeting, summary.Title, !backfillTitles).Title, meeting.StartUtc, summary.ActionEvidence));
        }
        return entries;
    }
}
