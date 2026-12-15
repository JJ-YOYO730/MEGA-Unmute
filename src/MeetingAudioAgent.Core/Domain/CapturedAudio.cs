namespace MeetingAudioAgent.Core.Domain;

/// <summary>The local file and clock times supplied after the recorder closes its writer.</summary>
public sealed record CapturedAudio(Guid Id, string FilePath, string ArchiveRoot, string Title,
    DateTimeOffset StartedAt, DateTimeOffset EndedAt, TimeSpan Duration, bool Interrupted = false)
{
    public IReadOnlyList<DingTalkSpeakerSample>? DingTalkSpeakerSamples { get; init; }
    internal CaptureScreening? Screening { get; init; }
}

// Only the built-in recorder can pass along a local check, bound to the sealed audio.
internal sealed record CaptureScreening(string Sha256, string? Reason, string? Error);

public enum MeetingPageProvider { DingTalk, WeCom, Feishu }
public enum MeetingNameConfidence { Low, Medium, High }

// None also covers legacy captures, approximate readings and unverified fallback controls.
public enum MeetingNameEvidence { None, CaptionOcr, CardOcr, OcrWithDirectName }

// The original type and serialized property name are retained for existing recordings.
public sealed record DingTalkSpeakerSample(long AtMs, bool Available, string? Name)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public MeetingPageProvider Provider { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReliableName { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public MeetingNameEvidence NameEvidence { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AudioChannel? LaneHint { get; init; }
}

public sealed record CaptureMetadata(string ArchiveRoot, string Title, DateTimeOffset StartedAt, DateTimeOffset EndedAt,
    bool Interrupted)
{
    public string ResultsDirectory => ArchiveRoot;

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool MeetingPageSpeakerLabelsRevoked { get; init; }

    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal IReadOnlyList<DingTalkSpeakerSample>? DingTalkSpeakerSamples { get; init; }
}
