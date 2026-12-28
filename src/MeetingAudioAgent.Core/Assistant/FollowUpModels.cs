using System.Text.Json.Serialization;
using MeetingAudioAgent.Core.Contracts;

namespace MeetingAudioAgent.Core.Assistant;

public enum FollowUpDirection { Promised, Waiting }
public enum FollowUpTaskState { Suggested, Open, Completed, Archived, Dismissed }
public enum FollowUpUpdateKind { Complete, Reschedule }

public sealed record FollowUpSettings
{
    public Guid? SelfPersonId { get; init; }
    public bool DesktopNotificationsEnabled { get; init; }
    public string TimeZoneId { get; init; } = "Asia/Shanghai";
    public TimeOnly WorkdayStart { get; init; } = new(9, 0);
    public TimeOnly WorkdayEnd { get; init; } = new(18, 0);
    public TimeOnly DefaultDueTime { get; init; } = new(17, 0);
    public bool WeekdaysOnly { get; init; } = true;
}

public sealed record FollowUpEvidence(Guid MeetingId, string MeetingTitle, string LineId, Guid UtteranceId,
    string OriginalText, string Speaker, long? StartMs, DateTimeOffset? SpokenAt,
    long? EndMs = null, string? ContextBefore = null, string? ContextAfter = null)
{
    public bool SourceAvailable { get; init; } = true;
    public bool SourceMeetingDeleted { get; init; }
    public DateTimeOffset? MeetingStartUtc { get; init; }
}

public sealed record FollowUpDeadline(string RawText, DateOnly? LocalDate, DateTimeOffset? DueUtc,
    bool IsTentative, bool IsDateOnly, string? Note = null)
{
    public DateOnly? WindowStartLocal { get; init; }
    public DateOnly? WindowEndLocal { get; init; }
}

public sealed record FollowUpTask(string Id, Guid SelfPersonId, string Title, string? Owner, string? Recipient,
    FollowUpDirection? Direction, FollowUpTaskState State, FollowUpDeadline? ProposedDeadline,
    DateTimeOffset? DueUtc, DateTimeOffset? SnoozedUntilUtc, string? ReviewReason, IReadOnlyList<FollowUpEvidence> Evidence)
{
    public string? Project { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
    public bool DesktopMuted { get; init; }

    [JsonIgnore] public IReadOnlyDictionary<string, IReadOnlyList<PersonNameLink>>? NameLinks { get; init; }
    [JsonIgnore] public string DisplayTitle => PersonNameLink.Display(Title, NameLinks?.GetValueOrDefault("title"));
    [JsonIgnore] public string? DisplayOwner => Owner is null ? null : PersonNameLink.Display(Owner, NameLinks?.GetValueOrDefault("owner"));
    [JsonIgnore] public string? DisplayRecipient => Recipient is null ? null : PersonNameLink.Display(Recipient, NameLinks?.GetValueOrDefault("recipient"));

    [JsonInclude] internal string? SourceAction { get; init; }
    [JsonInclude] internal string? OwnerIdentity { get; init; }
    [JsonInclude] internal string? RecipientIdentity { get; init; }
    [JsonInclude] internal bool CompanionQuestionCandidate { get; init; }
    [JsonInclude] internal bool IsCurrent { get; init; } = true;
    [JsonInclude] internal IReadOnlyList<CommitmentActivity> Activities { get; init; } = [];
}

public sealed record FollowUpUpdate(string Id, string TaskId, FollowUpUpdateKind Kind, string Title,
    FollowUpDeadline? ProposedDeadline, IReadOnlyList<FollowUpEvidence> Evidence)
{
    [JsonInclude] internal bool Reviewed { get; init; }
    [JsonInclude] internal bool Applied { get; init; }
    [JsonInclude] internal bool IsCurrent { get; init; } = true;
    [JsonInclude] internal DateTimeOffset? ExpectedDueUtc { get; init; }
}

public sealed record FollowUpSchedule(Guid Id, string Title, DateTimeOffset StartsUtc,
    Guid? PriorMeetingId = null, string? Project = null)
{
    public Guid? OwnerPersonId { get; init; }
}

public sealed record FollowUpReminder(string TaskId, string Title, DateTimeOffset TriggerAtUtc)
{
    internal Guid ClaimToken { get; init; }
    internal DateTimeOffset? ReplacedTriggerAtUtc { get; init; }
}
public sealed record FollowUpInsight(string Text, IReadOnlyList<FollowUpEvidence> Evidence)
{
    [JsonIgnore] internal bool MatchedCorrection { get; init; }
}
public sealed record FollowUpAnswer(string Answer, IReadOnlyList<FollowUpInsight> Findings);
public sealed record FollowUpPreparation(FollowUpSchedule Schedule, IReadOnlyList<FollowUpInsight> Decisions,
    IReadOnlyList<FollowUpTask> OpenTasks, string? Note)
{
    public IReadOnlyList<FollowUpInsight> Changes { get; init; } = [];
}

public sealed record FollowUpCenter(FollowUpSettings Settings, IReadOnlyList<PersonProfile> Persons,
    IReadOnlyList<FollowUpTask> Tasks, IReadOnlyList<FollowUpUpdate> Updates, IReadOnlyList<FollowUpSchedule> Schedule,
    IReadOnlyDictionary<Guid, string> MeetingProjects);
