using System.Windows.Media;
using System.Windows.Threading;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Presentation;

internal sealed class AudioPreviewPlayer
{
    private sealed record Clip(TranscriptPlaybackTrack Track, long StartMs, long? EndMs);

    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private IReadOnlyList<Clip> clips = [];
    private IReadOnlyList<AudioSkipRange> skips = [];
    private Func<TranscriptPlaybackTrack, CancellationToken, Task<string>>? decode;
    private MediaPlayer? player;
    private double speedRatio = 1;
    public double SpeedRatio
    {
        get => player?.SpeedRatio ?? speedRatio;
        set { speedRatio = value; if (player is not null) player.SpeedRatio = value; }
    }
    private CancellationTokenSource? converting;
    private string? temporaryPath;
    private int clipIndex;
    private long openStartMs;
    private long? openEndMs;
    private long? durationEndMs;

    /// <summary>Diagnostics only: play silently so automated checks never leak sound into a live recording.</summary>
    internal static bool MutedForDiagnostics { get; set; }
    internal event Action<PlaybackSample>? PlaybackSampled;
    internal sealed record PlaybackSample(string Stage, long PositionMs, string TrackPath);
    public bool IsActive { get; private set; }
    public bool IsOpening { get; private set; }
    public long PositionMs { get; private set; }
    public long? EndMs => durationEndMs ?? openEndMs;
    public string? Error { get; private set; }
    public event Action? Changed;

    public AudioPreviewPlayer() => timer.Tick += (_, _) => OnTick();

    internal static Task<IReadOnlyList<TranscriptPlaybackTrack>> ExcerptTracksAsync(
        AgentEngine engine, TranscriptDocument document, Utterance selected, bool isolatedChannel = false)
    {
        var chunk = document.Chunks.First(item => item.Id == selected.ChunkId);
        if (isolatedChannel && chunk.Channel != AudioChannel.Mixed)
        {
            if (!File.Exists(chunk.WavPath)) throw new FileNotFoundException("此句对应的独立声道音频不可用。");
            return Task.FromResult<IReadOnlyList<TranscriptPlaybackTrack>>([new(chunk.WavPath, chunk.StartMs, chunk.DurationMs)]);
        }
        return Task.Run(() => engine.GetTranscriptPlaybackTracks(document.Recording.Id, selected.ChunkId));
    }

    public void Play(IReadOnlyList<TranscriptPlaybackTrack> tracks, Func<TranscriptPlaybackTrack, CancellationToken, Task<string>> decoder,
        IReadOnlyList<AudioSkipRange>? excluded = null, long startMs = 0, long? endMs = null)
    {
        Stop();
        decode = decoder;
        skips = excluded ?? [];
        clips = tracks.OrderBy(track => track.TimelineOffsetMs).Select(track =>
            {
                var start = Math.Max(startMs, track.TimelineOffsetMs);
                var end = Min(endMs, track.TimelineOffsetMs + track.DurationMs);
                // The derived file starts at zero; keep its actual position on the meeting timeline.
                if (track.CenterCaptureChannels)
                    track = track with { MediaOffsetMs = track.MediaOffsetMs + start - track.TimelineOffsetMs,
                        TimelineOffsetMs = start, DurationMs = end - start };
                return new Clip(track, start, end);
            })
            .Where(clip => clip.EndMs is null || clip.StartMs < clip.EndMs).ToArray();
        durationEndMs = clips.Count > 0 && clips.All(clip => clip.EndMs.HasValue) ? clips.Max(clip => clip.EndMs) : null;
        clipIndex = -1;
        Advance();
    }

    public void Stop()
    {
        Release();
        IsActive = IsOpening = false;
        Error = null;
        PositionMs = 0;
        durationEndMs = openEndMs = null;
        Changed?.Invoke();
    }

    public void Seek(long positionMs)
    {
        if (player is not { } current || IsOpening || openEndMs is not { } end || clipIndex >= clips.Count) return;
        var clip = clips[clipIndex];
        PositionMs = Math.Clamp(positionMs, clip.StartMs, end);
        current.Position = TimeSpan.FromMilliseconds(PositionMs - clip.Track.TimelineOffsetMs);
    }

    private static long? Min(long? first, long? second) => first.HasValue && second.HasValue
        ? Math.Min(first.Value, second.Value) : first ?? second;

