namespace MeetingAudioAgent.Core.Contracts;

public sealed record TimeRange(long? StartMs, long? EndMs, bool IsOverlapping = false);
public sealed record VoiceStatus(bool Available, string Message, string? ModelVersion);
public sealed record PersonProfile(Guid Id, string Name, int SampleCount, string? ModelVersion)
{
    public string? AliasText { get; init; }
    public bool PageLearningPaused { get; init; }
}
public sealed record VoiceSampleInfo(Guid Id, Guid PersonId, Guid RecordingId, string AudioPath, IReadOnlyList<TimeRange> Ranges, string ModelVersion, string PreprocessingVersion, DateTimeOffset CreatedAt)
{
    public const string AssignmentUndoneReason = "本次人工归属已撤销";
    public const string SourceCorrectionReason = "来源归属已人工修正";
    public const string SourceCorrectionPending = "正在按人工纠正范围重建：";
    public const string MeetingCandidateReason = "候选样本，等待另一场会议验证";
    public bool IsMeetingCandidate => FromAutomaticMeetingPage && IsPaused && ReviewReason == MeetingCandidateReason;
    public MeetingLearningProof? LearningProof { get; init; }
    public const string MeetingPageRevokedReason = "本场会议页面标注已撤销";
    public bool PausedForSourceCorrection => IsPaused && (ReviewReason is SourceCorrectionReason or AssignmentUndoneReason ||
        ReviewReason.StartsWith(SourceCorrectionPending, StringComparison.Ordinal) ||
        FromAutomaticMeetingPage && ReviewReason == MeetingPageRevokedReason);
    public IReadOnlyList<VoiceSampleComponent> Components { get; init; } = [];
    public bool IsPaused { get; init; }
    public string ReviewHistory { get; init; } = string.Empty;
    public string ReviewReason { get; init; } = string.Empty;
    public Guid? ChunkId { get; init; }
    public bool FromAssignment { get; init; }
    public bool FromAutomaticMeetingPage { get; init; }
}
public sealed record VoiceMatchRequest(Guid RecordingId, Guid ChunkId, string WavPath, string SpeakerScopeKey, IReadOnlyList<TimeRange> Ranges)
{
    public long? OverlapDurationMs { get; init; }
    internal const int MaximumScoredVoiceMs = 60_000;
    internal const int MinimumClusteringMs = 1200;
    public bool ClusteringOnly { get; init; }
    public string? ExpectedSourceSha256 { get; init; }
    public Guid? MicrophoneSelfPersonId { get; init; }

    public static string EmbeddingInputVersion(string embeddingVersion, string sourceHash, IReadOnlyList<TimeRange> ranges)
    {
        var input = string.Join(',', ranges.Select(range =>
            FormattableString.Invariant($"{range.StartMs}:{range.EndMs}:{range.IsOverlapping}")));
        var signature = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input));
        return $"{embeddingVersion}/{sourceHash.ToUpperInvariant()}/{Convert.ToHexString(signature)}";
    }
}
public sealed record ReferenceSampleScore(Guid SampleId, float Score);
public sealed record VoiceDecisionEvidence(string ProfileRevision, string ModelVersion, string PreprocessingVersion,
    Guid BestPersonId, float BestScore, Guid? RunnerUpId, float? RunnerUpScore, float AutomaticThreshold,
    float RequiredMargin, ReferenceSampleScore? BestReference, float? ScoreWithoutBestReference);

public sealed record VoiceMatchResult(Guid? PersonId, float? BestScore, float? SecondScore, string Reason)
{
    public VoiceDecisionEvidence? Evidence { get; init; }
    public bool RetryableFailure { get; init; }
    public Guid? AdvisoryPersonId { get; init; }
    public float? MicrophoneSelfScore { get; init; }
}
public sealed record VoiceSampleComponent(Guid UtteranceId, Guid SourceRecordingId, string Channel,
    long ChunkOffsetMs, long OriginalStartMs, long OriginalEndMs, long StartMs, long EndMs, string ConfirmationBasis,
    bool FromOverlappingLine);
public sealed record VoiceRegistration(VoiceSampleInfo Sample, bool Added)
{
    public IReadOnlyList<Guid> ReusedSampleIds { get; init; } = [];
    // Source-local intervals already covered by active samples, including continued recordings.
    public IReadOnlyList<TimeRange> ReusedRanges { get; init; } = [];
    public string? Warning { get; init; }
}
public sealed record VoiceEnrollmentRequest(Guid PersonId, Guid RecordingId, Guid ChunkId, string WavPath, IReadOnlyList<TimeRange> Ranges, bool UserConfirmed)
{
    public bool FromAssignment { get; init; }
    public IReadOnlyList<VoiceSampleComponent> Components { get; init; } = [];
    public string? ExpectedSourceSha256 { get; init; }
    public Guid? ReplacingPausedSampleId { get; init; }
    // A reversible transcript review may reuse active samples, but must not convert
    // an automatic sample into a permanent human confirmation.
    public bool PreserveExistingSamples { get; init; }
}
public sealed record PersonAssignmentResult(int AssignedCount, int SampleCount, string? VoiceWarning)
{
    public int ReusedCount { get; init; }
    /// <summary>Requested utterances not represented by a newly active or reused sample.</summary>
    public int SkippedLearningCount { get; init; }
    /// <summary>Valid for the most recent transcript review on this running engine only.</summary>
    public Guid? UndoToken { get; init; }
}

