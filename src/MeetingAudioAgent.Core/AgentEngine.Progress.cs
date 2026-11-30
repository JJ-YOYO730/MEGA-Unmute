using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    private ProcessingEstimate? GetAudioProgress(Recording recording, IReadOnlyList<Chunk> chunks, int completed)
    {
        if (recording.State == RecordingState.Preprocessing)
        {
            var preparationSeconds = Math.Clamp(recording.DurationMs.GetValueOrDefault() / 60_000d, 4, 25);
            return new("准备音频", 1, 6, recording.PreparationStartedAtUtc, preparationSeconds);
        }
        if (!CanProcess(recording) || chunks.Count == 0)
            return null;

        var uncertain = recording.State == RecordingState.Uncertain;
        var working = chunks.Where(c => c.State is ChunkState.Requesting or ChunkState.ResponseSaved).ToArray();
        if (uncertain && working.Length == 0 && !chunks.Any(chunk => chunk.State == ChunkState.Pending && chunk.ManualRetryRequested))
            return null;
        if (paused && working.Length == 0) return null;
        const double receivedPortionOfChunk = 0.88;
        const double audioStart = 6;
        var scale = 91d / chunks.Count;
        var received = working.Count(chunk => chunk.State == ChunkState.ResponseSaved);
        var completedPercent = audioStart + (completed + received * receivedPortionOfChunk) * scale;
        if (working.Length == 0)
        {
            var waitingForRetry = chunks.Any(chunk => chunk.State == ChunkState.Pending && chunk.NextAttemptAtUtc > DateTimeOffset.UtcNow
                && (!uncertain || chunk.ManualRetryRequested));
            var stage = waitingForRetry ? "等待自动重试" : uncertain ? "已确认重试，等待发送" : "等待转写";
            return new(stage, completedPercent, completedPercent);
        }

        var started = working.Select(chunk =>
        {
            var attempt = store.GetAttempts(chunk.Id).LastOrDefault();
            return chunk.State == ChunkState.ResponseSaved ? attempt?.EndedAt : attempt?.StartedAt;
        }).Max();
        var matching = received == working.Length;
        var expectedSeconds = matching ? 4 : Math.Clamp(10 + working.Max(c => c.DurationMs) / 14_000d, 12, 40);
        return new(matching ? "匹配人物" : uncertain ? "处理仍在进行的分片" : "转写录音", completedPercent,
            audioStart + (completed + working.Length) * scale, started, expectedSeconds);
    }
}
