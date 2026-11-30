namespace MeetingAudioAgent.Core.Assistant;

public enum CommitmentEventKind { Origin, Accepted, Rescheduled, Mentioned, Reminded, Completed, Archived, Reopened }

internal sealed record CommitmentActivity(CommitmentEventKind Kind, DateTimeOffset AtUtc, DateTimeOffset? DueUtc,
    FollowUpDirection? Direction, FollowUpEvidence? Evidence = null);

public sealed record CommitmentEvent(CommitmentEventKind Kind, DateTimeOffset? AtUtc, string? Actor,
    DateTimeOffset? DueUtc, FollowUpEvidence? Evidence);

public sealed record CommitmentTimeline(IReadOnlyList<CommitmentEvent> Events, string? SecondMention, string? Title = null);

public sealed record WeeklyReviewFact(string Text, int Count, IReadOnlyList<FollowUpEvidence> Evidence);

public sealed record WeeklyReview(DateOnly Start, DateOnly End, int MeetingCount, int NewCount, int CompletedCount,
    IReadOnlyList<WeeklyReviewFact> Topics, IReadOnlyList<WeeklyReviewFact> Blocked,
    IReadOnlyList<WeeklyReviewFact> FrequentPeople);

internal sealed record WeeklyTaskHistory(FollowUpTask Task, IReadOnlyList<CommitmentActivity> Activities);
