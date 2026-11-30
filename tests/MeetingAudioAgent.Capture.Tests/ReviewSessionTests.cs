using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MeetingAudioAgent.App;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Calendar;
using MeetingAudioAgent.Core.Settings;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class ReviewSessionTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "unmute-review-session-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void CopiesAndHashesOneForwardReadEvenAcrossBufferBoundaries()
    {
        var bytes = Enumerable.Range(0, 150_000).Select(index => (byte)(index % 233)).ToArray();
        using var input = new ForwardOnlySource(bytes);
        using var copied = new MemoryStream();

        var hash = ReviewSession.CopyAndHash(input, copied);

        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), hash);
        Assert.Equal(bytes, copied.ToArray());
        Assert.Equal(bytes.Length, input.BytesRead);
        Assert.Equal(1, input.EndReads);
    }

    [Fact]
    public async Task PreviewCopiesOnlyAllowlistedCalendarFilesAndReadsAgendaWithoutSyncOrSave()
    {
        var source = CreateSource();
        var store = new CalendarStore(source.DataRoot);
        using var lease = store.TryAcquire();
        Assert.NotNull(lease);
        var account = new CalendarAccount(CalendarProvider.Feishu, "https://example.invalid/cal/", "fixture", "fixture-secret");
        var configuration = store.SaveConfiguration(new(true, Accounts: [account]));
        var start = new DateTimeOffset(2026, 11, 26, 8, 0, 0, TimeSpan.Zero);
        var cachedEvent = new CalendarEvent(account.Provider, "cache", "Cached meeting", start, start.AddHours(1));
        store.SaveSnapshot(new([cachedEvent], [], []), configuration);
        File.WriteAllBytes(source.CredentialPath, [1, 2, 3]);
        File.WriteAllBytes(source.TextCredentialPath, [4, 5, 6]);
        File.WriteAllText(Path.Combine(store.DirectoryPath, "unlisted.txt"), "excluded");

        var preview = ReviewSession.Capture(source, Path.Combine(root, "preview"));
        var copiedStore = new CalendarStore(preview.DataRoot);
        Assert.Equal(new[] { "settings.dpapi", "snapshot.dpapi" }, Directory.EnumerateFiles(copiedStore.DirectoryPath)
            .Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
        Assert.False(File.Exists(preview.CredentialPath));
        Assert.False(File.Exists(preview.TextCredentialPath));
        Assert.Equal(File.ReadAllBytes(source.DatabasePath), File.ReadAllBytes(preview.DatabasePath));
        Assert.Equal(File.ReadAllBytes(store.SnapshotPath), File.ReadAllBytes(copiedStore.SnapshotPath));

        using var calendar = new CalendarIntegration(preview.DataRoot, offline: true, useScheduler: false, reviewOnly: true);
        calendar.StartInteractive();
        Assert.True(calendar.IsOverviewEnabled);
        Assert.Equal(cachedEvent, Assert.Single(calendar.LoadSnapshot().Events));
        var agenda = CalendarOverview.Read(calendar, DateOnly.FromDateTime(start.UtcDateTime), TimeZoneInfo.Utc, start);
        Assert.NotNull(agenda);
        Assert.Equal(cachedEvent.Title, Assert.Single(agenda.Rows).Title);
        Assert.Contains("离线预览", (await Assert.ThrowsAsync<InvalidOperationException>(() => calendar.SyncNowAsync())).Message);
        Assert.Contains("离线预览", (await Assert.ThrowsAsync<InvalidOperationException>(() => calendar.SaveConfigurationAsync(new()))).Message);
        Assert.False(File.Exists(Path.Combine(copiedStore.DirectoryPath, "sync.lock")));
        Assert.Equal(File.ReadAllBytes(store.SnapshotPath), File.ReadAllBytes(copiedStore.SnapshotPath));
    }

    [Fact]
    public void RemovesPartiallyCopiedPreviewWhenSettingsCannotBeRead()
    {
        var source = CreateSource();
        File.WriteAllText(source.SettingsPath, "{ invalid settings");
        var initialDatabase = File.ReadAllBytes(source.DatabasePath);
        var previewRoot = Path.Combine(root, "preview");

        Assert.ThrowsAny<JsonException>(() => ReviewSession.Capture(source, previewRoot));

        Assert.Empty(Directory.EnumerateFileSystemEntries(previewRoot));
        Assert.Equal(initialDatabase, File.ReadAllBytes(source.DatabasePath));
        Assert.Equal("{ invalid settings", File.ReadAllText(source.SettingsPath));
    }

    [Theory]
    [InlineData("calendar")]
    [InlineData("calendar/settings.dpapi")]
    [InlineData("calendar/snapshot.dpapi")]
    public async Task RejectsReparsePointsInCalendarAllowlist(string relativePath)
    {
        var source = CreateSource();
        var linked = Path.Combine(source.DataRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var target = Path.Combine(root, "unrelated");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(Path.GetDirectoryName(linked)!);
        var untouched = Path.Combine(target, "settings.dpapi");
        File.WriteAllText(untouched, "unrelated fixture content");
        var previewRoot = Path.Combine(root, "preview");
        var processInfo = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/j", linked, target }) processInfo.ArgumentList.Add(argument);
        using var process = Process.Start(processInfo)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(process.ExitCode == 0, (await output) + (await errors));

        try
        {
            Assert.True((File.GetAttributes(linked) & FileAttributes.ReparsePoint) != 0);
            var error = Assert.Throws<IOException>(() => ReviewSession.Capture(source, previewRoot));
            Assert.Contains("不能使用链接", error.Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(previewRoot));
            Assert.Equal("unrelated fixture content", File.ReadAllText(untouched));
        }
        finally { Directory.Delete(linked); }
    }

    private AppPaths CreateSource()
    {
        var source = new AppPaths(Path.Combine(root, "source"));
        Directory.CreateDirectory(source.DataRoot);
        File.WriteAllBytes(source.DatabasePath, [7, 8, 9]);
        return source;
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class ForwardOnlySource(byte[] bytes) : MemoryStream(bytes)
    {
        internal int BytesRead { get; private set; }
        internal int EndReads { get; private set; }
        public override bool CanSeek => false;
        public override long Position { get => base.Position; set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();

        public override int Read(Span<byte> buffer)
        {
            var count = base.Read(buffer);
            BytesRead += count;
            if (count == 0) EndReads++;
            return count;
        }
    }
}
