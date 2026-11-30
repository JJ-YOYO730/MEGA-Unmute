using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

public sealed partial class CompanionService
{
    private readonly AgentEngine? voiceEngine;
    private long voiceQuestionRevision;
    private (long Revision, FollowUpSettings Profile, DateOnly Day, CompanionReminder Reminder)? checkedVoiceQuestions;

    public void InvalidateVoiceQuestions() => Interlocked.Increment(ref voiceQuestionRevision);

    private async Task RefreshVoiceQuestionsAsync(FollowUpSettings profile, CompanionReminder reminder,
        IReadOnlyList<MeetingSummary> meetings, DateOnly day, TimeZoneInfo zone, DateTimeOffset now, CancellationToken ct)
    {
        if (voiceEngine is null || !reminder.Enabled) return;
        var revision = (Source: Volatile.Read(ref voiceQuestionRevision), profile, day, reminder);
        if (checkedVoiceQuestions == revision) return;

        var first = CompanionRules.At(day, TimeOnly.MinValue, zone);
        var next = CompanionRules.At(day.AddDays(1), TimeOnly.MinValue, zone);
        var oldest = Read(db => db.PendingCompanionCards(profile.SelfPersonId).Where(card => card.VoicePersonId.HasValue)
            .Select(card => CompanionRules.At(CompanionRules.Day(card.CreatedAtUtc, zone), TimeOnly.MinValue, zone))
            .DefaultIfEmpty(first).Min(), () => first);
        var suggestions = await voiceEngine.GetRecentVoiceAdvisoriesAsync(oldest < first ? oldest : first, ct).ConfigureAwait(false);
        var byMeeting = meetings.ToDictionary(meeting => meeting.Id);
        var cards = suggestions.Where(item => item.SuggestedAtUtc <= now)
            .Select(item => MakeVoiceQuestion(item, byMeeting.GetValueOrDefault(item.RecordingId), profile.SelfPersonId, now))
            .Where(item => CompanionRules.HasQuote(item.Card.Evidence[0]))
            .DistinctBy(item => item.Card.Id).ToDictionary(item => item.Card.Id);
        ct.ThrowIfCancellationRequested();

        var saved = repository.Write(db =>
        {
            if (Volatile.Read(ref voiceQuestionRevision) != revision.Source || CurrentProfile(db) != profile.SelfPersonId
                || (db.ReadCompanionSettings() ?? DefaultSettings).Question != reminder)
                return false;
            foreach (var stored in db.PendingCompanionCards(profile.SelfPersonId).Where(card => card.VoicePersonId.HasValue))
            {
                if (!cards.TryGetValue(stored.Id, out var proposed))
                    db.SaveCompanionCard(stored with { State = CompanionCardState.Ignored, Evidence = [] });
                else if (stored.Body != proposed.Card.Body || !stored.Evidence.SequenceEqual(proposed.Card.Evidence))
                    db.SaveCompanionCard(stored with { Body = proposed.Card.Body, Evidence = proposed.Card.Evidence });
            }
            // Count admitted questions even after they are confirmed, rejected or ignored.
            var remaining = Math.Min(3, reminder.DailyLimit) - db.VoiceQuestionCount(first, next);
            foreach (var item in cards.Values.Where(item => item.SuggestedAtUtc >= first)
                .OrderByDescending(item => item.SuggestedAtUtc).ThenBy(item => item.Card.Evidence[0].StartMs))
            {
                if (remaining <= 0) break;
                if (!db.TryInsertCompanionCard(profile.SelfPersonId, item.Card)) continue;
                db.RecordVoiceQuestionAdmission(now);
                remaining--;
            }
            return true;
        });
        if (saved) checkedVoiceQuestions = revision;
    }

    private static (CompanionCard Card, DateTimeOffset SuggestedAtUtc) MakeVoiceQuestion(
        VoiceAdvisory suggestion, MeetingSummary? meeting, Guid? profile, DateTimeOffset now)
    {
        var id = CompanionRules.CardId(CompanionKind.Question, profile,
            $"voice:{suggestion.RecordingId:N}:{suggestion.SpeakerKey}:{suggestion.PersonId:N}");
        var evidence = new FollowUpEvidence(suggestion.RecordingId, meeting?.Title ?? suggestion.RecordingName,
            suggestion.UtteranceId.ToString("N"), suggestion.UtteranceId, suggestion.Text, "发言人待确认", suggestion.StartMs,
            null, suggestion.EndMs) { MeetingStartUtc = meeting?.StartUtc };
        return (new CompanionCard(id, CompanionKind.Question, "不确定就问", $"这句可能是 {suggestion.PersonName} 说的。", now)
        {
            VoicePersonId = suggestion.PersonId,
            Evidence = [evidence]
        }, suggestion.SuggestedAtUtc);
    }

    public async Task<bool> ResolveVoiceQuestionAsync(string id, bool accept, CancellationToken ct = default)
    {
        if (voiceEngine is null || reviewOnly) return false;
        await refresh.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ReadCard(id) is not { State: CompanionCardState.Pending, VoicePersonId: { } personId, Evidence: [var evidence] })
                return false;
            var resolved = await voiceEngine.ResolveVoiceAdvisoryAsync(evidence.MeetingId, evidence.UtteranceId, personId, accept, ct)
                .ConfigureAwait(false);
            if (resolved) MarkProcessed(id);
            else Ignore(id);
            return resolved;
        }
        finally { refresh.Release(); }
    }
}
