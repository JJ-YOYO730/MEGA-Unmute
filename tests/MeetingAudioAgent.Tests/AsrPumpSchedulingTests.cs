using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Tests;

public sealed class AsrPumpSchedulingTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly Recording Uncertain = new(Guid.NewGuid(), "meeting.wav", null, null, "test", RecordingState.Uncertain);
    private static readonly Chunk Pending = new(Guid.NewGuid(), Uncertain.Id, 0, "test", "chunk.wav", 0, 16000, 16000, "hash");

    [Fact]
    public void Uncertain_recording_without_manual_retry_has_no_runnable_request()
    {
        Assert.Null(AgentEngine.GetAsrRequestDelay(Uncertain, Pending, Now));
        Assert.Equal(TimeSpan.Zero, AgentEngine.GetAsrRequestDelay(Uncertain, Pending with { ManualRetryRequested = true }, Now));
        Assert.Null(AgentEngine.GetAsrRequestDelay(Uncertain, Pending with { State = ChunkState.Uncertain, ManualRetryRequested = true }, Now));
    }

    [Fact]
    public void Pending_backoff_becomes_runnable_at_its_due_time()
    {
        var recording = Uncertain with { State = RecordingState.Transcribing };
        var chunk = Pending with { NextAttemptAtUtc = Now.AddMilliseconds(400) };
        Assert.Equal(TimeSpan.FromMilliseconds(400), AgentEngine.GetAsrRequestDelay(recording, chunk, Now));
        Assert.Equal(TimeSpan.Zero, AgentEngine.GetAsrRequestDelay(recording, chunk, Now.AddMilliseconds(400)));
    }
}
