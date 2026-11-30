using MeetingAudioAgent.App;
using MeetingAudioAgent.Core.Calendar;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class CalendarIntegrationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "unmute-calendar-integration-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ManualCallsShareOnePendingSyncAndPreserveCacheWhileLeaseIsHeld()
    {
        var store = new CalendarStore(root);
        using var externalLease = store.TryAcquire();
        Assert.NotNull(externalLease);
        var account = new CalendarAccount(CalendarProvider.Feishu, "https://example.invalid/cal/", "fixture", "fixture-secret");
        var configuration = store.SaveConfiguration(new(true, Accounts: [account]));
        var start = new DateTimeOffset(2026, 11, 26, 15, 0, 0, TimeSpan.FromHours(8));
        var cachedEvent = new CalendarEvent(account.Provider, "fixture", "Cached meeting", start, start.AddHours(1));
        store.SaveSnapshot(new([cachedEvent], [], []), configuration);

        using var integration = new CalendarIntegration(root, offline: false, useScheduler: false);
        var first = integration.SyncNowAsync();
        Assert.Same(first, integration.SyncNowAsync());

        Assert.Equal(0, await CalendarIntegration.RunScheduledAsync(root));
        Assert.False(first.IsCompleted);
        var result = await first.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.True(result.AlreadyRunning);
        Assert.Null(result.Snapshot);
        Assert.Equal(cachedEvent, Assert.Single(integration.LoadSnapshot().Events));
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
