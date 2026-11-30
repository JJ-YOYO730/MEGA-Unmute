using MeetingAudioAgent.App;
using Xunit;
namespace MeetingAudioAgent.Capture.Tests;
public sealed class SessionEndingTests
{
    [Fact] public void PreparesAndWaitsForSave()
    {
        var calls = new List<string>();
        MeetingAudioAgent.App.App.PrepareSessionExit(() => calls.Add("prepare"), async () => { await Task.Delay(10); calls.Add("saved"); }, TimeSpan.FromSeconds(1));
        Assert.Equal(new[] { "prepare", "saved" }, calls);
    }
    [Fact] public void PrepareFailureStillAttemptsSave()
    {
        var stopped = false;
        MeetingAudioAgent.App.App.PrepareSessionExit(() => throw new IOException(), () => { stopped = true; return Task.CompletedTask; }, TimeSpan.FromSeconds(1));
        Assert.True(stopped);
    }
    [Fact] public void SaveFailureAndTimeoutDoNotCancelSession()
    {
        MeetingAudioAgent.App.App.PrepareSessionExit(() => {}, () => Task.FromException(new IOException()), TimeSpan.Zero);
        MeetingAudioAgent.App.App.PrepareSessionExit(() => {}, () => new TaskCompletionSource().Task, TimeSpan.Zero);
    }
}
