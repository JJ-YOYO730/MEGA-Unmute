using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core.Meetings;

public enum MinutesJobState { NotRequested, Queued, Generating, Completed, Failed, Uncertain }
public enum MeetingStartTimeSource { Unknown, Filename, Manual, Capture }

internal sealed record PreviousTextAttempt(bool Uncertain, bool Quota, DateTimeOffset? ResetAt,
    string Destination, string ReviewKey)
{
    internal bool ChangedCredential { get; init; }
}

public sealed record MeetingSummary(Guid Id, string Title, string RecordingName,
    DateTimeOffset? StartUtc, DateTimeOffset? EndUtc, long? DurationMs, bool IsComplete,
    string CoverageMessage, MinutesJobState Status, bool NeedsUpdate, bool HasMinutes,
    bool IsManuallyEdited, string? Error, Guid? CurrentVersionId, Guid? CandidateVersionId,
    string? TimeCandidate, RecordingState SourceState = RecordingState.Discovered, string? ProcessingStage = null,
    string? ShortSummary = null, bool IsPartialMinutes = false, MeetingStartTimeSource StartTimeSource = MeetingStartTimeSource.Unknown,
    string? ArchiveDirectory = null, string? ArchiveError = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ArchiveTargetPath { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? TranscriptOutputRoot { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool HasExcludedSpeakers { get; init; }
    public bool RequiresGenerationConfirmation { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal PreviousTextAttempt? PreviousService { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanRetryFailedMinutes { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool QuotaFailure => Status == MinutesJobState.Failed && Net.ServiceQuota.IsQuotaNotice(Error);
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset? QuotaResetAt => QuotaFailure ? Net.ServiceQuota.MessageResetAt(Error) : null;
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? SourceInputVersion { get; init; }
    // Missing metadata must not prevent older providers from resolving references.
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool MayHaveDecisionEvidence { get; init; } = true;
    public string? MinutesPresentationVersion { get; init; }
    public ProcessingEstimate? Progress { get; init; }
    public bool HasHiddenMinutes { get; init; }
    public bool IsProvisionalMinutes { get; init; }
    public TimeSpan? RecordingToMinutesElapsed { get; init; }
    public string? SourceLabel { get; init; }
    public bool CanUndoTitleBackfill { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasExplicitTitle { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ProcessingAttempt { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset? MinutesCreatedAtUtc { get; init; }
}

public sealed record MinutesVersion(Guid Id, Guid MeetingId, DateTimeOffset CreatedAtUtc,
    string InputVersion, string ConfigurationVersion, string TemplateVersion, MinutesArtifact Artifact,
    bool IsManualEdit = false, int EditRevision = 0, bool IsPartial = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceSpeakerExclusionVersion { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TimeSpan? RecordingToMinutesElapsed { get; init; }
    // Replaying an existing response locally does not grant a new automatic request.
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    internal bool RestoredLocally { get; init; }
    // A pending hourly digest has no frozen input yet. Do not expand that request
    // with an offline restoration. A later independent request has a different ID.
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal Guid? RestoredDuringDayRequest { get; init; }
    // An old title cut at 20 characters can look identical to a complete new title.
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    internal bool UseFullTitle { get; init; }
}

public sealed record MeetingQuestion(string Id, Guid MeetingId, string Text, IReadOnlyList<string> LineIds,
    bool Confirmed = false, bool IsCurrent = true);

public sealed record MeetingVoiceCandidate(Guid PersonId, string Name);

public sealed record MeetingDetail(MeetingSummary Meeting, MeetingTranscript Source,
    MinutesVersion? CurrentVersion, IReadOnlyList<MinutesVersion> Versions,
    IReadOnlyList<MeetingQuestion> Questions)
{
    public MinutesJobState Status => Meeting.Status;
    public bool NeedsUpdate => Meeting.NeedsUpdate;
    public IReadOnlyDictionary<Guid, MeetingVoiceCandidate>? VoiceCandidates { get; init; }
}

internal sealed record DayRequestReview(string Destination, string ReviewKey, bool Uncertain);

public sealed record DayDashboard(DateOnly Day, string TimeZoneId, IReadOnlyList<MeetingSummary> Meetings,
    IReadOnlyList<MeetingSummary> UnknownTimeMeetings, IReadOnlyList<DayPoint> Highlights,
    IReadOnlyList<MeetingQuestion> Questions, string Coverage, string? DayError,
    MinutesJobState Status, bool NeedsUpdate = false)
{
    public ProcessingEstimate? Progress { get; init; }
    public DateTimeOffset? HighlightsUpdatedAt { get; init; }
    public bool IsUpdatePending { get; init; }
    internal DayRequestReview? Review { get; init; }
    internal string? RetryAttempt { get; init; }
    internal bool CanRetryDay => Review is not null || Status is MinutesJobState.Failed or MinutesJobState.Uncertain;
}

/// <summary>A single SQLite read transaction supplies every ASR row in this snapshot.</summary>
public sealed record RecordingTranscriptSnapshot(Recording Recording, IReadOnlyList<Chunk> Chunks,
    IReadOnlyList<Utterance> Utterances, IReadOnlyList<SourceVersion> Sources)
{
    public string? SpeakerExclusionVersion { get; init; }
    public bool HasSpeakerExclusions => SpeakerExclusionVersion is not null;
    [System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlyList<Utterance>? MeetingPageAttributionTimeline { get; init; }
}

public sealed record MeetingSourceSnapshot(RecordingTranscriptSnapshot Recording,
    IReadOnlyDictionary<Guid, string> PersonNames);

internal sealed record StoredMeeting(Guid Id, string RecordingName, string? UserTitle,
    DateTimeOffset? StartUtc, DateTimeOffset? EndUtc, string? TimeCandidate, MeetingTranscript Source,
    RecordingState SourceState, bool AutoEligible, Guid? CurrentVersionId = null,
    Guid? CandidateVersionId = null, MeetingStartTimeSource StartTimeSource = MeetingStartTimeSource.Unknown)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CaptureMetadata? Capture { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsCombinedRecording { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public MeetingTitleBackfill? TitleBackfill { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ManualMinutesTitle { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? UnsentAutomaticReview { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<Guid, MeetingVoiceCandidate>? VoiceCandidates { get; init; }
}

internal sealed record MeetingTitleBackfill(string OriginalTitle, string? SuggestedTitle, Guid VersionId,
    bool Undone = false, string? SourceSpeakerExclusionVersion = null);

internal enum MinutesJobKind { Meeting, Day, MeetingSegment }
internal sealed record MinutesJob(Guid Id, MinutesJobKind Kind, string Target, string JobKey,
    MinutesJobState State, string InputVersion, string ConfigurationVersion, string TemplateVersion,
    string InputJson, string ConfigurationJson, DateTimeOffset CreatedAtUtc,
    string? Error = null, bool AllowPartial = false, bool ExplicitAdoption = false, string? Stage = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? StageStartedAtUtc { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal string AttemptKey => $"{Id:N}:{(StageStartedAtUtc ?? CreatedAtUtc).UtcTicks}";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? CredentialBinding { get; init; }
    public int? OwnerProcessId { get; init; }
    public long? OwnerProcessStartTicks { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RecordingEndedAtUtc { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceSpeakerExclusionVersion { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? DayFingerprintVersion { get; init; }
}
internal enum CheckpointState { Requesting, ResponseSaved, Failed, Uncertain, Invalid }
internal sealed record GenerationStep(Guid JobId, string Key, string Fingerprint,
    CheckpointState State, string? Response = null, string? Error = null);
internal sealed record MinutesVersionBrief(
    Guid Id, string InputVersion, string ConfigurationVersion, string TemplateVersion, string Title, string Summary,
    bool IsManualEdit, bool IsPartial, bool IsProvisional, string? SourceSpeakerExclusionVersion, TimeSpan? RecordingToMinutesElapsed)
{
    public DateTimeOffset? CreatedAtUtc { get; init; }

    public bool HasDecisionEvidence { get; init; }

    public static MinutesVersionBrief From(MinutesVersion version) => new(version.Id, version.InputVersion, version.ConfigurationVersion, version.TemplateVersion,
        version.Artifact.Auxiliary.Title, version.Artifact.Auxiliary.Summary, version.IsManualEdit, version.IsPartial,
        version.Artifact.IsProvisional || MinutesPresentation.IsHistoricalFallback(version),
        version.SourceSpeakerExclusionVersion, version.RecordingToMinutesElapsed)
    {
        CreatedAtUtc = version.CreatedAtUtc,
        HasDecisionEvidence = version.Artifact.Auxiliary.DecisionEvidence is { Count: > 0 }
    };
}

internal sealed class ObsoleteMeetingSourceException() : Exception("会议发言排除已修改，请按当前原文重新整理。");
internal sealed record StoredDay(string Key, DateOnly Day, string TimeZoneId, string InputVersion,
    DayDigest Digest, DateTimeOffset CreatedAtUtc, string ConfigurationVersion = "", string TemplateVersion = "")
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<Guid, string?>? SourceExclusionVersions { get; init; }
}
