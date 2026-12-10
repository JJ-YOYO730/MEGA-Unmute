using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

public sealed partial class FollowUpService
{
    public int ReadCompletedThisWeek()
    {
        var now = UtcNow;
        return repository.Read(db =>
        {
            var profile = db.Settings() ?? defaults;
            var zone = MeetingTime.GetTimeZone(profile.TimeZoneId);
            var (first, last) = WeekWindow(WeekStart(CompanionRules.Day(now, zone)), zone, now);
            return ReadCommitmentHistory(db, profile.SelfPersonId, first).Count(item => Completed(item, first, last));
        }, () => 0);
    }

    public async Task<MeetingSpeechShare?> ReadSpeechShareAsync(MeetingSummary summary, Guid person, CancellationToken ct = default)
    {
        var evidence = (await LoadMeetingsAsync([summary], ct).ConfigureAwait(false)).FirstOrDefault();
        if (evidence is null || !evidence.Source.IsComplete) return null;
        var participants = MeetingParticipants.From(evidence.Source);
        var self = participants.Speakers.FirstOrDefault(speaker => speaker.PersonId == person);
        return self is { SpeechMs: > 0 } && participants.Share(self.SpeechMs) is { } share
            ? new(share, self.ConfirmedSpeechMs) : null;
    }
}

public sealed record MeetingSpeechShare(int Percent, long ConfirmedSpeechMs);
