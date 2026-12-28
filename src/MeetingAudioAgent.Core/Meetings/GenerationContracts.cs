using MeetingAudioAgent.Core.TextProcessing;
using MeetingAudioAgent.Core.Contracts;
using System.Text.Json.Serialization;

namespace MeetingAudioAgent.Core.Meetings;

public sealed record MeetingLine(string Id, Guid UtteranceId, int ChunkIndex, int Ordinal,
    long? StartMs, long? EndMs, string Speaker, string Identity, string Text, bool ReliableTiming,
    string? SpeakerIdentity = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RecognitionWarning { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MeetingSpeakerNumber { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DingTalkSpeakerName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MeetingPageSpeakerName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MeetingPageSpeakerSource { get; init; }
}

public sealed record MeetingTranscript(Guid MeetingId, string RecordingName, DateTimeOffset? StartUtc,
    DateTimeOffset? EndUtc, long? DurationMs, string TimeZoneId, bool IsComplete, string CoverageMessage,
    string InputVersion, IReadOnlyList<MeetingLine> Lines)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SplitForParallelExtraction { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SpeakerExclusionVersion { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool NoConversationDetected { get; init; }
    [JsonIgnore]
    public bool CanRefreshArchive => IsComplete && (Lines.Count > 0 || SpeakerExclusionVersion is not null);
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MeetingPersonName>? PersonRoster { get; init; }
}

public sealed record EvidencePoint(string Id, string Text, IReadOnlyList<string> LineIds);
public sealed record MeetingActionEvidence(string Action, string? Owner, string? RequestedFrom,
    string? Recipient, string? Condition, string? DueRaw, string? DueValue, string DueStrength,
    string Assignment, IReadOnlyList<string> LineIds)
{
    public string? OwnerIdentity { get; init; }
    public string? RecipientIdentity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OwnerSourceSpelling { get; init; }
}
public sealed record MeetingAuxiliary(string Title, string Summary, IReadOnlyList<EvidencePoint> Highlights,
    IReadOnlyList<EvidencePoint> Questions)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MeetingActionEvidence>? ActionEvidence { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<EvidencePoint>? DecisionEvidence { get; init; }
}
public sealed record MinutesArtifact(string DataJson, string Html, string PlainText, MeetingAuxiliary Auxiliary)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsProvisional { get; init; }
    [JsonIgnore]
    public IReadOnlyDictionary<string, IReadOnlyList<PersonNameLink>>? NameLinks { get; init; }
}
public sealed record DayMeetingInput(Guid MeetingId, string Title, string Summary, MeetingAuxiliary Auxiliary,
    bool IsManualEdit = false, string? CurrentBody = null)
{
    // Transient scheduling hint. Never send it to the model or include it in a request fingerprint.
    [JsonIgnore]
    internal bool RestoredLocally { get; init; }
    [JsonIgnore]
    internal Guid? RestoredDuringDayRequest { get; init; }
}
public sealed record DayPoint(string Id, string Text, IReadOnlyList<Guid> MeetingIds,
    IReadOnlyDictionary<Guid, string[]>? LineIds = null);
public sealed record DayDigest(IReadOnlyList<DayPoint> Highlights);

/// <summary>One durable network checkpoint; already saved responses are reused on retries.</summary>
public interface IGenerationCheckpoint
{
    TextUsageContext? UsageContext => null;
    Task<string> GetOrRequestAsync(string stepKey, string requestFingerprint,
        Func<CancellationToken, Task<string>> request, CancellationToken ct = default);
    Task InvalidateAsync(string stepKey, CancellationToken ct = default);
}

public interface IMinutesGenerator
{
    string TemplateVersion { get; }
    Task<MinutesArtifact> GenerateAsync(MeetingTranscript source, TextApiConfiguration configuration,
        IGenerationCheckpoint checkpoint, IProgress<string>? progress = null, CancellationToken ct = default);
    Task<DayDigest> GenerateDayAsync(DateOnly day, string timeZoneId, IReadOnlyList<DayMeetingInput> meetings,
        TextApiConfiguration configuration, IGenerationCheckpoint checkpoint,
        IProgress<string>? progress = null, CancellationToken ct = default);
}

public sealed class GenerationFailureException(string message, bool uncertain = false,
    string? stepKey = null, bool invalidResponse = false, Exception? inner = null) : Exception(message, inner)
{
    public bool Uncertain { get; } = uncertain;
    public string? StepKey { get; } = stepKey;
    public bool InvalidResponse { get; } = invalidResponse;
    // Account or local policy prevented dispatch. A provider error or an uncertain
    // response must never be presented as a purely local answer.
    internal bool BlockedBeforeSend { get; init; }
}
