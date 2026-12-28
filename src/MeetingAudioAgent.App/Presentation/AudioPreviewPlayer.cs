using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Threading;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Presentation;

internal sealed class AudioPreviewPlayer
{
    private readonly DispatcherTimer timer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(20) };
    private TranscriptTransport plan = new([], null, null);
    private int clipIndex;
    private TranscriptTransport.Clip Clip => plan.Clips[clipIndex];
    private Func<TranscriptPlaybackTrack, CancellationToken, Task<string>>? decode;
    private MediaPlayer? player;
    private TranscriptPlaybackTrack? source;
    private TranscriptPlaybackTrack media = null!;
    private long? naturalEndMs;
    private bool loop;
    private bool timeline;
    private bool played;
    private double speedRatio = 1;
    private double volume = 0.5;
    private bool pendingRate;
    private long rateTimestamp, ratePosition;
    private int rateRetries;

    public double SpeedRatio
    {
        get => speedRatio;
        set
        {
            var requested = double.IsFinite(value) ? Math.Clamp(value, 0.5, 3) : 1;
            if (requested == speedRatio) return;
            speedRatio = requested;
            if (IsActive && player is not null && !IsOpening && !IsPaused)
            {
                pendingRate = false;
                rateTimestamp = rateRetries = 0;
                player.SpeedRatio = requested;
            }
        }
    }

    public double Volume
    {
        get => volume;
        set
        {
            volume = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0.5;
            if (player is not null) player.Volume = MutedForDiagnostics ? 0 : volume;
        }
    }

    private CancellationTokenSource? converting;
    private string? temporaryPath;

    /// <summary>Diagnostics only: play silently so automated checks never leak sound into a live recording.</summary>
    internal static bool MutedForDiagnostics { get; set; }
    internal event Action<PlaybackSample>? PlaybackSampled;
    internal sealed record PlaybackSample(string Stage, long PositionMs, string TrackPath);
    public bool IsActive { get; private set; }
    public bool IsOpening { get; private set; }
    public bool IsPaused { get; private set; }
    public long PositionMs { get; private set; }
    public long? EndMs { get; private set; }
    public string? Error { get; private set; }
    public event Action? Changed;
    public event Action? Completed;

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
        var range = new AudioSkipRange(Math.Max(0, startMs), endMs ?? long.MaxValue);
        Start(new(tracks, excluded, [range], endMs), decoder, startMs, loop: false, paused: false, timeline: false);
    }

    // Prepare without playing. For a two-channel capture use the same phase-safe
    // mix as a click. Stop/switch cancels the job and releases its temporary WAV.
    internal void Preload(TranscriptPlaybackTrack track,
        Func<TranscriptPlaybackTrack, CancellationToken, Task<string>> decoder)
    {
        if (IsActive || IsOpening || player is not null || track.ComputerChannelPath is not null || track.MediaOffsetMs != 0
            || !Path.IsPathFullyQualified(track.Path) || track.Path.StartsWith('\\')) return;
        source = media = track;
        decode = decoder;
        IsOpening = true;
        if (track.CenterCaptureChannels) _ = DecodeAsync();
        else Open(track.Path, allowDecode: true);
    }

    /// <summary>Unlike a bounded excerpt, the initial cursor does not trim the seekable timeline.</summary>
    public void PlayTimeline(IReadOnlyList<TranscriptPlaybackTrack> tracks, Func<TranscriptPlaybackTrack, CancellationToken, Task<string>> decoder,
        IReadOnlyList<AudioSkipRange>? excluded, long startMs, IReadOnlyList<AudioSkipRange>? included = null, bool loop = false, bool paused = false)
    {
        Start(new(tracks, excluded, included), decoder, startMs, loop, paused, timeline: true);
    }

    private void Start(TranscriptTransport transport, Func<TranscriptPlaybackTrack, CancellationToken, Task<string>> decoder,
        long startMs, bool loop, bool paused, bool timeline)
    {
        plan = transport;
        if (plan.Clips.Count == 0) { Fail("本场没有可试听的保留区间。"); return; }
        decode = decoder;
        this.loop = loop;
        this.timeline = timeline;
        played = false;
        Error = null;
        EndMs = plan.EndMs;
        IsActive = true;
        IsPaused = paused;
        var (index, position) = plan.Locate(startMs);
        MoveTo(index, position, newPlan: true);
    }

    public void Stop()
    {
        Release();
        IsActive = IsOpening = IsPaused = false;
        Error = null;
        PositionMs = 0;
        EndMs = null;
        Changed?.Invoke();
    }

    public void Pause()
    {
        if (!IsActive || IsPaused) return;
        IsPaused = true;
        timer.Stop();
        if (!IsOpening) player?.Pause();
        Changed?.Invoke();
    }

    public void Resume()
    {
        if (!IsActive || !IsPaused) return;
        IsPaused = false;
        if (!IsOpening && player is not null) StartClock(player);
        Changed?.Invoke();
    }

    public void Seek(long positionMs)
    {
        if (!IsActive) return;
        var (index, position) = plan.Locate(positionMs);
        MoveTo(index, position);
    }

    private void MoveTo(int index, long position, bool newPlan = false)
    {
        clipIndex = index;
        timer.Interval = TimeSpan.FromMilliseconds(plan.Clips.Count > 1 ? 10 : 20);
        PositionMs = position;
        var required = newPlan || Clip.Track != source ? plan.MediaFor(index) : media;
        // A short preview may end exactly at its first sentence. Switching to a longer
        // queue must not let the short WAV's MediaEnded truncate later sentences.
        if (Clip.Track == source && required.TimelineOffsetMs >= media.TimelineOffsetMs &&
            (media.DurationMs is null || required.TimelineOffsetMs + required.DurationMs <= media.TimelineOffsetMs + media.DurationMs))
        {
            // The pending decoder or MediaOpened callback will honor the last cursor,
            // speed and pause state. Do not launch another decode for the same file.
            if (IsOpening) Changed?.Invoke();
            else ApplyPosition();
            return;
        }

        Release();
        source = Clip.Track;
        media = required;
        IsOpening = true;
        if (media.CenterCaptureChannels) _ = DecodeAsync();
        else Open(media.Path, allowDecode: true);
        Changed?.Invoke();
    }

    private void ApplyPosition()
    {
        var current = player!;
        if (naturalEndMs is { } end)
        {
            if (EndMs is null && Clip.Track == plan.Clips[^1].Track && media.DurationMs is null) EndMs = end;
            if (PositionMs >= end) { Advance(mediaEnded: true); return; }
        }
        if (IsPaused)
        {
            timer.Stop();
            current.Pause();
        }
        current.Position = TimeSpan.FromMilliseconds(PositionMs - media.TimelineOffsetMs);
        if (!IsPaused) StartClock(current);
        played = true;
        PlaybackSampled?.Invoke(new("start", media.TimelineOffsetMs + (long)current.Position.TotalMilliseconds, temporaryPath ?? media.Path));
        Changed?.Invoke();
    }

    private void StartClock(MediaPlayer current)
    {
        // WPF can report the requested rate immediately after Play/seek while the native
        // clock actually runs at 1x. Start in the reliable range and switch once the
        // media position advances. No delayed callback can outlive a seek or a track.
        rateRetries = 0;
        // During uninterrupted playback a same-track jump only changes Position.
        // Restart the measurement, but preserve a pending rate transition across
        // short clips. Calling Play again adds a stall to each of them.
        if (timer.IsEnabled)
        {
            if (!pendingRate) rateTimestamp = 0;
            return;
        }
        rateTimestamp = 0;
        pendingRate = speedRatio != 1;
        current.Play();
        current.SpeedRatio = speedRatio > 2 ? 2 : 1;
        timer.Start();
    }

    private bool CheckRate(MediaPlayer current, long position)
    {
        // Compare the media clock with monotonic time inside one continuous clip.
        // A pause, seek, automatic skip, loop or decoder change starts a new window.
        if (speedRatio == 1) return true;
        var now = Stopwatch.GetTimestamp();
        if (pendingRate)
        {
            if (position <= PositionMs) return true;
            // Ignore a one-tick Position echo immediately after a seek. High rates
            // require a moving native clock; a property change alone is insufficient.
            if (speedRatio > 2)
            {
                if (rateTimestamp == 0) rateTimestamp = now;
                if (Stopwatch.GetElapsedTime(rateTimestamp, now).TotalMilliseconds < 45) return true;
            }
            pendingRate = false;
            current.SpeedRatio = speedRatio;
            rateTimestamp = 0;
            return true;
        }
        // WPF can hold Position steady while it refills the output buffer.
        // Including that silence in the speed estimate triggers another rate
        // change, which flushes the buffer again. Measure only moving intervals.
        if (position <= PositionMs)
        {
            rateTimestamp = 0;
            return true;
        }
        if (rateTimestamp == 0)
        {
            rateTimestamp = now;
            ratePosition = position;
            return true;
        }
        var elapsed = Stopwatch.GetElapsedTime(rateTimestamp, now).TotalMilliseconds;
        var advanced = position - ratePosition;
        if (advanced <= 0 || elapsed < 650) return true;
        ratePosition = position;
        rateTimestamp = now;
        var measured = advanced / elapsed;
        if (Math.Abs(measured - speedRatio) <= speedRatio * 0.16)
        {
            rateRetries = 0;
            return true;
        }
        // Force a real transition, even if the WPF property still holds the desired value.
        if (++rateRetries <= 2)
        {
            current.SpeedRatio = 1;
            pendingRate = true;
            rateTimestamp = 0;
            return true;
        }
        Fail($"播放速度未能保持在 {speedRatio:0.##} 倍，已停止播放。请尝试其他倍速。");
        return false;
    }

    private void Advance(bool mediaEnded = false)
    {
        var next = clipIndex + 1;
        if (mediaEnded)
        {
            timer.Stop();
            // A physical file can end earlier than the stored transcript duration.
            while (next < plan.Clips.Count && plan.Clips[next].Track == source) next++;
        }
        if (next == plan.Clips.Count)
        {
            if (!played) { Fail("所选时间超出了可用录音范围。"); return; }
            if (!loop)
            {
                if (!timeline) Stop();
                else
                {
                    PositionMs = mediaEnded ? naturalEndMs ?? PositionMs : Clip.EndMs ?? PositionMs;
                    Release();
                    IsActive = IsOpening = IsPaused = false;
                    Changed?.Invoke();
                }
                Completed?.Invoke();
                return;
            }
            next = 0;
            played = false;
        }
        MoveTo(next, plan.Clips[next].StartMs);
    }

    private void Open(string path, bool allowDecode)
    {
        var current = new MediaPlayer { Volume = MutedForDiagnostics ? 0 : volume };
        player = current;
        current.MediaOpened += (_, _) =>
        {
            if (player != current) return;
            IsOpening = false;
            if (current.NaturalDuration.HasTimeSpan)
                naturalEndMs = media.TimelineOffsetMs + (long)current.NaturalDuration.TimeSpan.TotalMilliseconds;
            if (IsActive) ApplyPosition();
        };
        current.MediaEnded += (_, _) =>
        {
            if (player != current || !IsActive || IsPaused) return;
            PlaybackSampled?.Invoke(new("end", media.TimelineOffsetMs + (long)current.Position.TotalMilliseconds, path));
            Advance(mediaEnded: true);
        };
        current.MediaFailed += (_, e) =>
        {
            if (player != current) return;
            if (!IsActive) { Stop(); return; }
            if (!allowDecode || decode is null) { Fail("无法试听音频。" + e.ErrorException.Message); return; }
            timer.Stop();
            player = null;
            current.Close();
            IsOpening = true;
            naturalEndMs = null;
            _ = DecodeAsync();
            Changed?.Invoke();
        };
        try { current.Open(new Uri(Path.GetFullPath(path))); }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException or UriFormatException)
        {
            if (IsActive) Fail("无法试听音频。" + ex.Message);
            else Stop();
        }
    }

    private async Task DecodeAsync()
    {
        var cancellation = converting = new CancellationTokenSource();
        try
        {
            // The player only owns a newly decoded file. Capture both sources before awaiting:
            // a seek or stop can replace the current track while an old decoder finishes.
            var input = media;
            var original = Core.Intake.PathPolicy.Normalize(input.Path);
            var channel = input.ComputerChannelPath is { } other ? Core.Intake.PathPolicy.Normalize(other) : null;
            var converted = Path.GetFullPath(await decode!(input, cancellation.Token));
            var output = Core.Intake.PathPolicy.Normalize(converted);
            if (output.Equals(original, StringComparison.OrdinalIgnoreCase) || output.Equals(channel, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("音频解码未生成独立的试听文件。");
            if (converting != cancellation) { DeleteTemporary(converted); return; }
            temporaryPath = converted;
            Open(converted, allowDecode: false);
        }
        catch (Exception ex)
        {
            if (converting == cancellation)
            {
                if (IsActive) Fail("无法试听音频。" + ex.Message);
                else Stop(); // A failed speculative decode must not poison the next click.
            }
        }
        finally
        {
            if (converting == cancellation) converting = null;
            cancellation.Dispose();
        }
    }

    private void OnTick()
    {
        if (player is not { } current || IsOpening || IsPaused) return;
        var currentMs = media.TimelineOffsetMs + (long)current.Position.TotalMilliseconds;
        if (Clip.EndMs is { } end && currentMs >= end)
        {
            // A very short clip may have no interior progress ticks at all.
            if (pendingRate) CheckRate(current, currentMs);
            PositionMs = currentMs;
            PlaybackSampled?.Invoke(new("end", currentMs, temporaryPath ?? media.Path));
            Advance();
            return;
        }
        if (!CheckRate(current, currentMs)) return;
        PositionMs = currentMs;
        PlaybackSampled?.Invoke(new("progress", currentMs, temporaryPath ?? media.Path));
        Changed?.Invoke();
    }

    private void Fail(string message)
    {
        Release();
        IsActive = IsOpening = IsPaused = false;
        PositionMs = 0;
        EndMs = null;
        Error = message;
        Changed?.Invoke();
    }

    private void Release()
    {
        timer.Stop();
        source = null;
        naturalEndMs = null;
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
