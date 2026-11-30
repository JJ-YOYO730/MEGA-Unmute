using System.Text;
using MeetingAudioAgent.Core.Calendar;

namespace MeetingAudioAgent.Tests;

public sealed class CalendarStoreTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "unmute-calendar-test-" + Guid.NewGuid().ToString("N"));
    private static readonly CalendarAccount Feishu = new(CalendarProvider.Feishu, "https://feishu.example/cal/", "user", "fixture-secret", true);
    private static readonly CalendarAccount DingTalk = new(CalendarProvider.DingTalk, "https://ding.example/cal/", "user", "fixture-secret", true);

    [Fact]
    public void FreshProfileHasNoCalendarDataOrDirectory()
    {
        var store = new CalendarStore(root);
        Assert.False(store.ReadConfiguration().IsActive);
        Assert.Empty(store.ReadSnapshot().Events);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void CredentialsAreEncryptedAndCannotBeReusedForADifferentCollection()
    {
        var store = new CalendarStore(root);
        using var lease = store.TryAcquire();
        Assert.NotNull(lease);
        var saved = store.SaveConfiguration(new(true, Accounts: [Feishu, DingTalk]));
        Assert.False(saved.Accounts![0].WriteBusy);
        Assert.True(saved.Accounts[1].WriteBusy);
        Assert.DoesNotContain("fixture-secret", Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(store.DirectoryPath, "settings.dpapi"))));
        var withSavedPassword = store.SaveConfiguration(new(true, Accounts: [Feishu with { Password = "" }, DingTalk]));
        Assert.Equal(Feishu.Password, withSavedPassword.Accounts![0].Password);
        Assert.Throws<InvalidOperationException>(() => store.SaveConfiguration(new(true, Accounts:
            [Feishu with { CalendarUrl = "https://feishu.example/another/", Password = "" }])));
        Assert.Equal(2, store.ReadConfiguration().Accounts!.Length);
    }

    [Fact]
    public void SwitchedAccountDropsItsCachedEventsAndCopyMappingsOnly()
    {
        var store = new CalendarStore(root);
        using var lease = store.TryAcquire();
        Assert.NotNull(lease);
        store.SaveConfiguration(new(true, Accounts: [Feishu, DingTalk]));
        var start = new DateTimeOffset(2026, 11, 25, 14, 0, 0, TimeSpan.FromHours(8));
        var end = start.AddMinutes(30);
        store.SaveSnapshot(new(
            [new(Feishu.Provider, "f", "Feishu meeting", start, end), new(DingTalk.Provider, "d", "DingTalk meeting", start, end)],
            [new(Feishu.Provider, start), new(DingTalk.Provider, start)],
            [new(Feishu.Provider, "f", DingTalk.Provider, "copy", "https://ding.example/cal/copy.ics", start, end, false, "Busy")]));
        store.SaveConfiguration(new(true, Accounts: [Feishu with { UserName = "another-user" }, DingTalk]));
        var snapshot = store.ReadSnapshot();
        Assert.Equal(DingTalk.Provider, Assert.Single(snapshot.Events).Provider);
        Assert.Equal(DingTalk.Provider, Assert.Single(snapshot.Providers).Provider);
        Assert.Empty(snapshot.Copies);
    }

    [Fact]
    public void TwoProcessesCannotAcquireTheSameSynchronizationLease()
    {
        var store = new CalendarStore(root);
        using (var lease = store.TryAcquire())
        {
            Assert.NotNull(lease);
            Assert.Null(new CalendarStore(root).TryAcquire());
        }
        using var next = store.TryAcquire();
        Assert.NotNull(next);
    }

    [Fact]
    public void CorruptSnapshotCanBeRebuiltWithoutDisablingTheAccount()
    {
        var store = new CalendarStore(root);
        using var lease = store.TryAcquire();
        store.SaveConfiguration(new(true, Accounts: [Feishu]));
        File.WriteAllBytes(store.SnapshotPath, [0, 1, 2]);
        Assert.Empty(store.ReadSnapshot().Copies);
        var start = new DateTimeOffset(2026, 11, 25, 14, 0, 0, TimeSpan.FromHours(8));
        store.SaveSnapshot(new([new(Feishu.Provider, "f", "Recovered", start, start.AddHours(1))], [], []));
        Assert.True(store.ReadConfiguration().IsActive);
        Assert.Equal("Recovered", Assert.Single(store.ReadSnapshot().Events).Title);
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
