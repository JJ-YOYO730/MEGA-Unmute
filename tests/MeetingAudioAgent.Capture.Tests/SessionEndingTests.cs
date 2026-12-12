using MeetingAudioAgent.App;
using Xunit;
namespace MeetingAudioAgent.Capture.Tests;
public sealed class SessionEndingTests
{
    [Fact] public void PreparesAndWaitsForSave()
    {
        // Drive the save explicitly. A delayed continuation on the test worker pool can be
        // starved by other tests while the synchronous shutdown callback is waiting for it.
        using var saving = new ManualResetEventSlim();
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var shutdown = new Thread(() =>
        {
            MeetingAudioAgent.App.App.PrepareSessionExit(() => calls.Add("prepare"), () =>
            {
                calls.Add("saving");
                saving.Set();
                return saved.Task;
            }, TimeSpan.FromSeconds(10));
            calls.Add(saved.Task.IsCompletedSuccessfully ? "saved" : "returned early");
        }) { IsBackground = true };
        shutdown.Start();
        try
        {
            Assert.True(saving.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(shutdown.Join(TimeSpan.FromMilliseconds(50)));
        }
        finally
        {
            saved.TrySetResult();
        }
        Assert.True(shutdown.Join(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { "prepare", "saving", "saved" }, calls);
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
