using System.IO;
using System.Text.Json;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Domain;
using NAudio.Wave;

namespace MeetingAudioAgent.App.Views;

public partial class RecordingDetailView
{
    private readonly AudioPreviewPlayer _reviewPlayer = new();
    private long _reviewRun, _lastTick;
    private bool _reviewPreparing, _pauseOnStart;
    private long? _pendingSeek;
    private Guid? _playingSample;
    private CancellationTokenSource? _waveJob;
    private (Guid Id, long Length, int Count) _waveKey;

    private void StopReviewAudio()
    {
        _reviewPreparing = false;
        _reviewPlayer.Stop();
        _reviewRun = 0;
        _playingSample = null;
        if (!IsVisible || !TranscriptWeb.IsVisible)
        {
            _review?.Push("deactivate", new { revision = _pageSerial });
            _waveJob?.Cancel();
            _waveKey = default;
        }
    }

    private void ReviewAudioChanged()
    {
        if (_reviewRun == 0 || _reviewPreparing) return;
        var player = _reviewPlayer;
        var now = Environment.TickCount64;
        if (player.IsActive && !player.IsOpening && !player.IsPaused && now - _lastTick < 65) return;
        _lastTick = player.IsOpening ? 0 : now;
        _review?.Push("player", new { run = _reviewRun, active = player.IsActive, paused = player.IsPaused,
            opening = player.IsOpening, pos = player.PositionMs, player.Error });
    }

    private void ReviewAudioCompleted() => _review?.Push("completed", new { run = _reviewRun });

    private async Task<object?> HandleReviewAudioAsync(TranscriptDocument doc, JsonElement args)
    {
        var run = args.GetProperty("run").GetInt64();
        var op = args.GetProperty("op").GetString();
        var player = _reviewPlayer;
        if (op != "start" && run != _reviewRun) return null;
        _lastTick = 0;
        switch (op)
        {
            case "stop": StopReviewAudio(); return null;
            case "settings":
                player.SpeedRatio = args.GetProperty("speed").GetDouble();
                player.Volume = args.GetProperty("volume").GetDouble();
                return null;
            case "pause": if (_reviewPreparing) _pauseOnStart = true; else player.Pause(); return null;
            case "resume": if (_reviewPreparing) _pauseOnStart = false; else player.Resume(); return null;
            case "seek":
                var ms = Math.Max(0, args.GetProperty("ms").GetInt64());
                if (_reviewPreparing) _pendingSeek = ms; else player.Seek(ms);
                return null;
            case "start": break;
            default: throw new InvalidOperationException("未知的播放操作。");
        }

        var sampleMode = args.TryGetProperty("sample", out var sample) && sample.ValueKind == JsonValueKind.String;
        if (sampleMode || _playingSample is not null) StopPlayback();
        else
        {
            // Retire the classic preview; pause the transcript until the new queue is ready.
            // PlayTimeline will reuse an open track, or release it if the source has changed.
            _playOnReady = null;
            _playbackRevision++;
            _preview.Stop();
            _reviewRun = 0;
            player.Pause();
        }
        var entry = _reviewEntry;
        _reviewRun = run;
        _reviewPreparing = true;
        _pauseOnStart = args.GetProperty("paused").GetBoolean();
        _pendingSeek = null;
        player.SpeedRatio = args.GetProperty("speed").GetDouble();
        player.Volume = args.GetProperty("volume").GetDouble();
        try
        {
            if (sampleMode)
            {
                var s = CheckedSample(doc.Recording.Id, sample.GetGuid());
                if (!File.Exists(s.AudioPath)) throw new FileNotFoundException("这份样本已不可用。");
                _playingSample = s.Id;
                _reviewPreparing = false;
                player.PlayTimeline([new(s.AudioPath, 0, null)], (_, _) => throw new IOException("无法播放此声纹样本。"), null, 0);
                return null;
            }
            var start = Math.Max(0, args.GetProperty("ms").GetInt64());
            var loop = args.GetProperty("loop").GetBoolean();
            AudioSkipRange[]? ranges = null;
            Guid? chunk = null;
            if (args.TryGetProperty("ids", out var ids) && ids.ValueKind == JsonValueKind.Array)
            {
                var selected = ReviewIds(args, "ids");
                if (selected.Count == 1) chunk = ReviewLine(doc, selected.Single()).ChunkId;
                ranges = doc.Utterances.Where(l => selected.Contains(l.Id) && Timed(l))
                    .Select(l => new AudioSkipRange(l.StartMs!.Value, l.EndMs!.Value)).ToArray();
                if (ranges.Length == 0) throw new InvalidOperationException("所选发言没有可用的时间信息。");
            }
            _review?.Push("player", new { run, active = true, paused = _pauseOnStart, opening = true, pos = start });
            var tracks = await Task.Run(() => _vm.Engine.GetTranscriptPlaybackTracks(doc.Recording.Id, chunk));
            if (_reviewEntry != entry || _reviewRun != run || !Reviewing || _document?.Recording.Id != doc.Recording.Id) return null;
            _reviewPreparing = false;
            player.PlayTimeline(tracks, _vm.Engine.DecodePlaybackFileAsync, doc.AudioSkips, _pendingSeek ?? start, ranges, loop, _pauseOnStart);
        }
        catch
        {
            if (_reviewEntry == entry && _reviewRun == run) StopReviewAudio();
            throw;
        }
        finally { if (_reviewEntry == entry && _reviewRun == run) _reviewPreparing = false; }
        return null;
    }

