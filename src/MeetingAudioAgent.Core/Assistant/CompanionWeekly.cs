using System.Globalization;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

public sealed partial class CompanionService
{
    internal static DateTimeOffset WeeklyReviewAt(DateOnly day, FollowUpSettings profile, CompanionSettings settings, TimeZoneInfo zone) =>
        CompanionRules.At(FollowUpService.LastWorkday(day, profile), settings.WeeklyReviewTime, zone);

    private static string WeeklyCardId(Guid? self, DateOnly week) => CompanionRules.CardId(CompanionKind.WeeklyReview,
        self, week.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    private static CompanionCard CreateWeeklyCard(WeeklyReview review, Guid? self, DateTimeOffset now) =>
        new(WeeklyCardId(self, review.Start), CompanionKind.WeeklyReview, "本周回看",
            $"本周 {review.MeetingCount} 场会议，完成 {review.CompletedCount} 项跟进，新增 {review.NewCount} 项。", now)
        {
            ReviewWeek = review.Start, WeeklyReview = review,
            Evidence = review.Topics.Concat(review.Blocked).Concat(review.FrequentPeople).SelectMany(item => item.Evidence)
                .DistinctBy(item => (item.MeetingId, item.UtteranceId)).ToArray()
        };

    private async Task<CompanionCard[]> BuildMentionCardsAsync(FollowUpCenter center, IReadOnlyList<MeetingSummary> assessable,
        IReadOnlyList<MeetingSummary> all, TimeZoneInfo zone, DateTimeOffset now, CancellationToken ct)
    {
        var deleted = followUps.DeletedMeetingIds();
        var tasks = center.Tasks.Where(task => task.Evidence.FirstOrDefault() is { } origin && !deleted.Contains(origin.MeetingId)
            && assessable.Any(meeting => FollowUpService.IsMentionWindow(task, meeting, now))).ToArray();
        if (tasks.Length == 0) return [];
        var profile = center.Settings.SelfPersonId;
        var active = tasks.Where(task => task.State == FollowUpTaskState.Open).ToArray();
        var pendingIds = Read(db => active.Where(task => !db.HasCompanionCard(profile, MentionId(task.Id))).Select(task => task.Id).ToHashSet(),
            () => new HashSet<string>());
        if (pendingIds.Count == 0) return [];
        var sources = await followUps.LoadMeetingsAsync(assessable, ct).ConfigureAwait(false);
        var newlyMentioned = sources.SelectMany(source => FollowUpService.FindCommitmentMentions(source, tasks, center.Persons, now))
            .Where(item => pendingIds.Contains(item.Task.Id)).OrderBy(item => item.Evidence.MeetingStartUtc)
            .DistinctBy(item => item.Task.Id).ToArray();
        var cards = new List<CompanionCard>();
        foreach (var (task, evidence) in newlyMentioned)
        {
            // A late refresh of a third discussion must not call it the second mention.
            var earlier = all.Where(meeting => meeting.StartUtc < evidence.MeetingStartUtc
                && FollowUpService.IsMentionWindow(task, meeting, now)).ToArray();
            var previous = await followUps.LoadMeetingsAsync(earlier, ct).ConfigureAwait(false);
            if (previous.Any(source => FollowUpService.FindCommitmentMentions(source, center.Tasks, center.Persons, now)
                .Any(match => match.Task.Id == task.Id))) continue;
            var original = task.Evidence[0];
            cards.Add(new(MentionId(task.Id), CompanionKind.CommitmentMention, "再次提到一项承诺",
                FollowUpService.SecondMentionText(original, evidence, zone, now), now)
            { CommitmentId = task.Id, Evidence = [original, evidence] });
        }
        return cards.ToArray();

        string MentionId(string taskId) => CompanionRules.CardId(CompanionKind.CommitmentMention, profile, taskId);
    }
}
