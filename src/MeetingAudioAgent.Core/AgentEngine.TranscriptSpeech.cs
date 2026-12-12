using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    public Task<string?> GetSpeakerExclusionVersionAsync(Guid recordingId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new TranscriptSpeechFilter(store.GetSpeakerExclusions(recordingId)).Version);
    }

    public async Task SetSpeakerExclusionAsync(Guid recordingId, string speakerKey, bool excluded, CancellationToken ct = default)
    {
        EnsureRecordingVisible(recordingId);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, ct);
        ct = linked.Token;
        var meetingNoise = SpeakerExclusion.IsMeetingNoiseKey(speakerKey);
        if (meetingNoise && excluded) throw new ArgumentException("请从发言人命名界面选择路人杂音。", nameof(speakerKey));
        var names = meetingNoise ? new Dictionary<Guid, string>()
            : (await voice.GetPersonsAsync(ct).ConfigureAwait(false)).ToDictionary(person => person.Id, person => person.Name);
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!store.SetSpeakerExclusion(recordingId, speakerKey, excluded, names)) return;
            if (!meetingNoise) store.InvalidateVoiceMatch(recordingId);
        }
        finally { personAssignmentGate.Release(); }
        if (meetingNoise)
        {
            await PublishMeetingNoiseChangeAsync(recordingId, reconcileSources: true, ct).ConfigureAwait(false);
            return;
        }
        NotifyVoiceAdvisoriesChanged(recordingId);
        if (enableHistoricalVoiceBackfill) QueueHistoricalVoiceWork();
        Changed(recordingId);
        await RefreshSpeakerScopeAsync(recordingId, ct).ConfigureAwait(false);
    }

    private async Task RefreshSpeakerScopeAsync(Guid recordingId, CancellationToken ct)
    {
        await WriteAutomaticExportsAsync(recordingId, ct, reconcileEarlierCopies: true).ConfigureAwait(false);
        if (meetingsForLibrary is { } coordinator &&
            await coordinator.ReconcileSpeakerScopeAsync(recordingId, ct).ConfigureAwait(false) is { } warning)
            Changed(recordingId, warning);
    }

    public async Task<int> MarkMeetingNoiseAsync(Guid recordingId, IReadOnlySet<Guid> seedIds, TranscriptAssignmentScope scope,
        IReadOnlySet<Guid> expectedIds, bool reconcileSources = true, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, ct);
        ct = linked.Token;
        int count;
        await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (store.FindRecording(recordingId) is not { } recording || GetRecordingVisibility(recordingId) != RecordingVisibility.Library)
                throw PersonAssignmentValidationError("录音已变化，请重新打开转写。");
            var (raw, exclusions) = store.ReadTranscriptSpeech(recordingId);
            var projection = TranscriptSpeechProjection.Build(recording, store.GetChunks(recordingId), raw);
            var visible = new TranscriptSpeechFilter(exclusions).Visible(projection.Visible);
            var targets = TranscriptAssignmentTargets.ResolveMeetingNoise(visible, seedIds, scope);
            if (targets.Warning is not null || targets.Ids.Length == 0 || !expectedIds.SetEquals(targets.Ids))
                throw PersonAssignmentValidationError(targets.Warning ?? "声音组已变化，请重新确认作用范围。");
            count = targets.Ids.Length;
            if (!store.SaveMeetingNoise(recordingId, targets.Ids.ToHashSet()))
                throw PersonAssignmentValidationError("所选发言已变化，请重新选择。");
        }
        finally { personAssignmentGate.Release(); }
        await PublishMeetingNoiseChangeAsync(recordingId, reconcileSources, ct).ConfigureAwait(false);
        return count;
    }

    private async Task PublishMeetingNoiseChangeAsync(Guid recordingId, bool reconcileSources, CancellationToken ct)
    {
        NotifyVoiceAdvisoriesChanged(recordingId);
        Changed(recordingId);
        if (reconcileSources) await RefreshSpeakerScopeAsync(recordingId, ct).ConfigureAwait(false);
    }

    public string? GetContinuationPreviewPath(Guid recordingId)
    {
        EnsureRecordingVisible(recordingId);
        return FindOriginalAudio(store.GetRecording(recordingId));
    }

    public Task<string> DecodePlaybackFileAsync(string path, CancellationToken ct) =>
        DecodePlaybackFileAsync(new TranscriptPlaybackTrack(path, 0, null), ct);

    public async Task<string> DecodePlaybackFileAsync(TranscriptPlaybackTrack track, CancellationToken ct)
    {
        var destination = Path.Combine(Path.GetTempPath(), "MeetingAudioAgent-preview-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            if (!track.CenterCaptureChannels)
            {
                var decoder = FfmpegLocator.Resolve(paths, settings, AppContext.BaseDirectory);
                await AudioService.DecodeWaveAsync(decoder, track.Path, destination, ct, preserveChannels: true, preserveSampleRate: true).ConfigureAwait(false);
            }
            else if (!await Task.Run(() => TryMixCaptureWave(track, destination, ct), ct).ConfigureAwait(false))
            {
                // Decode compressed / float capture without downmixing first. The same phase protection
                // then applies to original MP3s, stereo WAVs and the independently stored mono lanes.
                var intermediate = Path.ChangeExtension(destination, ".channels.wav");
                try
                {
                    var decoder = FfmpegLocator.Resolve(paths, settings, AppContext.BaseDirectory);
                    await AudioService.DecodeWaveAsync(decoder, track.Path, intermediate, ct, preserveChannels: true,
                        preserveSampleRate: true, startMs: track.MediaOffsetMs, durationMs: track.DurationMs).ConfigureAwait(false);
                    var interval = track with { Path = intermediate, MediaOffsetMs = 0, DurationMs = null };
                    if (!await Task.Run(() => TryMixCaptureWave(interval, destination, ct), ct).ConfigureAwait(false))
                        File.Move(intermediate, destination); // A genuine mono source needs no mixing.
                }
                finally { DeletePlaybackTemporary(intermediate); }
            }
            ct.ThrowIfCancellationRequested();
            return destination;
        }
        catch
        {
            DeletePlaybackTemporary(destination);
            throw;
        }
    }

    private static void DeletePlaybackTemporary(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static bool TryMixCaptureWave(TranscriptPlaybackTrack track, string destination, CancellationToken ct)
    {
        using var source = File.OpenRead(track.Path);
        PcmWaveHeader header;
        try { header = WavePcm.ReadHeader(source); }
        catch (InvalidDataException) when (track.ComputerChannelPath is null) { return false; }
        using var computer = track.ComputerChannelPath is { } path ? File.OpenRead(path) : null;
        if (computer is null && header.Channels != 2) return false;
        var other = computer is null ? default : WavePcm.ReadHeader(computer);
        if (computer is not null && (header.Channels != 1 || other.Channels != 1 || header.SampleRate != other.SampleRate
            || header.SampleCount != other.SampleCount)) throw new InvalidDataException("两路回放音频的声道或时长不一致。");
        var start = checked(track.MediaOffsetMs * header.SampleRate / 1000);
        var count = Math.Min(header.SampleCount - start, track.DurationMs is { } ms ? checked(ms * header.SampleRate / 1000) : header.SampleCount);
        if (start < 0 || count <= 0) throw new InvalidDataException("回放区间超出音频范围。");
        source.Position = header.DataOffset + start * header.Channels * 2;
        if (computer is not null) computer.Position = other.DataOffset + start * 2;
        using var output = File.Create(destination);
        WavePcm.WriteHeader(output, header.SampleRate, 1, count);
        var buffer = new byte[65536];
        while (count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var frames = (int)Math.Min(count, buffer.Length / 4);
            byte[] left, right;
            if (computer is null)
            {
                source.ReadExactly(buffer.AsSpan(0, frames * 4));
                (left, right) = AudioService.Deinterleave(buffer, frames);
            }
            else
            {
                left = new byte[frames * 2];
                right = new byte[frames * 2];
                source.ReadExactly(left);
                computer.ReadExactly(right);
            }
            output.Write(AudioService.Mix(left, right));
            count -= frames;
        }
        return true;
    }

    public IReadOnlyList<TranscriptPlaybackTrack> GetTranscriptPlaybackTracks(Guid recordingId, Guid? chunkId = null)
    {
        var recording = GetTranscriptRecording(recordingId);
        if (recording.AudioRetiredAtUtc is { } retiredAt)
            throw new FileNotFoundException($"原始录音已在 {retiredAt.ToLocalTime():yyyy-MM-dd} 按保留期限清理，无法回放。");
        var chunks = store.GetChunks(recordingId);
        var tracks = new List<TranscriptPlaybackTrack>();
        if (recording.SegmentRecordingIds is { Count: > 0 } segments)
        {
            foreach (var segment in segments)
            {
                var segmentChunks = chunks.Where(chunk => chunk.SourceRecordingId == segment).ToArray();
                if (chunkId.HasValue && !segmentChunks.Any(chunk => chunk.Id == chunkId)) continue;
                AddTracks(store.GetRecording(segment), segmentChunks);
            }
        }
        else AddTracks(recording, chunks);
        return tracks;

        void AddTracks(Recording source, IReadOnlyList<Chunk> sourceChunks)
        {
            if (FindOriginalAudio(source) is { } path)
            {
                var start = sourceChunks.Count > 0 ? sourceChunks.Min(chunk => chunk.StartMs) : 0;
                var duration = sourceChunks.Count > 0 ? sourceChunks.Max(chunk => chunk.StartMs + chunk.DurationMs) - start : source.DurationMs;
                tracks.Add(new(path, start, duration) { CenterCaptureChannels = source.ChannelLayout == CaptureChannelLayout.LeftMicrophoneRightComputer });
            }
            else
            {
                var requested = sourceChunks.FirstOrDefault(chunk => chunk.Id == chunkId);
                var selected = sourceChunks.Where(chunk => !chunkId.HasValue || chunk.Id == chunkId
                    || requested is { Channel: not AudioChannel.Mixed } && chunk.Channel != AudioChannel.Mixed
                        && chunk.StartSample == requested.StartSample && chunk.SampleCount == requested.SampleCount).ToArray();
                if (selected.Length == 0 || selected.Any(chunk => !File.Exists(chunk.WavPath)))
                    throw new FileNotFoundException("原录音和完整的本机试听副本均不可用。请恢复对应录音后重试。");
                foreach (var interval in selected.GroupBy(chunk => (chunk.StartSample, chunk.SampleCount, chunk.SampleRate)).OrderBy(group => group.Key.StartSample))
                {
                    var first = interval.First();
                    if (interval.Count() == 1 && first.Channel == AudioChannel.Mixed)
                        tracks.Add(new(first.WavPath, first.StartMs, first.DurationMs));
                    else if (interval.Count() == 2 && interval.FirstOrDefault(chunk => chunk.Channel == AudioChannel.Microphone) is { } mic
                        && interval.FirstOrDefault(chunk => chunk.Channel == AudioChannel.Computer) is { } pc)
                        tracks.Add(new(mic.WavPath, mic.StartMs, mic.DurationMs) { CenterCaptureChannels = true, ComputerChannelPath = pc.WavPath });
                    else throw new FileNotFoundException("完整回放需要同一时段的麦克风和电脑两轨。");
                }
            }
        }
    }

    private string? FindOriginalAudio(Recording recording)
    {
        if (File.Exists(recording.SnapshotPath)) return recording.SnapshotPath;
        foreach (var source in store.GetSources(recording.Id))
        {
            try
            {
                if (SourceSnapshot.SameVersion(source, SourceSnapshot.CaptureVersion(source.Path))) return source.Path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }
}
