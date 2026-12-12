using System.Collections.Concurrent;
using System.Text.Json;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Tests;

public sealed class AudioSpeechProcessingTests : IDisposable
{
    private const int SampleRate = 16_000;
    private const string DuplicateText = "请把更新后的接口定义发给双方检查";
    private readonly string root = Path.Combine(Path.GetTempPath(), "audio-speech-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Long_quiet_runs_cross_chunk_boundaries_without_cutting_short_or_soft_turns()
    {
        var pcm = new short[36 * SampleRate];
        // Low-level, short changes in otherwise quiet or periodic sound.
        FillVariation(pcm, 10_000, 10_180, 32, 31);
        for (var i = 11 * SampleRate; i < pcm.Length; i++)
            pcm[i] = (short)(96 * Math.Sin(2 * Math.PI * 50 * i / SampleRate));
        FillVariation(pcm, 23_100, 23_210, 26, 33);
        var path = CreateWave(pcm);
        var original = File.ReadAllBytes(path);
        var paths = new AppPaths(Path.Combine(root, "data"));
        var r = new Recording(Guid.NewGuid(), "quiet", null, path, "cfg", RecordingState.Ready,
            ProcessingConfigJson: JsonSerializer.Serialize(new ProcessingConfig("", "", "", "", ChunkSeconds: 6)));

        var chunks = await new AudioService(paths, new()).PrepareAsync(r);

        Assert.Equal(6, chunks.Count);
        Assert.Equal(ChunkState.Completed, chunks[0].State);
        Assert.Equal(ChunkState.Pending, chunks[1].State);
        Assert.Equal(36_000, chunks.Max(chunk => chunk.StartMs + chunk.DurationMs));
        Assert.Equal(pcm, chunks.SelectMany(chunk => ToSamples(WavePcm.Read(chunk.WavPath).Data)).ToArray());
        Assert.Equal(original, File.ReadAllBytes(path));
        var quiet = TranscriptSpeechProjection.Build(r, chunks, []).NonSpeechRanges;
        Assert.Contains(quiet, range => range is { StartMs: 0, EndMs: > 9_000, Kind: AudioNonSpeechKind.NearSilence });
        Assert.Contains(quiet, range => range.Kind == AudioNonSpeechKind.SteadyBackground && range.StartMs < 13_000 && range.EndMs > 21_000);
        Assert.Contains(quiet, range => range.Kind == AudioNonSpeechKind.SteadyBackground && range.StartMs > 23_210 && range.EndMs == 36_000);
        Assert.DoesNotContain(quiet, range => range.StartMs < 10_180 && range.EndMs > 10_000);
        Assert.DoesNotContain(quiet, range => range.StartMs < 23_210 && range.EndMs > 23_100);

        var quietTurn = Line(chunks[1], 0, "无声处的识别", 200, 900);
        var shortTurn = Line(chunks[1], 1, "短句", 4_000, 4_180);
        var crossing = Line(chunks[1], 2, "跨越停顿的真实句子", 1000, 4320);
        var corrected = Line(chunks[1], 3, "人工核对", 500, 900) with { EditedText = "原音补录" };
        var projected = TranscriptSpeechProjection.Build(r, chunks, [quietTurn, shortTurn, crossing, corrected]);
        Assert.Equal(new[] { shortTurn.Id, crossing.Id, corrected.Id }, projected.Visible.Select(line => line.Id));
        Assert.Equal(4, projected.All.Count);
    }

    [Fact]
    public async Task Channel_preparation_preserves_independent_PCM_and_rejects_false_mixed_silence()
    {
        var left = new short[10 * SampleRate];
        FillVariation(left, 0, 10_000, 500, 31);
        var right = left.Select(sample => (short)-sample).ToArray();
        var path = CreateWave(left, right);
        var service = new AudioService(new(Path.Combine(root, "data")), new());
        var r = new Recording(Guid.NewGuid(), "stereo", null, path, "cfg", RecordingState.Ready);

        var normal = Assert.Single(await service.PrepareAsync(r));
        Assert.Equal(AudioChannel.Mixed, normal.Channel);
        Assert.Equal(ChunkState.Pending, normal.State);
        Assert.Empty(normal.NonSpeechRanges ?? []);
        Assert.Equal(left, ToSamples(WavePcm.Read(normal.WavPath).Data));

        var chunks = await service.PrepareAsync(r with
        {
            ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer, MicrophoneSelfPersonId = Guid.NewGuid()
        });
        Assert.Equal(new[] { AudioChannel.Microphone, AudioChannel.Computer }, chunks.Select(chunk => chunk.Channel));
        Assert.All(chunks, chunk => Assert.Equal((0L, 160_000L), (chunk.StartSample, chunk.SampleCount)));
        Assert.Equal(left, ToSamples(WavePcm.Read(chunks[0].WavPath).Data));
        Assert.Equal(right, ToSamples(WavePcm.Read(chunks[1].WavPath).Data));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retranscription_retries_whole_meeting_voice_matching_after_a_transient_cache_miss(bool separateChannels)
    {
        var pcm = new short[7 * SampleRate];
        FillVariation(pcm, 0, 7000, 500, 31);
        var path = CreateWave(pcm, pcm);
        var paths = new AppPaths(Path.Combine(root, "data"));
        var settings = new AppSettings { OutputDirectory = Path.Combine(root, "out") };
        var asr = new FixtureAsr { LongSpeakerTurns = true };
        var voice = new MeetingFixtureVoice(path);
        var store = new SqliteRepository(paths);
        await using var engine = new AgentEngine(paths, settings, store, new AudioService(paths, settings), asr, voice,
            enableHistoricalVoiceBackfill: true);
        await engine.InitializeAsync();
        await engine.HistoricalVoiceWork;
        var recording = InsertRecording(store, path) with { State = RecordingState.Completed,
            ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer };
        store.SaveRecording(recording);
        var old = new Chunk(Guid.NewGuid(), recording.Id, 0, "cfg", path, 0, pcm.Length, SampleRate,
            recording.ContentHash!, ChunkState.Completed);
        store.SaveChunk(old);
        var edit = Line(old, 0, "原识别稿", 100, 4500) with { EditedText = "原人工修订" };
        store.SaveUtterances([edit]);

        store.SaveRecording(recording with { AudioRetiredAtUtc = DateTimeOffset.UtcNow });
        var retired = await engine.GetTranscriptAsync(recording.Id);
        Assert.Contains("原始录音已清理", retired.Recording.RetranscriptionBlockReason);
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RetranscribeAsync(recording.Id, separateChannels));
        Assert.Equal(edit, Assert.Single(store.GetUtterances(recording.Id)));
        Assert.Empty(asr.Lanes);
        store.SaveRecording(recording);

        await engine.RetranscribeAsync(recording.Id, separateChannels);
        await WaitForRecording(store, recording.Id);
        await WaitUntil(() => store.GetUtterances(recording.Id).Count(line => line.SuggestedPersonId == voice.PersonId) >=
            (separateChannels ? 3 : 1));
        var doc = await engine.GetTranscriptAsync(recording.Id);
        AudioChannel[] lanes = separateChannels ? [AudioChannel.Microphone, AudioChannel.Computer] : [AudioChannel.Mixed];
        Assert.Equal(lanes, doc.Chunks.Select(chunk => chunk.Channel));
        Assert.Equal(lanes.Length, asr.Lanes.Count);
        Assert.DoesNotContain(doc.AllUtterances, line => line.Id == edit.Id);
        Assert.Null(doc.Recording.RetranscriptionBlockReason);
        Assert.Equal(lanes.Length, voice.Extractions.Count);
        Assert.All(voice.Extractions.Values, count => Assert.Equal(2, count));
    }

    [Theory]
    [InlineData(0.95f, true)]
    [InlineData(0.79f, false)]
    public async Task Stereo_filter_keeps_unconfirmed_speech_and_can_restore_a_confirmed_echo(
        float voiceScore, bool selfVerified)
    {
        var left = new short[7 * SampleRate];
        var right = new short[left.Length];
        FillVariation(left, 100, 3_350, 500, 27);
        FillVariation(left, 5_500, 6_300, 500, 28);
        FillVariation(right, 1_000, 2_000, 500, 29);
        FillVariation(right, 3_867, 5_317, 500, 30);
        Array.Copy(right, 3867 * 16, left, 3900 * 16, 1450 * 16);
        var path = CreateWave(left, right);
        var original = File.ReadAllBytes(path);
        var paths = new AppPaths(Path.Combine(root, "data"));
        var settings = new AppSettings { OutputDirectory = Path.Combine(root, "out"), RecordingMinimumSeconds = 0, RecordingSpeechMinimumSeconds = 0 };
        var asr = new FixtureAsr();
        var voice = new FixtureVoice(path, voiceScore);
        var store = new SqliteRepository(paths);
        var followUps = new FollowUpRepository(Path.Combine(paths.DataRoot, "assistant.db"), readOnly: false);
        followUps.Write(session => { session.SaveSettings(new() { SelfPersonId = voice.PersonId }); return true; });
        await using var engine = new AgentEngine(paths, settings, store, new AudioService(paths, settings), asr, voice);
        await engine.InitializeAsync();
        var recording = InsertRecording(store, path);
        await engine.ConfigureMicrophoneFilterAsync(recording.Id, enabled: true, confirmLeftMicRightComputer: true);
        await engine.EnqueueAsync([recording.Id]);

        await WaitForRecording(store, recording.Id);

        Assert.Equal(2, asr.Lanes.Count);
        Assert.Contains(AudioChannel.Microphone, asr.Lanes);
        Assert.Contains(AudioChannel.Computer, asr.Lanes);
        var document = await engine.GetTranscriptAsync(recording.Id);
        Assert.Equal(7_000, document.Recording.DurationMs);
        Assert.Equal(5, document.AllUtterances.Count);
        Assert.True(document.MicrophoneFilterApplied);
        long?[] expected = [100, 1000, 3867, 5500];
        Assert.Equal(expected, document.Utterances.Select(line => line.StartMs));
        Assert.Equal(expected, store.GetRecordingTranscriptSnapshots().Single().Utterances.Select(line => line.StartMs));
        Assert.Equal(2, document.Attempts!.Count);
        Assert.All(document.Attempts, attempt => Assert.True(File.Exists(attempt.RawResponsePath)));
        Assert.Equal(original, File.ReadAllBytes(path));

        var microphoneEcho = Assert.Single(document.AllUtterances, line => line.StartMs == 3900);
        var computerEcho = Assert.Single(document.AllUtterances, line => line.StartMs == 3867);
        Assert.Equal(computerEcho.Id, microphoneEcho.ConfirmedEchoOfUtteranceId);
        Assert.NotNull(computerEcho.RecognitionWarning);
        Assert.Equal(MicrophoneReviewState.Hidden, document.MicrophoneReview[microphoneEcho.Id]);
        Assert.Equal(selfVerified ? 1 : 2, document.MicrophoneReview.Values.Count(state => state == MicrophoneReviewState.Unconfirmed));
        await engine.RefreshExportsAsync(recording.Id);
        var markdown = Assert.Single(Directory.GetFiles(settings.OutputDirectory, "原始转写稿.md", SearchOption.AllDirectories));
        Assert.All(document.Utterances, line => Assert.Contains(line.DisplayText, File.ReadAllText(markdown)));
        var manual = Path.Combine(root, "share.json");
        await engine.ExportAsync(recording.Id, ExportFormat.Json, manual);
        using var archive = JsonDocument.Parse(File.ReadAllText(manual));
        Assert.Equal(expected, archive.RootElement.GetProperty("Utterances").EnumerateArray()
            .Select(line => (long?)line.GetProperty("StartMs").GetInt64()));
        await engine.RestoreMicrophoneSpeechAsync(recording.Id, microphoneEcho.Id);
        await engine.RematchAsync(recording.Id);
        Assert.Contains((await engine.GetTranscriptAsync(recording.Id)).Utterances, line => line.Id == microphoneEcho.Id);
        Assert.Contains(store.GetRecordingTranscriptSnapshots().Single().Utterances, line => line.Id == microphoneEcho.Id);
        Assert.Empty(Directory.GetDirectories(settings.OutputDirectory, "原始响应", SearchOption.AllDirectories));
        // After transcription the switch only changes the display policy: no new requests are sent.
        await engine.ConfigureMicrophoneFilterAsync(recording.Id, enabled: false, confirmLeftMicRightComputer: true);
        var unfiltered = await engine.GetTranscriptAsync(recording.Id);
        Assert.False(unfiltered.MicrophoneFilterApplied);
        Assert.Contains("已关闭本场麦克风过滤", unfiltered.SpeechProcessingNote);
        Assert.Equal(2, asr.Lanes.Count);
        await engine.ConfigureMicrophoneFilterAsync(recording.Id, enabled: true, confirmLeftMicRightComputer: true);
        Assert.Equal(2, asr.Lanes.Count);
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(.30f, false, false)]
    [InlineData(.29f, false, true)]
    [InlineData(.55f, true, true)]
    public void Microphone_filter_requires_positive_evidence_for_each_hidden_turn(float? selfScore, bool verifiedOther, bool hidden)
    {
        var recording = new Recording(Guid.NewGuid(), "stereo", null, null, "cfg", RecordingState.Completed);
        var self = Guid.NewGuid();
        var microphone = new Chunk(Guid.NewGuid(), recording.Id, 0, "cfg", "", 0, 160_000, SampleRate, "", ChunkState.Completed)
            { Channel = AudioChannel.Microphone, MicrophoneSelfPersonId = self };
        var computer = microphone with { Id = Guid.NewGuid(), Channel = AudioChannel.Computer };
        var other = Guid.NewGuid();
        var turn = Line(microphone, 0, "麦克风发言", 0, 4000) with
            { SuggestedPersonId = other, VerifiedMicrophonePersonId = verifiedOther ? other : null, MicrophoneSelfScore = selfScore };
        var splitSelf = Line(microphone, 1, "本人被拆成另一个说话人", 4500, 9000) with { RawSpeakerId = "2" };
        var projection = TranscriptSpeechProjection.Build(recording, [microphone, computer], [turn, splitSelf]);
        Assert.Equal(hidden ? MicrophoneReviewState.Hidden : MicrophoneReviewState.Unconfirmed, projection.MicrophoneReview[turn.Id]);
        Assert.Equal(MicrophoneReviewState.Unconfirmed, projection.MicrophoneReview[splitSelf.Id]);
        Assert.Contains(splitSelf, projection.Visible);
        var overlap = turn with { IsOverlapping = true };
        Assert.Contains(overlap, TranscriptSpeechProjection.Build(recording, [microphone, computer], [overlap]).Visible);
    }

    [Theory]
    [InlineData(0, 500, false)]
    [InlineData(0, 3500, true)]
    [InlineData(60_000, 64_000, false)]
    public void Low_scope_score_retains_short_overlapping_and_unscored_turns(long start, long end, bool simultaneous)
    {
        var self = Guid.NewGuid();
        var recording = new Recording(Guid.NewGuid(), "stereo", null, null, "cfg", RecordingState.Completed);
        var mic = new Chunk(Guid.NewGuid(), recording.Id, 0, "cfg", "", 0, 80 * SampleRate, SampleRate, "", ChunkState.Completed)
            { Channel = AudioChannel.Microphone, MicrophoneSelfPersonId = self };
        var pc = mic with { Id = Guid.NewGuid(), Channel = AudioChannel.Computer };
        var turn = Line(mic, 0, "本人发言", start, end) with { MicrophoneSelfScore = .1f };
        var context = Line(mic, 1, "同分片其余发言", start == 0 ? end : 0, start == 0 ? 10_000 : start);
        Utterance[] lines = simultaneous ? [turn, context, Line(pc, 0, "电脑说话", 100, 1000)] : [turn, context];
        var view = TranscriptSpeechProjection.Build(recording, [mic, pc], lines);
        Assert.Contains(turn, view.Visible);
        Assert.Equal(MicrophoneReviewState.Unconfirmed, view.MicrophoneReview[turn.Id]);
        Assert.Null(view.MicrophoneFilterSafetyReason);
    }

    [Theory]
    [InlineData(8000, false)]
    [InlineData(7999, true)]
    public void Microphone_filter_bypasses_entire_session_above_half_of_voiced_time(long retainedEnd, bool bypass)
    {
        var recording = new Recording(Guid.NewGuid(), "stereo", null, null, "cfg", RecordingState.Completed);
        var mic = new Chunk(Guid.NewGuid(), recording.Id, 0, "cfg", "", 0, 10 * SampleRate, SampleRate, "", ChunkState.Completed)
            { Channel = AudioChannel.Microphone, MicrophoneSelfPersonId = Guid.NewGuid() };
        var pc = mic with { Id = Guid.NewGuid(), Channel = AudioChannel.Computer };
        var remote = Line(pc, 0, "电脑发言", 3000, 4000);
        var echo = Line(mic, 1, "电脑发言", 3000, 4000) with { ConfirmedEchoOfUtteranceId = remote.Id };
        var low = Line(mic, 0, "低分发言", 0, 3000) with { MicrophoneSelfScore = .1f };
        var retained = Line(mic, 2, "待确认发言", 4000, retainedEnd);
        var duplicateTime = Line(mic, 3, "另一行", 4000, 4001);
        var view = TranscriptSpeechProjection.Build(recording, [mic, pc], [low, echo, retained, duplicateTime, remote]);
        Assert.Equal(bypass, view.Visible.Contains(echo));
        Assert.Equal(bypass, view.Visible.Contains(low));
        Assert.Equal(!bypass, view.MicrophoneFilterApplied);
        if (bypass) Assert.Contains("超过一半", view.Note);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Capture_archive_waits_for_both_lanes_and_keeps_private_provider_payloads_local(bool computerFails)
    {
        var left = new short[7 * SampleRate];
        var right = new short[left.Length];
        FillVariation(left, 0, 7000, 500, 41);
        FillVariation(right, 0, 7000, 500, 42);
        var path = CreateWave(left, right);
        var paths = new AppPaths(Path.Combine(root, "data"));
        var settings = new AppSettings { OutputDirectory = Path.Combine(root, "out"), RecordingMinimumSeconds = 0, RecordingSpeechMinimumSeconds = 0 };
        var asr = new FixtureAsr
        {
            ComputerHold = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ComputerFails = computerFails,
            SharedSentence = true
        };
        var voice = new FixtureVoice(path, 0.95f);
        var store = new SqliteRepository(paths);
        var followUps = new FollowUpRepository(Path.Combine(paths.DataRoot, "assistant.db"), readOnly: false);
        followUps.Write(session => { session.SaveSettings(new() { SelfPersonId = voice.PersonId }); return true; });
        await using var engine = new AgentEngine(paths, settings, store, new AudioService(paths, settings), asr, voice);
        await engine.InitializeAsync();
        var capture = new CaptureMetadata(Path.Combine(root, "capture"), "本机会议", DateTimeOffset.UtcNow.AddSeconds(-7),
            DateTimeOffset.UtcNow, false);
        Directory.CreateDirectory(capture.ResultsDirectory);
        var recording = InsertRecording(store, path, capture);
        await engine.ConfigureMicrophoneFilterAsync(recording.Id, enabled: true, confirmLeftMicRightComputer: true);
        await engine.EnqueueAsync([recording.Id]);
        try
        {
            await WaitUntil(() => store.GetChunks(recording.Id).Any(chunk =>
                chunk.Channel == AudioChannel.Microphone && chunk.State == ChunkState.Completed));
            var inFlight = await engine.GetTranscriptAsync(recording.Id);
            Assert.Contains(inFlight.AllUtterances, line => line.OriginalText.Contains("PRIVATE_NEARBY_WORDS", StringComparison.Ordinal));
            Assert.Contains("本机核对", inFlight.SpeechProcessingNote);
            var raw = Assert.Single(inFlight.Attempts!, attempt => attempt.State == AttemptState.Completed).RawResponsePath!;
            Assert.True(PathPolicy.IsWithin(raw, paths.ResponsesDirectory));
            Assert.Contains("PRIVATE_NEARBY_WORDS", File.ReadAllText(raw));
            await engine.RefreshExportsAsync(recording.Id);
            Assert.Empty(Directory.EnumerateFiles(capture.ResultsDirectory, "*", SearchOption.AllDirectories));
        }
        finally { asr.ComputerHold.TrySetResult(); }

        await WaitForRecording(store, recording.Id, computerFails ? RecordingState.Partial : RecordingState.Completed);
        await engine.RefreshExportsAsync(recording.Id);
        Assert.False(Directory.Exists(settings.OutputDirectory));
        if (computerFails)
        {
            Assert.Empty(Directory.EnumerateFiles(capture.ResultsDirectory, "*", SearchOption.AllDirectories));
            var partial = await engine.GetTranscriptAsync(recording.Id);
            Assert.Contains(partial.AllUtterances, line => line.OriginalText.Contains("PRIVATE_NEARBY_WORDS", StringComparison.Ordinal));
            return;
        }

        var finished = await engine.GetTranscriptAsync(recording.Id);
        Assert.True(finished.MicrophoneFilterApplied);
        Assert.Contains(finished.Utterances, line => line.OriginalSentenceText?.Contains("PRIVATE_NEARBY_WORDS", StringComparison.Ordinal) == true);
        var files = Directory.GetFiles(capture.ResultsDirectory, "*", SearchOption.AllDirectories);
        Assert.EndsWith("原始转写稿.md", Assert.Single(files));
        var exported = new List<string>(files);
        foreach (var format in new[] { ExportFormat.Json, ExportFormat.Txt, ExportFormat.Srt })
        {
            var share = Path.Combine(root, $"private-check.{format}");
            await engine.ExportAsync(recording.Id, format, share);
            exported.Add(share);
        }
        foreach (var file in exported)
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("PRIVATE_NEARBY_WORDS", text);
            Assert.DoesNotContain("RawResponsePath", text);
        }
        Assert.Empty(Directory.GetDirectories(capture.ResultsDirectory, "原始响应", SearchOption.AllDirectories));
        Assert.All(finished.Attempts!, attempt => Assert.True(File.Exists(attempt.RawResponsePath)));
    }

    [Theory]
    [InlineData(false, false, "声道来源未确认")]
    [InlineData(true, false, "尚未在")]
    [InlineData(true, true, "未提供可分离的双声道")]
    public async Task Unproven_inputs_and_mono_queue_one_normal_mixed_request(bool confirmed, bool selectedSelf, string reason)
    {
        var left = new short[7 * SampleRate];
        FillVariation(left, 0, 7_000, 500, 27);
        var path = CreateWave(left, selectedSelf ? null : left);
        var paths = new AppPaths(Path.Combine(root, "data"));
        var settings = new AppSettings { OutputDirectory = Path.Combine(root, "out"), RecordingMinimumSeconds = 0, RecordingSpeechMinimumSeconds = 0 };
        var asr = new FixtureAsr();
        var voice = new FixtureVoice(path, 0.95f);
        var store = new SqliteRepository(paths);
        if (selectedSelf)
        {
            var followUps = new FollowUpRepository(Path.Combine(paths.DataRoot, "assistant.db"), readOnly: false);
            followUps.Write(session => { session.SaveSettings(new() { SelfPersonId = voice.PersonId }); return true; });
        }
        await using var engine = new AgentEngine(paths, settings, store, new AudioService(paths, settings), asr, voice);
        await engine.InitializeAsync();
        var recording = InsertRecording(store, path);
        await engine.ConfigureMicrophoneFilterAsync(recording.Id, enabled: true, confirmLeftMicRightComputer: confirmed);
        await engine.EnqueueAsync([recording.Id]);

        await WaitForRecording(store, recording.Id);

        var document = await engine.GetTranscriptAsync(recording.Id);
        Assert.Equal(AudioChannel.Mixed, Assert.Single(asr.Lanes));
        Assert.False(document.MicrophoneFilterApplied);
        Assert.Contains(reason, document.SpeechProcessingNote);
        Assert.Single(document.Utterances);
    }

    [Fact]
    public async Task Identical_words_and_timestamps_with_distinct_waveforms_are_not_echo_evidence()
    {
        var left = new short[3 * SampleRate];
        var right = new short[left.Length];
        FillVariation(left, 500, 2_000, 500, 27);
        FillVariation(right, 500, 2_000, 500, 28);
        var path = CreateWave(left, right);
        var r = new Recording(Guid.NewGuid(), "stereo", null, path, "cfg", RecordingState.Ready)
        {
            ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer, MicrophoneSelfPersonId = Guid.NewGuid()
        };
        var chunks = await new AudioService(new(Path.Combine(root, "data")), new()).PrepareAsync(r);

        var leftLine = Line(chunks[0], 0, DuplicateText, 500, 2000);
        var rightLine = Line(chunks[1], 0, DuplicateText, 500, 2000);
        Assert.Empty(StereoEchoEvidence.Find(chunks[0], chunks[1], [leftLine], [rightLine], CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Weak_playback_copy_with_different_words_and_a_longer_computer_turn_is_recognized(bool colorPlayback)
    {
        var (microphone, computer) = WeakPlaybackCopy(colorPlayback: colorPlayback);
        var (mic, pc) = await PreparePair(microphone, computer);
        var weak = Line(mic, 0, "复DR的时间是十一月三十号", 509, 4509);
        var full = Line(pc, 0, "负DR的时间是十一月三十号，然后还有之前的作业。", 500, 6500);
        var verified = new HashSet<Guid>();
        var possible = new Dictionary<Guid, Guid>();
        var match = Assert.Single(StereoEchoEvidence.Find(mic, pc, [weak], [full], CancellationToken.None, verified, possibleEchoes: possible));
        Assert.Equal(weak.Id, match.Key);
        Assert.Equal(full.Id, match.Value);
        Assert.Equal(weak.Id, Assert.Single(verified));
        Assert.Empty(possible);

        Assert.Empty(StereoEchoEvidence.Find(mic with { Channel = AudioChannel.Mixed }, pc,
            [weak], [full], CancellationToken.None));
        Assert.Empty(StereoEchoEvidence.Find(pc, mic, [full], [weak], CancellationToken.None));
    }

    [Theory]
    [InlineData(false, 1925, false)]
    [InlineData(true, 1925, false)]
    [InlineData(false, 4300, false)]
    [InlineData(false, 1925, true)]
    public async Task Weak_playback_copy_preserves_a_brief_local_interjection(bool identicalTranscript, int replyStartMs, bool colorPlayback)
    {
        var (microphone, computer) = WeakPlaybackCopy(replyStartMs, colorPlayback);
        var (mic, pc) = await PreparePair(microphone, computer);
        var weak = Line(mic, 0, DuplicateText, 509, 4509);
        var full = identicalTranscript
            ? Line(pc, 0, DuplicateText, 500, 4500)
            : Line(pc, 0, DuplicateText + "，然后继续核对后面的材料", 500, 6500);
        var possible = new Dictionary<Guid, Guid>();
        Assert.Empty(StereoEchoEvidence.Find(mic, pc, [weak], [full], CancellationToken.None, possibleEchoes: possible));
        Assert.Equal(KeyValuePair.Create(weak.Id, full.Id), Assert.Single(possible));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Quiet_microphone_without_verifiable_playback_is_preserved(bool belowNoiseFloor)
    {
        var (microphone, computer) = WeakPlaybackCopy();
        if (belowNoiseFloor)
        {
            for (var i = 0; i < microphone.Length; i++)
                microphone[i] = (short)Math.Sign(microphone[i]);
        }
        else
        {
            Array.Clear(microphone);
            FillVariation(microphone, 509, 4509, 240, 17);
        }
        var (mic, pc) = await PreparePair(microphone, computer);
        var weak = Line(mic, 0, DuplicateText, 509, 4509);
        var full = Line(pc, 0, DuplicateText + "，检查完成之后再继续", 500, 6500);
        var possible = new Dictionary<Guid, Guid>();
        Assert.Empty(StereoEchoEvidence.Find(mic, pc, [weak], [full], CancellationToken.None, possibleEchoes: possible));
        Assert.Empty(possible);
    }

    [Fact]
    public void Verified_weak_echo_is_reversible_without_a_voice_profile_and_respects_manual_actions()
    {
        var recording = new Recording(Guid.NewGuid(), "stereo", null, null, "cfg", RecordingState.Completed);
        var mic = new Chunk(Guid.NewGuid(), recording.Id, 0, "cfg", "", 0, 9 * SampleRate, SampleRate, "", ChunkState.Completed)
            { Channel = AudioChannel.Microphone };
        var pc = mic with { Id = Guid.NewGuid(), Channel = AudioChannel.Computer };
        var full = Line(pc, 0, DuplicateText + "，请继续核对。", 500, 6500);
        var weak = Line(mic, 0, DuplicateText, 509, 4509) with
            { IsVerifiedWeakEcho = true, ConfirmedEchoOfUtteranceId = full.Id };
        var normal = TranscriptSpeechProjection.Build(recording, [mic, pc], [weak, full]);
        Assert.Equal(full, Assert.Single(normal.Visible));
        Assert.Contains(weak, normal.All);
        Assert.Equal(MicrophoneReviewState.Hidden, normal.MicrophoneReview[weak.Id]);

        foreach (var protectedTurn in new[]
        {
            weak with { MicrophoneFilterRestored = true }, weak with { ManualPersonId = Guid.NewGuid() },
            weak with { EditedText = "我听到有人补充" }, weak with { IsLocked = true },
            weak with { ExplicitlyClearedIdentity = true }, weak with { ConfirmedEchoOfUtteranceId = Guid.NewGuid() }
        })
            Assert.Contains(protectedTurn, TranscriptSpeechProjection.Build(recording, [mic, pc], [protectedTurn, full]).Visible);

        Assert.Contains(weak, TranscriptSpeechProjection.Build(recording with { MicrophoneSelfOnlyRequested = false },
            [mic, pc], [weak, full]).Visible);
        Assert.Contains(weak, TranscriptSpeechProjection.Build(recording, [mic, pc with { State = ChunkState.Pending }],
            [weak, full]).Visible);
    }

    [Fact]
    public void Possible_playback_with_local_residual_survives_an_other_person_voice_match()
    {
        var self = Guid.NewGuid();
        var other = Guid.NewGuid();
        var recording = new Recording(Guid.NewGuid(), "stereo", null, null, "cfg", RecordingState.Completed);
        var mic = new Chunk(Guid.NewGuid(), recording.Id, 0, "cfg", "", 0, 12 * SampleRate, SampleRate, "", ChunkState.Completed)
            { Channel = AudioChannel.Microphone, MicrophoneSelfPersonId = self };
        var pc = mic with { Id = Guid.NewGuid(), Channel = AudioChannel.Computer };
        var remote = Line(pc, 0, DuplicateText + "，然后核对会议安排。", 0, 4200);
        var matched = Line(mic, 0, DuplicateText, 10, 3010) with
            { VerifiedMicrophonePersonId = other, SuggestedPersonId = other, MicrophoneSelfScore = .55f };
        var retained = Line(mic, 1, "稍后再补发一版", 5000, 11500);
        TranscriptSpeechView Project(Utterance turn) => TranscriptSpeechProjection.Build(recording, [mic, pc], [turn, remote, retained]);

        // Control: this same voice match is normally hidden and does not trip the 50% safeguard.
        var control = Project(matched);
        Assert.Equal(MicrophoneReviewState.Hidden, control.MicrophoneReview[matched.Id]);
        Assert.Null(control.MicrophoneFilterSafetyReason);
        var possible = matched with { PossibleStereoEchoOfUtteranceId = remote.Id };
        var view = Project(possible);
        Assert.Contains(possible, view.Visible);
        Assert.Contains(remote, view.Visible);
        Assert.Null(view.MicrophoneFilterSafetyReason);
    }

    [Fact]
    public void Majority_safety_bypass_preserves_unverified_turns_but_keeps_verified_weak_echo_folded()
    {
        var recording = new Recording(Guid.NewGuid(), "stereo", null, null, "cfg", RecordingState.Completed);
        var mic = new Chunk(Guid.NewGuid(), recording.Id, 0, "cfg", "", 0, 10 * SampleRate, SampleRate, "", ChunkState.Completed)
            { Channel = AudioChannel.Microphone, MicrophoneSelfPersonId = Guid.NewGuid() };
        var pc = mic with { Id = Guid.NewGuid(), Channel = AudioChannel.Computer };
        var remote = Line(pc, 0, DuplicateText + "，继续检查", 0, 4500);
        var duplicate = Line(mic, 0, DuplicateText, 0, 3500) with
            { IsVerifiedWeakEcho = true, ConfirmedEchoOfUtteranceId = remote.Id };
        var uncertain = Line(mic, 1, "麦克风内另一句可能是本人", 5000, 9000) with { MicrophoneSelfScore = .1f };
        var retained = Line(mic, 2, "好", 9000, 9500);
        var result = TranscriptSpeechProjection.Build(recording, [mic, pc], [remote, duplicate, uncertain, retained]);
        Assert.Contains(uncertain, result.Visible);
        Assert.Contains(retained, result.Visible);
        Assert.Contains(remote, result.Visible);
        Assert.DoesNotContain(duplicate, result.Visible);
        Assert.Contains(duplicate, result.All);
        Assert.NotNull(result.MicrophoneFilterSafetyReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Local_recheck_of_an_archived_pair_updates_visibility_without_retranscribing(bool containsLocalReply)
    {
        var (microphone, computer) = WeakPlaybackCopy(containsLocalReply ? 1925 : null);
        var path = CreateWave(microphone, computer);
        var original = File.ReadAllBytes(path);
        var paths = new AppPaths(Path.Combine(root, "data"));
        var settings = new AppSettings { OutputDirectory = Path.Combine(root, "out") };
        var audio = new AudioService(paths, settings);
        var store = new SqliteRepository(paths);
        var asr = new FixtureAsr();
        await using var engine = new AgentEngine(paths, settings, store, audio, asr, new FixtureVoice(path, .9f));
        engine.Pause(); // The archived fixture supplies settled chunks; the live queue must not prepare it again.
        await engine.InitializeAsync();
        var recording = InsertRecording(store, path) with
            { ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer, RetranscribeWithSeparateChannels = true,
                State = RecordingState.Completed };
        var chunks = (await audio.PrepareAsync(recording)).Select(chunk => chunk with { State = ChunkState.Completed }).ToArray();
        store.SavePreparedChunks(recording, chunks);
        var mic = chunks.Single(chunk => chunk.Channel == AudioChannel.Microphone);
        var pc = chunks.Single(chunk => chunk.Channel == AudioChannel.Computer);
        var weak = Line(mic, 0, DuplicateText, 509, 4509);
        var full = Line(pc, 0, DuplicateText + "，请继续核对。", 500, 6500);
        store.SaveUtterances([weak, full]);
        Assert.Equal(2, (await engine.GetTranscriptAsync(recording.Id)).Utterances.Count);

        var result = await engine.RecheckStereoEchoAsync(recording.Id);
        Assert.Equal((1, 0, containsLocalReply ? 0 : 1, containsLocalReply ? 1 : 0),
            (result.CheckedPairs, result.UnavailablePairs, result.ConfirmedLines, result.PossibleLines));
        var document = await engine.GetTranscriptAsync(recording.Id);
        Assert.Equal(2, document.AllUtterances.Count);
        Guid[] visible = containsLocalReply ? [full.Id, weak.Id] : [full.Id];
        Assert.Equal(visible, document.Utterances.Select(line => line.Id));
        Assert.Equal(visible, store.GetRecordingTranscriptSnapshots().Single().Utterances.Select(line => line.Id));
        var persisted = Assert.Single(store.GetUtterances(recording.Id), line => line.Id == weak.Id);
        Assert.Equal(containsLocalReply
            ? weak with { PossibleStereoEchoOfUtteranceId = full.Id }
            : weak with { ConfirmedEchoOfUtteranceId = full.Id, IsVerifiedWeakEcho = true }, persisted);
        Assert.Equal(result, await engine.RecheckStereoEchoAsync(recording.Id));

        // Restore is a no-op for an already visible suggestion.
        await engine.RestoreMicrophoneSpeechAsync(recording.Id, weak.Id);
        await engine.RecheckStereoEchoAsync(recording.Id);
        Assert.Contains((await engine.GetTranscriptAsync(recording.Id)).Utterances, line => line.Id == weak.Id);
        var afterRestore = persisted with { MicrophoneFilterRestored = !containsLocalReply };
        Assert.Contains(afterRestore, store.GetUtterances(recording.Id));
        if (containsLocalReply)
            afterRestore = await VerifyManualEchoReview(engine, store, recording.Id, weak, full);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(asr.Lanes);

        // A damaged cached lane cannot supersede the evidence saved by a good run.
        File.WriteAllBytes(mic.WavPath, [0]);
        var unavailable = await engine.RecheckStereoEchoAsync(recording.Id);
        Assert.Equal((0, 1), (unavailable.CheckedPairs, unavailable.UnavailablePairs));
        Assert.Contains(afterRestore, store.GetUtterances(recording.Id));
    }

    private static async Task<Utterance> VerifyManualEchoReview(AgentEngine engine, SqliteRepository store,
        Guid recordingId, Utterance microphone, Utterance computer)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.ConfirmPossibleStereoEchoAsync(recordingId, computer.Id, microphone.Id));
        store.UpdateUtteranceText(microphone.Id, "试听核对过的本地插话");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            engine.ConfirmPossibleStereoEchoAsync(recordingId, microphone.Id, computer.Id));
        Assert.Contains((await engine.GetTranscriptAsync(recordingId)).Utterances,
            line => line.Id == microphone.Id && line.EditedText == "试听核对过的本地插话");
        store.UpdateUtteranceText(microphone.Id, null);

        await engine.ConfirmPossibleStereoEchoAsync(recordingId, microphone.Id, computer.Id);
        await engine.RecheckStereoEchoAsync(recordingId);
        var reviewed = await engine.GetTranscriptAsync(recordingId);
        Assert.Equal(computer.Id, Assert.Single(reviewed.Utterances).Id);
        Assert.Contains(microphone.Id, reviewed.AllUtterances.Select(line => line.Id));
        var raw = store.GetUtterances(recordingId);
        Assert.Contains(computer, raw);
        Assert.Contains(raw, line => line.Id == microphone.Id && line.ManualEchoOfUtteranceId == computer.Id
            && !line.IsVerifiedWeakEcho && !line.ConfirmedEchoOfUtteranceId.HasValue);

        await engine.RestoreMicrophoneSpeechAsync(recordingId, microphone.Id);
        await engine.RecheckStereoEchoAsync(recordingId);
        Assert.Contains((await engine.GetTranscriptAsync(recordingId)).Utterances, line => line.Id == microphone.Id);
        return Assert.Single(store.GetUtterances(recordingId), line => line.Id == microphone.Id && line.MicrophoneFilterRestored);
    }

    private static (short[] Microphone, short[] Computer) WeakPlaybackCopy(int? replyStartMs = null, bool colorPlayback = false)
    {
        var computer = new short[7 * SampleRate];
        var microphone = new short[computer.Length];
        FillVariation(computer, 500, 6500, 10000, 93);
        // Shape the signal into bursts and copy it to the microphone with a 9 ms delay and 29 dB loss.
        for (var i = 500 * 16; i < 6500 * 16; i++)
        {
            var envelope = 0.65 + 0.35 * Math.Sin(2 * Math.PI * i / (0.23 * SampleRate));
            computer[i] = (short)(envelope * computer[i]);
            var received = colorPlayback ? .52 * computer[i] - .44 * computer[i - 2] + .40 * computer[i - 5] : computer[i];
            microphone[i + 9 * 16] = (short)(received / 28);
        }
        if (replyStartMs is { } start)
        {
            // A quiet 180 ms voiced response between the old lag probes or near the end.
            const int replySamples = SampleRate * 180 / 1000;
            for (var i = 0; i < replySamples; i++)
            {
                var envelope = Math.Sin(Math.PI * i / replySamples);
                var phase = 2 * Math.PI * 177 * i / SampleRate;
                microphone[start * 16 + i] += (short)(envelope * (330 * Math.Sin(phase) + 110 * Math.Sin(phase * 2)));
            }
        }
        return (microphone, computer);
    }

    private async Task<(Chunk Mic, Chunk Pc)> PreparePair(short[] microphone, short[] computer)
    {
        var recording = new Recording(Guid.NewGuid(), "stereo", null, CreateWave(microphone, computer), "cfg", RecordingState.Ready)
        {
            ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer,
            RetranscribeWithSeparateChannels = true
        };
        var chunks = await new AudioService(new(Path.Combine(root, "data")), new()).PrepareAsync(recording);
        return (chunks.Single(c => c.Channel == AudioChannel.Microphone), chunks.Single(c => c.Channel == AudioChannel.Computer));
    }

    private string CreateWave(short[] left, short[]? right = null)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".wav");
        var samples = right is null ? left : left.Zip(right).SelectMany(pair => new[] { pair.First, pair.Second }).ToArray();
        var data = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, data, 0, data.Length);
        WavePcm.Write(path, new(SampleRate, right is null ? 1 : 2, 16, data));
        return path;
    }

    private static short[] ToSamples(byte[] data)
    {
        var samples = new short[data.Length / 2];
        Buffer.BlockCopy(data, 0, samples, 0, data.Length);
        return samples;
    }

    private static void FillVariation(short[] data, int startMs, int endMs, int amplitude, int seed)
    {
        var random = new Random(seed);
        for (var i = 16 * startMs; i < 16 * endMs; i++)
            data[i] += (short)random.Next(-amplitude, amplitude + 1);
    }

    private static Utterance Line(Chunk chunk, int index, string text, long from, long until) =>
        new(Guid.NewGuid(), chunk.RecordingId, chunk.Id, index, text, null, "0", chunk.StartMs + from, chunk.StartMs + until, from, until);

    private static Recording InsertRecording(SqliteRepository store, string path, CaptureMetadata? capture = null)
    {
        var source = SourceSnapshot.CaptureVersion(path, true);
        return store.SaveRecording(new(Guid.NewGuid(), "offline fixture", source.Sha256, path, "cfg", RecordingState.Ready) { Capture = capture }, source);
    }

    private static Task WaitForRecording(SqliteRepository store, Guid id, RecordingState expected = RecordingState.Completed) =>
        WaitUntil(() =>
        {
            var recording = store.GetRecording(id);
            if (recording.State == expected) return true;
            if (recording.State is RecordingState.Failed or RecordingState.Partial or RecordingState.Uncertain)
                throw new InvalidOperationException(recording.Error);
            return false;
        });

    private static async Task WaitUntil(Func<bool> ready)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until)
        {
            if (ready()) return;
            await Task.Delay(40);
        }
        Assert.Fail("Fixture recording did not complete before timeout.");
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class FixtureAsr : IAsrClient
    {
        public ConcurrentBag<AudioChannel> Lanes { get; } = [];
        public TaskCompletionSource? ComputerHold { get; init; }
        public bool ComputerFails { get; init; }
        public bool SharedSentence { get; init; }
        public bool LongSpeakerTurns { get; init; }
        public async Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default)
        {
            var lane = request.Chunk.Channel;
            Lanes.Add(lane);
            if (lane == AudioChannel.Computer)
            {
                if (ComputerHold is { } hold) await hold.Task.WaitAsync(ct);
                if (ComputerFails) return new AsrResponse(404, """{"message":"fixture failed"}""");
            }
            var sentences = lane switch
            {
                AudioChannel.Microphone => new[]
                {
                    Sentence("本人清晰发言", 100, 3350, 0),
                    Sentence(DuplicateText, 3900, 5350, 0),
                    Sentence("旁人插话", SharedSentence ? 3350 : 5500, SharedSentence ? 6350 : 6300, 1)
                },
                AudioChannel.Computer => new[] { Sentence("远端单独说话", 1000, LongSpeakerTurns ? 3700 : 2000, 0), Sentence(DuplicateText, 3867, 5317, 1, 0.4) },
                _ => new[] { Sentence("普通混合转写", 1000, LongSpeakerTurns ? 4600 : 2000, 0) }
            };
            if (lane == AudioChannel.Microphone && SharedSentence)
                sentences = [sentences[0], sentences[2], new
                {
                    text = "本人补充，PRIVATE_NEARBY_WORDS。",
                    words = new[]
                    {
                        Sentence("本人补充", 6350, 6600, 0),
                        Sentence("PRIVATE_NEARBY_WORDS", 6650, 6900, 1)
                    }
                }];
            return new AsrResponse(200, JsonSerializer.Serialize(new { output = new { sentences } }));
        }

