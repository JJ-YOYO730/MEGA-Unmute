using System.Text.Json.Serialization;

namespace MeetingAudioAgent.Core.Assistant;

public enum CompanionKind { AfterMeeting, WrapUp, Question, CommitmentMention, WeeklyReview }
public enum CompanionCardState { Pending, Processed, Ignored }

public sealed record CompanionReminder(bool Enabled, int DailyLimit);

public sealed record CompanionSettings
{
    public CompanionReminder AfterMeeting { get; init; } = new(true, 3);
    public CompanionReminder WrapUp { get; init; } = new(true, 1);
    public CompanionReminder Question { get; init; } = new(true, 3);
    public TimeOnly WrapUpTime { get; init; } = new(18, 0);
    public TimeOnly? QuietStart { get; init; }
    public TimeOnly? QuietEnd { get; init; }
    public bool HabitsEnabled { get; init; } = true;
    public bool PersonMemoryEnabled { get; init; } = true;
    public bool WeeklyPraiseEnabled { get; init; } = true;
    public bool WeeklyReviewEnabled { get; init; } = true;
    public TimeOnly WeeklyReviewTime { get; init; } = new(17, 30);
    public bool FloatingPipEnabled { get; init; } = true;

    internal CompanionReminder For(CompanionKind kind) => kind switch
    {
        CompanionKind.AfterMeeting or CompanionKind.CommitmentMention => AfterMeeting,
        CompanionKind.WrapUp => WrapUp,
        CompanionKind.Question => Question,
        CompanionKind.WeeklyReview => new(WeeklyReviewEnabled, 1),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}

public sealed record CompanionFact(string Id, string Text, DateTimeOffset? TimeUtc, Guid? MeetingId,
    IReadOnlyList<FollowUpEvidence> Evidence, FollowUpTaskState? TaskState = null, Guid? ScheduleId = null)
{
    [JsonIgnore] public string? ItemTitle { get; init; }
    [JsonIgnore] public DateTimeOffset? RescheduledToUtc { get; init; }
}

public sealed record CompanionHabit(string Id, string Text, IReadOnlyList<CompanionFact> Samples)
{
    public IReadOnlyList<FollowUpEvidence> Evidence => Samples.SelectMany(sample => sample.Evidence)
        .DistinctBy(item => (item.MeetingId, item.UtteranceId)).ToArray();
}

public sealed record CompanionRescheduleSuggestion(string Label, DateTimeOffset DueUtc,
    IReadOnlyList<FollowUpEvidence> Evidence)
{
    public IReadOnlyList<CompanionFact> Samples { get; init; } = [];
}

public sealed record CompanionPersonMemory(Guid PersonId, IReadOnlyList<CompanionFact> Meetings,
    IReadOnlyList<CompanionFact> FromThem, IReadOnlyList<CompanionFact> FromYou, IReadOnlyList<CompanionFact> Topics,
    CompanionFact? LastMet)
{
    internal static CompanionPersonMemory Empty(Guid personId) => new(personId, [], [], [], [], null);
}

public sealed record CompanionWrapUp(int MeetingCount, int NewTaskCount, CompanionFact? FirstTomorrow, CompanionHabit? Habit)
{
    public DateOnly? LocalDay { get; init; }
    public IReadOnlyList<CompanionFact> Meetings { get; init; } = [];
    public IReadOnlyList<CompanionFact> NewTasks { get; init; } = [];
    public string? WeeklyPraise { get; init; }
}

public sealed record CompanionCard(string Id, CompanionKind Kind, string Title, string Body, DateTimeOffset CreatedAtUtc)
{
    public CompanionCardState State { get; init; }
    public DateTimeOffset? PresentedAtUtc { get; init; }
    public DateTimeOffset? ReadAtUtc { get; init; }
    public bool Deferred { get; init; }
    public bool CanUndo { get; init; }
    public bool QuestionDeclined { get; init; }
    public IReadOnlyList<FollowUpTask> Tasks { get; init; } = [];
    public IReadOnlyList<FollowUpEvidence> Evidence { get; init; } = [];
    public CompanionWrapUp? WrapUp { get; init; }
    public string? QuestionReason { get; init; }
    public Guid? VoicePersonId { get; init; }
    public DateOnly? ReviewWeek { get; init; }
    public WeeklyReview? WeeklyReview { get; init; }
    public string? CommitmentId { get; init; }
}

internal enum CompanionChangeKind { Accepted, Rescheduled, Completed, Reopened }

internal sealed record CompanionChange(long Id, string TaskId, CompanionChangeKind Kind, DateTimeOffset AtUtc,
    DateTimeOffset? BeforeDueUtc, DateTimeOffset? AfterDueUtc);

internal sealed record CompanionTaskChange(FollowUpTask Before, FollowUpTask After, long[] HistoryIds);

internal sealed record CompanionMemoryReset(DateTimeOffset AtUtc, long LastChangeId);
internal sealed record CompanionMemoryDeletion(string Id, DateTimeOffset AtUtc, long LastChangeId, bool Never);