    private static long ReviewDuration(TranscriptDocument doc) =>
        Math.Max(doc.Recording.DurationMs ?? 0, Math.Max(doc.Chunks.Select(c => c.StartMs + c.DurationMs).DefaultIfEmpty().Max(),
            doc.Utterances.Where(Timed).Select(l => l.EndMs ?? 0).DefaultIfEmpty().Max()));

    private async Task PreloadReviewAudioAsync(TranscriptDocument doc)
    {
        var path = doc.Recording.SnapshotPath;
        if (_reviewRun != 0 || doc.Recording.SegmentRecordingIds is { Count: > 0 }
            || string.IsNullOrEmpty(path)
            || !Path.IsPathFullyQualified(path) || path.StartsWith('\\')) return;
        var extension = Path.GetExtension(path);
        if (!extension.Equals(".wav", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)) return;
        // Never search original or remote locations during preload. Play still resolves
        // the authoritative tracks, including retention and channel checks.
        try
        {
            var entry = _reviewEntry;
            var start = doc.Chunks.Count > 0 ? doc.Chunks.Min(c => c.StartMs) : 0;
            var duration = doc.Chunks.Count > 0 ? doc.Chunks.Max(c => c.StartMs + c.DurationMs) - start : doc.Recording.DurationMs;
            var mix = doc.Recording.ChannelLayout == CaptureChannelLayout.LeftMicrophoneRightComputer;
            if (!await Task.Run(() =>
                {
                    if (new DriveInfo(path).DriveType != DriveType.Fixed || !File.Exists(path)) return false;
                    if (!mix) return true;
                    // Decoding may need both stereo and mono PCM concurrently.
                    // Avoid speculative writes on remote or nearly full temp volumes.
                    var temp = new DriveInfo(Path.GetTempPath());
                    return temp.DriveType == DriveType.Fixed && duration is > 0 &&
                        temp.AvailableFreeSpace > checked(duration.Value * 576L + 512L * 1024 * 1024);
                }) || _reviewEntry != entry || !Reviewing || _document != doc || _reviewRun != 0) return;
            _reviewPlayer.Preload(new(path, start, duration) { CenterCaptureChannels = mix }, _vm.Engine.DecodePlaybackFileAsync);
        }
        catch (Exception) { /* The explicit playback request reports unavailable media. */ }
    }

    private async void StartReviewWave(TranscriptDocument doc)
    {
        var length = ReviewDuration(doc);
        var key = (doc.Recording.Id, length, doc.Chunks.Count);
        if (doc.Recording.AudioRetiredAtUtc.HasValue)
        {
            if (_playingSample is null) StopReviewAudio();
            return;
        }
        if (_waveKey == key || length <= 0) return;
        _waveKey = key;
        _ = PreloadReviewAudioAsync(doc);
        _waveJob?.Cancel();
        using var job = _waveJob = new CancellationTokenSource();
        try
        {
            var peaks = await Task.Run(() => ReadPeaks(doc.Chunks, length, job.Token));
            if (!job.IsCancellationRequested && Reviewing && _document?.Recording.Id == key.Id)
                _review?.Push("wave", new { id = key.Id, peaks });
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* An unavailable or damaged preview cache never blocks listening to the original. */ }
        finally { if (_waveJob == job) _waveJob = null; }
    }

    // Sample bounded windows from cached PCM only. Do not decode or copy a meeting to render a graph.
    private static int[] ReadPeaks(IReadOnlyList<ChunkSummary> chunks, long length, CancellationToken ct)
    {
        const int bins = 1600;
        var peaks = new int[bins];
        var buffer = new byte[4096];
        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            if (chunk.DurationMs <= 0 || !File.Exists(chunk.WavPath)) continue;
            using var reader = new WaveFileReader(chunk.WavPath);
            if (reader.WaveFormat.BitsPerSample != 16 || reader.WaveFormat.Encoding != WaveFormatEncoding.Pcm) continue;
            int first = (int)Math.Max(0, chunk.StartMs * bins / length);
            for (int b = first; b < bins; b++)
            {
                ct.ThrowIfCancellationRequested();
                var offset = Math.Max(0, b * length / bins - chunk.StartMs);
                if (offset >= chunk.DurationMs) break;
                reader.Position = offset * reader.WaveFormat.SampleRate / 1000 * reader.WaveFormat.BlockAlign;
                var n = reader.Read(buffer, 0, buffer.Length);
                for (var j = 0; j + 1 < n; j += 8)
                    peaks[b] = Math.Max(peaks[b], Math.Abs((int)BitConverter.ToInt16(buffer, j)));
            }
        }
        return peaks;
    }
}
