using System.Text.Json.Serialization;
using MeetingAudioAgent.Core.Domain;
namespace MeetingAudioAgent.Core.Settings;

public sealed class AppSettings
{
    public const int AsrDefaultInFlightLimit = 16;
    public const int AsrMaximumRateLimitRetries = 3;
    private int asrInFlightLimit = AsrDefaultInFlightLimit;
    private int maxRateLimitRetries = AsrMaximumRateLimitRetries;
    internal event EventHandler? AsrInFlightLimitChanged;
    public const int MinTextConcurrency = 1;
    public const int MaxTextConcurrency = 16;
    public const int DefaultTextConcurrency = 8;
    private int textConcurrency = DefaultTextConcurrency;

    internal event EventHandler? TextConcurrencyChanged;

    public List<string> InputDirectories { get; set; } = [];
    public string OutputDirectory { get; set; } = Export.UnifiedArchiveLayout.DefaultRootPath;
    public bool ArchiveImportedAudio { get; set; }
    public bool Recursive { get; set; } = true;
    public Dictionary<string, bool> InputDirectoryRecursion { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsRecursiveInputDirectory(string directory)
    {
        if (!Recursive) return false;
        foreach (var choice in InputDirectoryRecursion)
            if (StringComparer.OrdinalIgnoreCase.Equals(choice.Key, directory)) return choice.Value;
        return !IsBroadInputDirectory(directory);
    }

    public static bool IsBroadInputDirectory(string directory)
    {
        var comparison = StringComparison.OrdinalIgnoreCase;
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        return path.Equals(Path.GetPathRoot(path), comparison)
            || path.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), comparison)
            || path.Equals(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), comparison);
    }

    public string[] AudioExtensions { get; set; } = [".mp3", ".wav", ".m4a", ".flac", ".aac", ".ogg"];
    public CompletionPolicy CompletionPolicy { get; set; } = CompletionPolicy.Stable;
    public int StableSeconds { get; set; } = 120;
    public const int MaxRecordingThresholdSeconds = 86400;
    private int recordingMinimumSeconds = 60;
    private int recordingSpeechMinimumSeconds = 10;
    public int RecordingMinimumSeconds
    {
        get => Volatile.Read(ref recordingMinimumSeconds);
        set => Volatile.Write(ref recordingMinimumSeconds, Math.Clamp(value, 0, MaxRecordingThresholdSeconds));
    }
    public int RecordingSpeechMinimumSeconds
    {
        get => Volatile.Read(ref recordingSpeechMinimumSeconds);
        set => Volatile.Write(ref recordingSpeechMinimumSeconds, Math.Clamp(value, 0, MaxRecordingThresholdSeconds));
    }
    public bool AutoProcessNewRecordings { get; set; }
    public bool KeepOnlySelfOnMicrophone { get; set; }
    /// <summary>Days to keep Unmute's own raw recordings after transcription and minutes finish; 0 keeps them forever.</summary>
    public int RawAudioRetentionDays { get; set; }
    public List<string> AsrHotwords { get; set; } = [];
    public string CompletionMarkerSuffix { get; set; } = ".ready";
    public string ApiBaseUrl { get; set; } = "";
    public string Workspace { get; set; } = "";
    public string Model { get; set; } = "qwen-audio-3.1-asr-flash";
    public int AsrInFlightLimit
    {
        get => Volatile.Read(ref asrInFlightLimit);
        set
        {
            var limited = Math.Clamp(value, 1, AsrDefaultInFlightLimit);
            if (Interlocked.Exchange(ref asrInFlightLimit, limited) != limited)
                AsrInFlightLimitChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    public int RequestTimeoutSeconds { get; set; } = 180;
    public int MaxRateLimitRetries
    {
        get => Volatile.Read(ref maxRateLimitRetries);
        set => Volatile.Write(ref maxRateLimitRetries, Math.Clamp(value, 0, AsrMaximumRateLimitRetries));
    }
    public int RetryBaseSeconds { get; set; } = 2;
    public int ScanIntervalSeconds { get; set; } = 30;
    public string? FfmpegPath { get; set; }
    public string? ModelPath { get; set; }
    public int OverlapBoundaryPaddingMs { get; set; } = 400;
    public float VoiceSimilarityThreshold { get; set; } = 0.65f;
    public float VoiceMarginThreshold { get; set; } = 0.1f;
    public string? VoiceModelPath { get => ModelPath; set => ModelPath = value; }
    public float VoiceMatchThreshold { get => VoiceSimilarityThreshold; set => VoiceSimilarityThreshold = value; }
    public float VoiceMatchMargin { get => VoiceMarginThreshold; set => VoiceMarginThreshold = value; }
    public string PreprocessingVersion { get; set; } = "pcm16-mono-16k-v1";
    public string TextApiBaseUrl { get; set; } = "";
    public string TextApiModel { get; set; } = "";
    // Only a user-confirmed model change modifies TextApiConfiguration and its request fingerprint.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TextBackupModel { get; set; }
    public string TextReasoningEffort { get; set; } = "";
    public bool AutoGenerateMinutes { get; set; }
    public string MeetingsTimeZoneId { get; set; } = "Asia/Shanghai";
    public int TextConcurrency
    {
        get => Volatile.Read(ref textConcurrency);
        set
        {
            var limited = Math.Clamp(value, MinTextConcurrency, MaxTextConcurrency);
            if (Interlocked.Exchange(ref textConcurrency, limited) != limited)
                TextConcurrencyChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    public int TextRequestTimeoutSeconds { get; set; } = 600;
    public int TextMaxRateLimitRetries { get; set; } = 2;
    public int TextInputCharacterLimit { get; set; } = 36000;
    public int TextOutputTokenLimit { get; set; } = 6000;
    public bool TextUseMaxCompletionTokens { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EnableLongMeetingSplit { get; set; }
    private string? minutesGlossary;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MinutesGlossary
    {
        get => minutesGlossary;
        set => minutesGlossary = string.IsNullOrWhiteSpace(value) ? null : value.Trim().ReplaceLineEndings("\n");
    }
}
