using System.Text.Json;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Domain;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class RecordingLibraryRefreshTests
{
    private static readonly DateOnly Today = new(2026, 12, 27);
    private static RecordingRow Sample(int index) => new(new RecordingSummary(Guid.NewGuid(), $"模拟会议 {index}",
        RecordingState.Completed, null, null, 12_000, 1, 1, null)) { LocalRecordingTime = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero) };

    [Fact]
    public void LargeLibrarySendsOnlyChangedRowsAndSkipsEqualRefreshes()
    {
        var cache = new RecordingsWebPage.RowUpdates();
        var rows = Enumerable.Range(0, 1200).Select(Sample).ToArray();
        var header = new { collection = "library", queue = new { text = "转写中" } };
        var first = cache.Build(header, RecordingVisibility.Library, Today, rows)!;
        Assert.Equal(rows.Length, first.Rows.Count);
        Assert.Null(first.From);
        Assert.Null(first.Order);
        Assert.Null(cache.Build(header, RecordingVisibility.Library, Today, rows));
        rows[0] = rows[0] with { Model = rows[0].Model with { } };
        Assert.Null(cache.Build(new { collection = "library", queue = new { text = "转写中" } }, RecordingVisibility.Library, Today, rows));

        rows[45] = rows[45] with { Model = rows[45].Model with { State = RecordingState.Transcribing, TotalChunks = 4 } };
        var delta = cache.Build(header, RecordingVisibility.Library, Today, rows)!;
        Assert.Single(delta.Rows);
        Assert.Equal(first.Revision, delta.From);
        Assert.Null(delta.Order);
        var payload = JsonSerializer.SerializeToElement(delta, WebSurface.Json);
        Assert.Equal(rows[45].Id, payload.GetProperty("rows")[0].GetProperty("id").GetGuid());
        Assert.Equal(0.25, payload.GetProperty("rows")[0].GetProperty("percent").GetDouble());
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(delta, WebSurface.Json).Length * 500
            < JsonSerializer.SerializeToUtf8Bytes(first, WebSurface.Json).Length);

        var status = cache.Build(new { collection = "library", queue = new { text = "已暂停" } }, RecordingVisibility.Library, Today, rows)!;
        Assert.Equal(delta.Revision, status.From);
        Assert.Empty(status.Rows);
        Assert.Null(status.Order);
    }

    [Fact]
    public void DeletionReorderReinsertAndCollectionSwitchSendUnambiguousState()
    {
        var cache = new RecordingsWebPage.RowUpdates();
        var a = Sample(1); var b = Sample(2); var c = Sample(3);
        var first = cache.Build("library", RecordingVisibility.Library, Today, [a, b, c])!;
        var removed = cache.Build("library", RecordingVisibility.Library, Today, [c, a])!;
        Assert.Equal(first.Revision, removed.From);
        Assert.Empty(removed.Rows);
        Assert.Equal([c.Id, a.Id], removed.Order!);
        var restored = cache.Build("library", RecordingVisibility.Library, Today, [a, b, c])!;
        Assert.Single(restored.Rows);
        Assert.Equal([a.Id, b.Id, c.Id], restored.Order!);
        var filtered = cache.Build("filtered", RecordingVisibility.Filtered, Today, [a])!;
        Assert.Null(filtered.From);
        Assert.False(JsonSerializer.SerializeToElement(Assert.Single(filtered.Rows), WebSurface.Json).GetProperty("canPlay").GetBoolean());
        var empty = cache.Build("filtered", RecordingVisibility.Filtered, Today, [])!;
        Assert.Empty(empty.Order!);
        Assert.Empty(empty.Rows);
        cache.Reset();
        var reopened = cache.Build("filtered", RecordingVisibility.Filtered, Today, [])!;
        Assert.Null(reopened.From);
        Assert.True(reopened.Revision > empty.Revision);
    }

    [Fact]
    public void CachedReadyRowTracksSnapshotAvailability()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".test");
        var cache = new RecordingsWebPage.RowUpdates();
        var template = Sample(2);
        var row = template with { Model = template.Model with
        {
            State = RecordingState.Ready, SnapshotPath = path, CompletedChunks = 0, TotalChunks = 0
        } };
        bool CanPlay() => JsonSerializer.SerializeToElement(Assert.Single(
            cache.Build("library", RecordingVisibility.Library, Today, [row])!.Rows), WebSurface.Json)
            .GetProperty("canPlay").GetBoolean();
        Assert.False(CanPlay());
        try
        {
            File.WriteAllBytes(path, []);
            Assert.True(CanPlay());
        }
        finally { File.Delete(path); }
        Assert.False(CanPlay());
    }

    [Fact]
    public void CachedLabelsRefreshAtMidnightAndNewWeek()
    {
        var cache = new RecordingsWebPage.RowUpdates();
        var row = Sample(5);
        cache.Build("library", RecordingVisibility.Library, Today, [row]);
        var update = cache.Build("library", RecordingVisibility.Library, Today.AddDays(1), [row])!;
        var payload = JsonSerializer.SerializeToElement(Assert.Single(update.Rows), WebSurface.Json);
        Assert.Equal("昨天", payload.GetProperty("dayLabel").GetString());
        Assert.Equal("上周", payload.GetProperty("week").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentCallersShareNextSnapshotWithoutDroppingLateChanges(bool failFirst)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        var queue = new RecordingRefreshQueue(async () =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                started.SetResult();
                await resume.Task;
                if (failFirst) throw new IOException("模拟加载中断");
            }
        });
        var first = queue.RequestAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pending = Enumerable.Range(0, 100).Select(_ => queue.RequestAsync()).ToList();
        Assert.All(pending, task => Assert.Same(pending[0], task));
        Assert.NotSame(first, pending[0]);
        Assert.Equal(1, reads);
        resume.SetResult();
        if (failFirst) await Assert.ThrowsAsync<IOException>(() => first);
        else await first;
        await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, reads);
        await queue.RequestAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, reads);
    }
}
