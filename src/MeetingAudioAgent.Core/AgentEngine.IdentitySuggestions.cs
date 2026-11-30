using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    public Task<IReadOnlyList<IdentityHistorySession>> GetIdentityReviewHistoryAsync(Guid recordingId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureRecordingVisible(recordingId);
        var current = store.GetRecording(recordingId);
        var currentParts = (current.SegmentRecordingIds ?? []).Append(recordingId).ToHashSet();
        var sessions = new List<IdentityHistorySession>();
        var seenContent = new HashSet<string>(StringComparer.Ordinal);
        if (current.ContentHash is { Length: > 0 } hash) seenContent.Add(hash);
        foreach (var meeting in store.GetLibraryRecordings())
        {
            ct.ThrowIfCancellationRequested();
            if (meeting.CombinedRecordingId is not null || currentParts.Contains(meeting.Id)
                || meeting.SegmentRecordingIds?.Any(currentParts.Contains) == true
                || meeting.ContentHash is { Length: > 0 } content && !seenContent.Add(content)) continue;

            var (lines, exclusions) = store.ReadTranscriptSpeech(meeting.Id);
            var selected = new TranscriptSpeechFilter(exclusions).Visible(lines).Where(line => line.IdentitySource == IdentitySource.Manual
                && line.ManualPersonId.HasValue && !line.IsOverlapping).ToArray();
            if (selected.Length > 0) sessions.Add(new(meeting.Id, meeting.Name, selected));
        }
        return Task.FromResult<IReadOnlyList<IdentityHistorySession>>(sessions);
    }
}
