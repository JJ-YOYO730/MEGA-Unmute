using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Domain;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public class TranscriptTransportTests
{
    private static readonly TranscriptPlaybackTrack First = new("a.wav", 0, 10_000);
    private static readonly TranscriptPlaybackTrack Second = new("b.wav", 12_000, 9_000);
    private static readonly TranscriptPlaybackTrack Captured = First with
    {
        CenterCaptureChannels = true, ComputerChannelPath = "pc.wav", MediaOffsetMs = 400
    };

    [Fact]
    public void Speaker_queue_unions_overlapping_sentences_then_subtracts_only_skippable_intervals()
    {
        var transport = new TranscriptTransport([Second, First],
            excluded: [new(6_800, 7_100), new(1_600, 2_000), new(1_700, 2_500), new(6_000, 6_800)],
            included: [new(7_000, 14_000), new(1_000, 4_000), new(3_000, 7_000), new(3_000, 4_000)]);
        Assert.Equal([
            new TranscriptTransport.Clip(First, 1_000, 1_600),
            new(First, 2_500, 6_000),
            new(First, 7_100, 10_000),
            new(Second, 12_000, 14_000)
        ], transport.Clips);
        Assert.Equal(21_000, transport.EndMs);
        Assert.Equal((0, 1_000L), transport.Locate(0));
        Assert.Equal((1, 2_500L), transport.Locate(1_600));
        Assert.Equal((1, 5_000L), transport.Locate(5_000));
        Assert.Equal((2, 7_100L), transport.Locate(6_900));
        Assert.Equal((3, 12_000L), transport.Locate(11_000));
        Assert.Equal((3, 12_000L), transport.Locate(17_000));
    }

    [Fact]
    public void Empty_or_entirely_removed_selection_does_not_fall_back_to_all_speakers()
    {
        Assert.Empty(new TranscriptTransport([First], null, []).Clips);
        Assert.Empty(new TranscriptTransport([First], null, [new(5_000, 3_000)]).Clips);
        Assert.Empty(new TranscriptTransport([First], [new(1_000, 8_000)],
            [new(2_000, 4_000), new(5_000, 6_000)]).Clips);
        Assert.Empty(new TranscriptTransport([First], [new(0, 10_000)], null).Clips);
        Assert.Empty(new TranscriptTransport([First, Second], null, [new(10_000, 12_000)]).Clips);
        Assert.Equal((-1, 0L), new TranscriptTransport([], null, null).Locate(1_000));
        Assert.Equal((1, 20_999L), new TranscriptTransport([First, Second], null, null).Locate(21_000));
    }

    [Fact]
    public void Unknown_duration_remains_open_but_does_not_overlap_the_next_source()
    {
        var open = Second with { DurationMs = null };
        var a = First with { DurationMs = null };
        var plan = new TranscriptTransport([a, open], [new(11_000, 12_500)], null);
        Assert.Equal([new TranscriptTransport.Clip(a, 0, 11_000), new(open, 12_500, null)], plan.Clips);
        Assert.Null(plan.EndMs);
        Assert.Equal((1, 12_500L), plan.Locate(11_500));
        Assert.Equal((1, 100_000L), plan.Locate(100_000));
        var excerpt = new TranscriptTransport([open], null, [new(12_100, 13_500)], endMs: 13_500);
        Assert.Equal(13_500, excerpt.EndMs);
        Assert.Equal(12_100, Assert.Single(excerpt.Clips).StartMs);
    }

    [Fact]
    public void Stereo_mixing_has_one_shared_window_with_offsets_on_the_original_clock()
    {
        var track = Captured with { TimelineOffsetMs = 60_000 };
        var plan = new TranscriptTransport([track], [new(62_100, 62_400)],
            [new(62_000, 63_000), new(66_000, 68_000)]);
        Assert.Equal(3, plan.Clips.Count);
        var media = track with { TimelineOffsetMs = 62_000, MediaOffsetMs = 2_400, DurationMs = 6_000 };
        Assert.Equal(media, plan.MediaFor(0));
        Assert.Equal(media, plan.MediaFor(2));
        Assert.Equal(70_000, plan.EndMs);
        Assert.Equal((2, 66_100L), plan.Locate(66_100));
        Assert.Equal(First, new TranscriptTransport([First], null, [new(2_000, 3_000)]).MediaFor(0));
    }

    [Fact]
    public void Local_capture_preload_silently_shares_one_mix_with_the_first_click_and_cancels_on_exit()
    {
        var player = new AudioPreviewPlayer();
        var track = new TranscriptPlaybackTrack(Path.GetFullPath("capture.mp3"), 0, 535249) { CenterCaptureChannels = true };
        var requests = new List<(TranscriptPlaybackTrack Track, CancellationToken Token)>();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> Decode(TranscriptPlaybackTrack request, CancellationToken token)
        {
            requests.Add((request, token));
            return pending.Task;
        }
        try
        {
            player.Preload(track, Decode);
            player.Preload(track, Decode);
            Assert.True(player.IsOpening);
            Assert.False(player.IsActive);
            Assert.Equal(track, Assert.Single(requests).Track);
            player.PlayTimeline([track], Decode, null, 306980);
            player.Seek(247000);
            Assert.True(player.IsOpening && player.IsActive);
            Assert.Equal(247000, player.PositionMs);
            Assert.False(Assert.Single(requests).Token.IsCancellationRequested);
            player.Stop();
            Assert.True(requests[0].Token.IsCancellationRequested);
            Assert.False(player.IsActive || player.IsOpening);
            player.Preload(track, Decode);
            player.Stop();
            Assert.True(requests[1].Token.IsCancellationRequested);
        }
        finally { player.Stop(); pending.TrySetCanceled(); }
    }

    [Fact]
    public void Pending_decode_follows_last_cursor_and_keeps_pause_speed_and_volume_across_tracks()
    {
        var player = new AudioPreviewPlayer();
        var requests = new List<(TranscriptPlaybackTrack Track, CancellationToken Token)>();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> Decode(TranscriptPlaybackTrack track, CancellationToken token)
        {
            requests.Add((track, token));
            return pending.Task;
        }

        var completions = 0;
        player.Completed += () => completions++;
        try
        {
            var tracks = new[] { Captured, Second with { CenterCaptureChannels = true } };
            player.PlayTimeline(tracks, Decode, [new(6_000, 6_500)], 5_000);
            Assert.True(player.IsActive && player.IsOpening);
            Assert.Equal(21_000, player.EndMs);
            player.Pause();
            player.Volume = 0.3;
            player.SpeedRatio = 1.75;
            player.Seek(6_000);
            Assert.Equal(6_500, player.PositionMs);
            player.Seek(500);
            Assert.Equal(500, player.PositionMs);
            Assert.Single(requests);
            player.PlayTimeline(tracks, Decode, null, 2_000, [new(2_000, 4_000)], loop: true, paused: true);
            Assert.Single(requests);
            Assert.True(player.IsPaused);
            player.Resume();
            Assert.False(player.IsPaused);
            player.PlayTimeline(tracks, Decode, null, 11_000, paused: true);
            Assert.Equal(2, requests.Count);
            Assert.True(requests[0].Token.IsCancellationRequested);
            Assert.False(requests[1].Token.IsCancellationRequested);
            Assert.True(player.IsPaused);
            Assert.Equal(12_000, player.PositionMs);
            player.Seek(3_000);
            Assert.Equal(3_000, player.PositionMs);
            Assert.Equal(1.75, player.SpeedRatio);
            Assert.Equal(0.3, player.Volume);
            Assert.True(requests[1].Token.IsCancellationRequested);
            player.Stop();
            Assert.True(requests[2].Token.IsCancellationRequested);
            Assert.False(player.IsPaused || player.IsActive || player.IsOpening);
            Assert.Equal(0, completions);
        }
        finally { player.Stop(); pending.TrySetCanceled(); }
    }

    [Fact]
    public void Expanding_a_cropped_preview_to_a_queue_requests_a_window_covering_its_later_sentences()
    {
        var player = new AudioPreviewPlayer();
        var requests = new List<TranscriptPlaybackTrack>();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> Decode(TranscriptPlaybackTrack track, CancellationToken token)
        {
            requests.Add(track);
            return pending.Task;
        }
        try
        {
            player.PlayTimeline([Captured], Decode, null, 500, [new(500, 1_000)]);
            Assert.Equal(500, Assert.Single(requests).DurationMs);
            player.PlayTimeline([Captured], Decode, null, 500, [new(500, 1_000), new(6_000, 7_000)]);
            Assert.Equal(2, requests.Count);
            Assert.Equal(6_500, requests[1].DurationMs);
            player.Seek(6_500);
            Assert.Equal(2, requests.Count);
        }
        finally { player.Stop(); pending.TrySetCanceled(); }
    }

    [Fact]
    public void Decoder_failure_and_invalid_ranges_are_not_natural_completions()
    {
        var player = new AudioPreviewPlayer();
        var completed = false;
        player.Completed += () => completed = true;
        static Task<string> Broken(TranscriptPlaybackTrack _, CancellationToken __) =>
            Task.FromException<string>(new IOException("fixture"));
        player.PlayTimeline([Captured], Broken, null, 0, included: []);
        Assert.Contains("没有可试听", player.Error);
        player.PlayTimeline([Captured], Broken, null, 0);
        Assert.False(player.IsActive || player.IsOpening || player.IsPaused);
        Assert.Contains("fixture", player.Error);
        Assert.False(completed);
    }
}
