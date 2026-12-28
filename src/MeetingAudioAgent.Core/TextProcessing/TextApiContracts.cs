using System.Text.Json.Serialization;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Core.TextProcessing;

public sealed record TextApiConfiguration(string BaseUrl, string Model, int TimeoutSeconds = 180,
    int RateLimitRetries = 2, int InputCharacterLimit = 24000, int OutputTokenLimit = 6000,
    bool UseMaxCompletionTokens = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasoningEffort = null)
{
    // The durable owner is MinutesJob. Keep the runtime guard out of settings and model payloads.
    [JsonIgnore]
    internal Guid? CredentialBinding { get; init; }

    // Old jobs and unchanged settings must retain their exact serialized fingerprint.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EnableLongMeetingSplit { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MinutesGlossary { get; init; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? MinutesGlossaryError { get; init; }

    public static TextApiConfiguration From(AppSettings settings)
    {
        var reasoning = settings.TextReasoningEffort?.Trim();
        return new(settings.TextApiBaseUrl, settings.TextApiModel, settings.TextRequestTimeoutSeconds,
            settings.TextMaxRateLimitRetries, settings.TextInputCharacterLimit, settings.TextOutputTokenLimit,
            settings.TextUseMaxCompletionTokens, string.IsNullOrEmpty(reasoning) ? null : reasoning)
        {
            EnableLongMeetingSplit = settings.EnableLongMeetingSplit,
            MinutesGlossary = settings.MinutesGlossary
        };
    }
}

public sealed record TextConnectionResult(bool Success, string Message);

public enum TextUsagePurpose { Other, MeetingExtract, MeetingMerge, MeetingBody, DayDigest, ConnectionTest, MeetingWhole, MeetingQuestion }
public sealed record TextUsageContext(Guid JobId, string Target, string? StepKey = null)
{
    internal Func<CancellationToken, Task>? BeforeSend { get; init; }
}

public interface ITextCompletionClient
{
    Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
        CancellationToken ct = default);
    Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
        TextUsagePurpose purpose, CancellationToken ct = default) => CompleteAsync(configuration, systemPrompt, userPrompt, ct);
    Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
        TextUsagePurpose purpose, TextUsageContext? context, CancellationToken ct) =>
        CompleteAsync(configuration, systemPrompt, userPrompt, purpose, ct);
    Task<TextConnectionResult> TestConnectionAsync(TextApiConfiguration configuration,
        string? unsavedApiKey = null, CancellationToken ct = default);
}
