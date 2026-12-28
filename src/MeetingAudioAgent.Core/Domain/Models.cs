namespace MeetingAudioAgent.Core.Domain;

public sealed record SourceVersion(Guid Id, string Path, long Length, DateTimeOffset LastWriteUtc, string FileIdentity, string? Sha256 = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ImportedContentAlias { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CapturedByUnmute { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ArchivedCopy { get; init; }
}
public sealed record ProcessingConfig(string ApiBaseUrl, string Workspace, string Model, string PreprocessingVersion, int ChunkSeconds = 240)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Hotwords { get; init; }
}
public sealed record Recording(Guid Id, string Name, string? ContentHash, string? SnapshotPath, string ConfigVersion, RecordingState State, string? Error = null, long? DurationMs = null, string? ProcessingConfigJson = null, bool RequiresUserConfirmation = false, bool AutoEligible = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? CreatedAt { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RecordingFilterChecked { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CaptureMetadata? Capture { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public CaptureChannelLayout ChannelLayout { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? MicrophoneSelfOnlyRequested { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? RetranscribeWithSeparateChannels { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? MicrophoneSelfPersonId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SpeechProcessingNote { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? PreparationStartedAtUtc { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? SegmentRecordingIds { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? CombinedRecordingId { get; init; }
    // A merge may include imports without Capture metadata. Revoking hints here must not
    // change the participant evidence or voice samples of any original recording.
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    internal bool MergedPageCandidatesRevoked { get; init; }
    /// <summary>When the raw audio was removed under the retention setting; transcript and minutes stay.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? AudioRetiredAtUtc { get; init; }
}
public sealed record Chunk(Guid Id, Guid RecordingId, int Index, string ConfigVersion, string WavPath, long StartSample, long SampleCount, int SampleRate, string Sha256, ChunkState State = ChunkState.Pending, string? Error = null)
{
    public long StartMs => StartSample * 1000 / SampleRate;
    public long DurationMs => SampleCount * 1000 / SampleRate;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public AudioChannel Channel { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? MicrophoneSelfPersonId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AudioNonSpeechRange>? NonSpeechRanges { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal DingTalkLaneSilence? DingTalkLaneSilence { get; init; }
    // One categorical observation per 100 ms. No audio or identity is retained here.
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal byte[]? MeetingStereoActivity { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SourceRecordingId { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal MergedChunkOrigin? MergedOrigin { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? NextAttemptAtUtc { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int AutomaticRetryCount { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ManualRetryRequested { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool UncertainResultKept { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int UserRetryRevision { get; init; }
}
public sealed record Attempt(Guid Id, Guid ChunkId, int Number, AttemptState State, DateTimeOffset StartedAt, DateTimeOffset? EndedAt = null, int? HttpStatus = null, string? RequestId = null, string? UsageJson = null, string? RawResponsePath = null, string? RawResponseHash = null, string? Error = null, string? ParserVersion = null, bool ResponseRedacted = false);
public sealed record Utterance(Guid Id, Guid RecordingId, Guid ChunkId, int Index, string OriginalText, string? EditedText, string? RawSpeakerId, long? StartMs, long? EndMs, long? LocalStartMs, long? LocalEndMs, Guid? SuggestedPersonId = null, Guid? ManualPersonId = null, IdentitySource IdentitySource = IdentitySource.Unknown, bool IsLocked = false, string? TimingWarning = null, bool IsOverlapping = false, string? OriginalSentenceText = null, string? OriginalWordsJson = null)
{
    /// <summary>A meeting-scoped display name projected from DingTalk evidence, independent of person identity.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DingTalkSpeakerName { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MeetingPageSpeakerName { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MeetingPageSpeakerSource { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool MeetingPageSpeakerReliable { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public MeetingNameConfidence MeetingPageConfidence { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool MeetingPageStereoSupported { get; init; }
    // Transient display evidence, never a persisted identity or minutes input.
    [System.Text.Json.Serialization.JsonIgnore]
    internal MeetingPageSuggestion? MeetingPageSuggestion { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Contracts.VoiceDecisionEvidence? VoiceEvidence { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool VoiceRecheckPending { get; init; }
    public bool VoiceEnrollmentSuppressed { get; init; }
    public long? VoiceEnrollmentStartMs { get; init; }
    public long? VoiceEnrollmentEndMs { get; init; }
    public string? VoiceConfirmationBasis { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Contracts.TimeRange>? PrincipalSpeakerRanges { get; init; }
    public string DisplayText => EditedText ?? OriginalText;
    // Group identity names the principal speaker of an overlap. It carries no direct acoustic evidence for this line.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? GroupInheritedPersonId { get; init; }
    // Accepted match of the meeting cluster, independent of this overlap's own audio.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? MeetingMatchedPersonId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ExcludesGroupInheritedAudio => IsOverlapping && IdentitySource == IdentitySource.GroupInherited;
    public Guid? PersonId => ManualPersonId ?? SuggestedPersonId ??
        (IdentitySource == IdentitySource.GroupInherited ? GroupInheritedPersonId : null);
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExplicitlyClearedIdentity { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? AdvisoryPersonId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? VoiceAdvisedAtUnixMs { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? RejectedVoicePersonIds { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MeetingSpeakerKey { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? MeetingSpeakerNumber { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? VerifiedMicrophonePersonId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public float? MicrophoneSelfScore { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool MicrophoneFilterRestored { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ConfirmedEchoOfUtteranceId { get; init; }
    // The weak microphone turn was verified against the playback across its duration.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsVerifiedWeakEcho { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PossibleStereoEchoOfUtteranceId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ManualEchoOfUtteranceId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? FoldedEchoReference => ManualEchoOfUtteranceId ?? (IsVerifiedWeakEcho ? ConfirmedEchoOfUtteranceId : null);
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RecognitionWarning { get; init; }
}
public sealed record VoiceAdvisory(Guid RecordingId, string RecordingName, Guid UtteranceId, Guid PersonId,
    string PersonName, string SpeakerKey, string Text, long? StartMs, long? EndMs, DateTimeOffset SuggestedAtUtc);
public sealed record IdentityChange(Guid Id, Guid UtteranceId, Guid? PreviousPersonId, Guid? NewPersonId, IdentitySource Source, DateTimeOffset ChangedAt, string Reason);
public sealed record TextChange(Guid Id, Guid UtteranceId, string? PreviousEditedText, string? NewEditedText, DateTimeOffset ChangedAt);
public sealed record RecordingSummary(Guid Id, string Name, RecordingState State, string? SourcePath, string? SnapshotPath, long? DurationMs, int CompletedChunks, int TotalChunks, string? Error, string? ContentHash = null)
{
    public RecordingVisibility Visibility { get; init; }
    public DateTimeOffset? ExcludedAtUtc { get; init; }
    public string? FilterReason { get; init; }
    public bool AudioWasRecycled { get; init; }
    public bool IsImported { get; init; }
    public string? DeletionBlockReason { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? SourceModifiedUtc { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ProcessingEstimate? Progress { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int SegmentCount { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<Guid>? SegmentRecordingIds { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanRetryFailed { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanRetranscribe { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? CombinedRecordingId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public CaptureChannelLayout ChannelLayout { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool MicrophoneSelfOnlyRequested { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanConfigureMicrophoneFilter { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool? SavedMicrophoneRequest { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool PreparationStarted { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasMicrophoneTrack { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanRecheckStereoEcho { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanToggleMicrophoneFilter { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanRetranscribeByChannel { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? RetranscriptionBlockReason { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UsesSeparateChannels { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset? AudioRetiredAtUtc { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SpeechProcessingNote { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ProcessingReviewKey { get; init; }
}
public sealed record ChunkSummary(Guid Id, int Index, ChunkState State, long StartMs, long DurationMs, string WavPath, string? Error, int AttemptCount)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public AudioChannel Channel { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UncertainResultKept { get; init; }
}
public sealed record TranscriptDocument(RecordingSummary Recording, IReadOnlyList<ChunkSummary> Chunks, IReadOnlyList<Utterance> Utterances, IReadOnlyDictionary<Guid, string> PersonNames, IReadOnlyList<Attempt>? Attempts = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasMeetingPageAttribution { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal SpeakerReviewSummary? SpeakerReview { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<Guid, MicrophoneReviewState> MicrophoneReview { get; init; } = new Dictionary<Guid, MicrophoneReviewState>();

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<TranscriptSpeaker> Speakers { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<AudioSkipRange> AudioSkips { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<Utterance> AllUtterances { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<AudioNonSpeechRange> NonSpeechRanges { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SpeechProcessingNote { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool MicrophoneFilterApplied { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? MicrophoneFilterSafetyReason { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? MeetingStartUtc { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MeetingTimeZoneId { get; init; }
}
public enum MicrophoneReviewState { None, Unconfirmed, Hidden }
public enum AudioImportMatchKind { Identical, SuspectedOverlap }
public sealed record AudioImportMatch(string FilePath, Guid ExistingRecordingId, string ExistingName,
    AudioImportMatchKind Kind, TimeSpan? SharedAudio = null);

public enum ScanPhase { Discovering, Processing }
public readonly record struct ScanProgress(ScanPhase Phase, int Found, int Processed);

public sealed record ScanResult(int Found, int Ready, int Waiting, int Duplicates, IReadOnlyList<string> Errors)
{
    public IReadOnlyList<string> Files { get; init; } = [];
    public IReadOnlyList<AudioImportMatch> ImportMatches { get; init; } = [];
    public int ImportComparisonUnavailable { get; init; }
}
public sealed record ExportResult(string Path, int WrittenUtterances, IReadOnlyList<string> Warnings);
public sealed class AgentStateChangedEventArgs(Guid? recordingId = null, string? message = null) : EventArgs
{
    public Guid? RecordingId { get; } = recordingId;
    public string? Message { get; } = message;
}