public sealed record VoiceScopeEmbedding(string SpeakerScopeKey, Guid ChunkId, float[]? Embedding)
{
    public Guid? RecordingId { get; init; }
    public Guid? ConfirmedPersonId { get; init; }
    public bool CanCluster { get; init; } = true;
    public bool ClusteringOnly { get; init; }
    public bool IsConfirmedMeetingAnchor { get; init; }
    public Guid? MicrophoneSelfPersonId { get; init; }
}

public sealed record VoiceClusterMatch(string SpeakerScopeKey, string ClusterKey, VoiceMatchResult Match)
{
    public VoiceMatchResult? MicrophoneScopeMatch { get; init; }
}

public interface IMeetingVoiceService
{
    string EmbeddingVersion { get; }

    /// <summary>Computes local vectors while audio is available. An omitted scope can be retried.</summary>
    Task<IReadOnlyList<VoiceScopeEmbedding>> ExtractChunkEmbeddingsAsync(IReadOnlyList<VoiceMatchRequest> requests,
        CancellationToken ct = default);

    /// <summary>Groups and identifies speakers using stored vectors and local profiles, with no audio reads.</summary>
    Task<IReadOnlyList<VoiceClusterMatch>> MatchCachedMeetingAsync(IReadOnlyList<VoiceScopeEmbedding> scopes,
        CancellationToken ct = default);
}

public sealed record MeetingLearningRequest(string Name, VoiceEnrollmentRequest Primary, VoiceEnrollmentRequest? Witness,
    Guid? ExpectedPerson, DateTimeOffset Started, DateTimeOffset Ended, bool WriteEnabled)
{
    internal Func<bool>? StillEnabled { get; init; }
    internal Action? ReportConflict { get; init; }
}

public sealed record MeetingLearningProof(string Platform, DateTimeOffset Started, DateTimeOffset Ended,
    string[] SourceHashes, string[] ClipHashes, float PairScore, float? ReferenceScore, float? Margin,
    Guid[] ReferenceSamples, Guid[] ReferenceRecordings, VoiceSampleComponent Primary, VoiceSampleComponent Witness)
{
    public Guid? VerifiedBy { get; init; }
    public MeetingLearningProof? Verification { get; init; }
    public bool IsSupplement => ReferenceSamples.Length > 0;
}

public sealed record MeetingLearningEvent(DateTimeOffset Time, Guid RecordingId, string Name, string Platform,
    string Result, bool Preview, float? PairScore = null, float? ReferenceScore = null, float? Margin = null);

public interface IMeetingPageVoiceEnrollment
{
    Task<bool> EvaluateMeetingPageAsync(MeetingLearningRequest request, CancellationToken ct);
    Task<IReadOnlyList<MeetingLearningEvent>> LearningEventsAsync(CancellationToken ct = default);
    Task PauseLearningAsync(Guid personId, bool paused, CancellationToken ct = default);
    Task<int> RevokeMeetingPageSamplesAsync(Guid recordingId, CancellationToken ct);
    Task<int> PurgeMeetingPageSamplesAsync(Guid recordingId, CancellationToken ct) =>
        RevokeMeetingPageSamplesAsync(recordingId, ct);
    Task ResetMeetingPagePreviewAsync(string? name, CancellationToken ct = default) =>
        throw new NotSupportedException("此声纹服务不支持重置模拟。");
}

public interface IVoiceService
{
    bool IsCompatibleReference(VoiceSampleInfo sample) => false;
    Task<VoiceStatus> GetStatusAsync(CancellationToken ct = default);
    Task<VoiceMatchResult> MatchAsync(VoiceMatchRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct = default);
    Task<PersonProfile> CreatePersonAsync(string name, CancellationToken ct = default);
    Task RenamePersonAsync(Guid personId, string name, CancellationToken ct = default);
    Task SetPersonAliasesAsync(Guid personId, IReadOnlyList<string> aliases, CancellationToken ct = default) =>
        Task.FromException(new NotSupportedException("当前人物资料库不支持修改别名。"));
    Task<IReadOnlyList<VoiceSampleInfo>> GetSamplesAsync(Guid personId, CancellationToken ct = default);
    Task<VoiceSampleInfo> RegisterSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default);
    async Task<VoiceRegistration> RegisterConfirmedSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default) =>
        new(await RegisterSampleAsync(request, ct).ConfigureAwait(false), true);
    /// <summary>Returns true only when a past manual assignment yields a new local sample.</summary>
    Task<bool> BackfillConfirmedSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default) => Task.FromResult(false);
    Task ReviewSampleAsync(VoiceSampleInfo expected, Guid personId, bool paused, string reason, CancellationToken ct = default) =>
        Task.FromException(new NotSupportedException("当前声音库不支持样本复核。"));
    Task<long> PendingSampleReviewAsync(CancellationToken ct = default) => Task.FromResult(0L);
    Task<IReadOnlySet<Guid>> PendingSampleReviewPeopleAsync(long revision, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());
    Task CompleteSampleReviewAsync(long revision, CancellationToken ct = default) => Task.CompletedTask;
    Task RemoveSampleAsync(Guid sampleId, CancellationToken ct = default);
    Task MergePersonsAsync(Guid sourcePersonId, Guid targetPersonId, CancellationToken ct = default);
    Task DeletePersonAsync(Guid personId, CancellationToken ct = default);
    Task BackupAsync(string destinationPath, CancellationToken ct = default);
}