        private static object Sentence(string text, int begin_time, int end_time, int speaker_id, double? confidence = null) =>
            new { text, begin_time, end_time, speaker_id, confidence };
    }

    private sealed class MeetingFixtureVoice(string samplePath) : FixtureVoice(samplePath, .9f), IMeetingVoiceService
    {
        public ConcurrentDictionary<Guid, int> Extractions { get; } = new();
        public string EmbeddingVersion => "meeting-fixture";

        public Task<IReadOnlyList<VoiceScopeEmbedding>> ExtractChunkEmbeddingsAsync(IReadOnlyList<VoiceMatchRequest> requests,
            CancellationToken ct = default)
        {
            var count = Extractions.AddOrUpdate(requests[0].ChunkId, 1, (_, attempts) => attempts + 1);
            return Task.FromResult<IReadOnlyList<VoiceScopeEmbedding>>(count == 1 ? [] : requests
                .Select(request => new VoiceScopeEmbedding(request.SpeakerScopeKey, request.ChunkId, [1, 0])).ToArray());
        }

        public Task<IReadOnlyList<VoiceClusterMatch>> MatchCachedMeetingAsync(IReadOnlyList<VoiceScopeEmbedding> scopes,
            CancellationToken ct = default) => Task.FromResult<IReadOnlyList<VoiceClusterMatch>>(scopes.Select(scope =>
            new VoiceClusterMatch(scope.SpeakerScopeKey, scope.SpeakerScopeKey,
                new VoiceMatchResult(scope.Embedding is null ? null : PersonId, .9f, .5f, "offline fixture"))).ToArray());
    }

    private class FixtureVoice(string samplePath, float score) : IVoiceService
    {
        public Guid PersonId { get; } = Guid.NewGuid();
        private readonly Guid other = Guid.NewGuid();
        public Task<VoiceStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(new VoiceStatus(true, "offline", "fake-camp"));
        public Task<VoiceMatchResult> MatchAsync(VoiceMatchRequest request, CancellationToken ct = default) =>
            Task.FromResult(request.Ranges.Any(range => range.StartMs == 100)
                ? new VoiceMatchResult(PersonId, score, null, "offline fixture")
                : request.Ranges.Any(range => range.StartMs == 3350)
                    ? new VoiceMatchResult(other, .94f, .55f, "offline fixture") { MicrophoneSelfScore = .55f }
                    : new VoiceMatchResult(null, null, null, "unknown"));
        public Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PersonProfile>>([new(PersonId, "本人", 1, "fake-camp"), new(other, "旁人", 1, "fake-camp")]);
        public Task<IReadOnlyList<VoiceSampleInfo>> GetSamplesAsync(Guid personId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<VoiceSampleInfo>>([new(Guid.NewGuid(), PersonId, Guid.NewGuid(), samplePath, [new(100, 3500)],
                "fake-camp", "pcm", DateTimeOffset.UnixEpoch)]);
        public Task<PersonProfile> CreatePersonAsync(string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenamePersonAsync(Guid personId, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<VoiceSampleInfo> RegisterSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveSampleAsync(Guid sampleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task MergePersonsAsync(Guid sourcePersonId, Guid targetPersonId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeletePersonAsync(Guid personId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task BackupAsync(string destinationPath, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
