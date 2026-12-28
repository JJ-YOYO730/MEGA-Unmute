using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Capture;

public sealed record RecordingCaptureOptions
{
    private static readonly string[] DefaultProcesses =
        ["wwmapp", "wemeetapp", "Zoom", "ms-teams", "ms-teams_modulehost", "Teams", "Feishu", "DingTalk", "Webex"];

    public string ArchiveRoot { get; init; } = MeetingAudioAgent.Core.Export.UnifiedArchiveLayout.DefaultRootPath;
    public bool AutoRecordMeetings { get; init; }
    public string MicrophoneDeviceId { get; init; } = "";
    public bool RememberMicrophoneDevice { get; init; } = true;
    public bool FollowMeetingMicrophoneMute { get; init; } = true;
    public bool MeetingPageSpeakerLabelsEnabled { get; init; }
    public bool LearnVoiceFromMeetingPage { get; init; }
    public bool WriteMeetingPageVoices { get; init; }
    public string[] AllowedProcesses { get; init; } = [.. DefaultProcesses];
    public int EndDebounceSeconds { get; init; } = 5;
    public bool LegacySettingsMigrated { get; init; }

    internal RecordingCaptureOptions Normalize() => this with
    {
        ArchiveRoot = ArchiveRoot?.Trim() ?? "",
        MicrophoneDeviceId = MicrophoneDeviceId?.Trim() ?? "",
        AllowedProcesses = (AllowedProcesses ?? DefaultProcesses)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray(),
        EndDebounceSeconds = Math.Clamp(EndDebounceSeconds, 1, 120)
    };
}

public sealed record CapturedRecording(
    Guid Id, string FilePath, string ArchiveRoot, string Title, string? MeetingProcess,
    DateTimeOffset StartedAt, DateTimeOffset EndedAt, TimeSpan Duration, bool Interrupted)
{
    public IReadOnlyList<DingTalkSpeakerSample>? DingTalkSpeakerSamples { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    internal PageSamplingIssue SpeakerPageIssue { get; init; }
    internal CaptureScreening? Screening { get; init; }

    internal CapturedAudio ToCapturedAudio() =>
        new(Id, FilePath, ArchiveRoot, Title, StartedAt, EndedAt, Duration, Interrupted)
        {
            DingTalkSpeakerSamples = DingTalkSpeakerSamples,
            SpeakerPageIssue = SpeakerPageIssue,
            Screening = Screening
        };
}

public sealed record CaptureMicrophone(string Id, string Name);

public sealed record CaptureEvent(TimeSpan At, string Description);

public sealed record CaptureReport(
    Guid Id, string Title, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, TimeSpan Duration,
    bool Automatic, string? Microphone, string? ComputerOutput, string? MicrophoneMuteReason,
    string MeetingMuteStatus, long MicrophoneFrames, long ComputerFrames,
    long MicrophoneSilentFrames, long ComputerSilentFrames, long FramesWritten,
    IReadOnlyList<CaptureEvent> Events)
{
    // Live only. Device changes and abnormal intervals persist in Events in the v2 receipt.
    internal string? HealthWarning { get; init; }
}

public sealed record CapturePending(
    Guid Id, string Title, DateTimeOffset StartedAt, string LocalPath, string? Message,
    bool ReadyToRegister, bool CanRecover);

internal enum RecordingLevel { Low, Medium, High }

public sealed record CaptureStatus
{
    internal RecordingLevel Level { get; init; }
    /// <summary>Current capture warning, cleared on recovery, intentional mute or stop.</summary>
    public string? HealthWarning { get; init; }
    public bool IsInitialized { get; init; }
    public bool IsMonitoring { get; init; }
    public bool IsStarting { get; init; }
    public bool IsRecording { get; init; }
    public bool HasMeetingAudio { get; init; }
    public bool IsSaving { get; init; }
    public bool IsRegistering { get; init; }
    public bool BlockedByLegacyRecorder { get; init; }
    public bool CanStart { get; init; }
    public bool ManualMicrophoneMute { get; init; }
    public bool AutoRecordSuppressed { get; init; }
    public string Message { get; init; } = "正在准备录音功能。";
    public string? Issue { get; init; }
    // Recovery details belong to the recording control panel rather than ambient status indicators.
    internal bool IsRecoveryIssue { get; init; }
    public string? Title { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public bool Automatic { get; init; }
    public CaptureReport? Report { get; init; }
    public string? LastSavedPath { get; init; }
    public IReadOnlyList<CapturePending> Pending { get; init; } = [];
}
