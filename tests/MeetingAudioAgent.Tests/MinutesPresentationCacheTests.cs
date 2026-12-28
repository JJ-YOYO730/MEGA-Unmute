using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Tests;

public sealed class MinutesPresentationCacheTests
{
    private static MinutesVersion Make(string text = "hi") => new(Guid.NewGuid(), Guid.NewGuid(),
        DateTimeOffset.UnixEpoch, "v1", "config", "template", new("{}", "", text, new("title", "", [], [])));

    [Fact]
    public void Recent_view_survives_eviction_but_never_matches_a_new_revision_or_another_source()
    {
        var cache = new MinutesPresentationCache<MinutesVersion>(v => v, 2, 1024);
        var first = cache.Store(Make());
        var second = cache.Store(Make());
        Assert.True(cache.TryGetValue(first, out var hit));
        Assert.Same(first, hit);
        var third = cache.Store(Make());
        Assert.True(cache.TryGetValue(first, out _));
        Assert.False(cache.TryGetValue(second, out _));
        Assert.True(cache.TryGetValue(third, out _));
        Assert.False(cache.TryGetValue(first with { EditRevision = 1 }, out _));
        Assert.False(cache.TryGetValue(first with { InputVersion = "v2" }, out _));
        Assert.False(cache.TryGetValue(first with { MeetingId = Guid.NewGuid() }, out _));
    }

    [Fact]
    public void Text_budget_counts_each_representation_and_an_oversize_replacement_removes_the_previous_value()
    {
        var cache = new MinutesPresentationCache<MinutesVersion>(v => v, 7, 16);
        var first = cache.Store(Make());
        var second = cache.Store(Make());
        Assert.True(cache.TryGetValue(first, out _));
        var updated = cache.Store(first with { Artifact = first.Artifact with { Html = "会" } });
        Assert.False(cache.TryGetValue(second, out _));
        Assert.True(cache.TryGetValue(first, out var current));
        Assert.Same(updated, current);
        var large = updated with { Artifact = updated.Artifact with { Html = "abcdef" } };
        Assert.Same(large, cache.Store(large));
        Assert.False(cache.TryGetValue(updated, out _));
        cache.Store(second);
        Assert.True(cache.TryGetValue(second, out _));
    }

    [Fact]
    public void Concurrent_rendering_does_not_mix_meetings()
    {
        var cache = new MinutesPresentationCache<MinutesVersion>(v => v, 4, 32);
        var versions = Enumerable.Range(0, 9).Select(_ => Make()).ToArray();
        Parallel.For(0, 3000, i =>
        {
            var v = versions[i % versions.Length];
            cache.Store(v);
            if (cache.TryGetValue(v, out var hit)) Assert.Same(v, hit);
        });
    }
}