    private void Advance()
    {
        Release();
        while (++clipIndex < clips.Count)
        {
            var clip = clips[clipIndex];
            openStartMs = JumpExcluded(clip.StartMs);
            openEndMs = clip.EndMs;
            if (openEndMs is { } end && openStartMs >= end) continue;

            IsActive = IsOpening = true;
            PositionMs = openStartMs;
            if (clip.Track.CenterCaptureChannels) _ = DecodeAsync(clip);
            else Open(clip, clip.Track.Path, allowDecode: true);
            Changed?.Invoke();
            return;
        }

        var completedPlayback = IsActive;
        Stop();
        if (!completedPlayback)
        {
            Error = "本场没有可试听的保留区间。";
            Changed?.Invoke();
        }
    }

    private void Open(Clip clip, string path, bool allowDecode)
    {
        var current = new MediaPlayer { Volume = MutedForDiagnostics ? 0 : 0.5 };
        player = current;
        current.MediaOpened += (_, _) =>
        {
            if (player != current) return;
            if (current.NaturalDuration.HasTimeSpan)
                openEndMs = Min(clip.EndMs, clip.Track.TimelineOffsetMs + (long)current.NaturalDuration.TimeSpan.TotalMilliseconds);
            if (openEndMs is { } end && openStartMs >= end) { Advance(); return; }
            current.Position = TimeSpan.FromMilliseconds(openStartMs - clip.Track.TimelineOffsetMs);
            current.Play();
            current.SpeedRatio = speedRatio;
            PlaybackSampled?.Invoke(new("start", clip.Track.TimelineOffsetMs + (long)current.Position.TotalMilliseconds, path));
            IsOpening = false;
            timer.Start();
            Changed?.Invoke();
        };
        current.MediaEnded += (_, _) => { if (player == current) Advance(); };
        current.MediaFailed += async (_, e) =>
        {
            if (player != current) return;
            if (!allowDecode || decode is null) { Fail(e.ErrorException); return; }
            openStartMs = Math.Max(openStartMs, PositionMs);
            await DecodeAsync(clip);
        };
        try { current.Open(new Uri(Path.GetFullPath(path))); }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException) { Fail(ex); }
    }

    private async Task DecodeAsync(Clip clip)
    {
        Release();
        IsOpening = true;
        Changed?.Invoke();
        var cancellation = converting = new CancellationTokenSource();
        try
        {
            var converted = await decode!(clip.Track, cancellation.Token);
            if (converting != cancellation) { DeleteTemporary(converted); return; }
            temporaryPath = converted;
            Open(clip, converted, allowDecode: false);
        }
        catch (Exception ex)
        {
            if (converting == cancellation) Fail(ex);
        }
        finally
        {
            if (converting == cancellation) converting = null;
            cancellation.Dispose();
        }
    }

    private void OnTick()
    {
        if (player is not { } current || IsOpening) return;
        var track = clips[clipIndex].Track;
        var offset = track.TimelineOffsetMs;
        var currentMs = offset + (long)current.Position.TotalMilliseconds;
        PositionMs = JumpExcluded(currentMs);
        if (openEndMs is { } end && PositionMs >= end)
        {
            PlaybackSampled?.Invoke(new("end", currentMs, temporaryPath ?? track.Path));
            Advance();
            return;
        }
        PlaybackSampled?.Invoke(new("progress", currentMs, temporaryPath ?? track.Path));
        if (PositionMs != currentMs) current.Position = TimeSpan.FromMilliseconds(PositionMs - offset);
        Changed?.Invoke();
    }

    private long JumpExcluded(long position)
    {
        var left = 0;
        var right = skips.Count - 1;
        while (left <= right)
        {
            var middle = left + (right - left) / 2;
            if (position >= skips[middle].EndMs) left = middle + 1;
            else if (position < skips[middle].StartMs) right = middle - 1;
            else return skips[middle].EndMs;
        }
        return position;
    }

    private void Fail(Exception? error)
    {
        Stop();
        Error = "无法试听音频。" + error?.Message;
        Changed?.Invoke();
    }

    private void Release()
    {
        timer.Stop();
        var cancellation = converting;
        converting = null;
        cancellation?.Cancel();
        var closing = player;
        player = null;
        closing?.Close();
        if (temporaryPath is { } path) DeleteTemporary(path);
        temporaryPath = null;
    }

    private static void DeleteTemporary(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
