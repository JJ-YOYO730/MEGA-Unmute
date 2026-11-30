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

    public async Task<int?> ReadSpeechShareAsync(MeetingSummary summary, Guid person, CancellationToken ct = default)
    {
        var source = (await LoadMeetingsAsync([summary], ct).ConfigureAwait(false)).FirstOrDefault();
        if (source is null || !source.Source.IsComplete) return null;
        var valid = source.Source.Lines.Where(line => line.ReliableTiming && line.StartMs >= 0 && line.EndMs > line.StartMs).ToArray();
        var self = valid.Where(line => FollowUpEvidenceAnalysis.IsManual(line) && FollowUpEvidenceAnalysis.PersonOf(line) == person);
        var mine = SpeechDuration(self);
        return mine == 0 ? null : (int)Math.Round(100.0 * mine / SpeechDuration(valid), MidpointRounding.AwayFromZero);
    }

    private static long SpeechDuration(IEnumerable<MeetingLine> lines)
    {
        long length = 0;
        long last = 0;
        foreach (var line in lines.OrderBy(line => line.StartMs))
        {
            var end = line.EndMs!.Value;
            if (end <= last) continue;
            length += end - Math.Max(last, line.StartMs!.Value);
            last = end;
        }
        return length;
    }
}
