using MeetingAudioAgent.Core.Domain;
namespace MeetingAudioAgent.Core.Asr;

public sealed record AsrRequest(Chunk Chunk, ProcessingConfig? Configuration = null);
public sealed record AsrResponse(int StatusCode, string RawJson, string? RequestId = null, string? UsageJson = null, TimeSpan? RetryAfter = null, bool WasRedacted = false);
public interface IAsrClient { Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default); }
