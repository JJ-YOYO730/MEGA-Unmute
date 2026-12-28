using System.Text.Json;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Tests;

public sealed partial class DingTalkSpeakerAlignmentTests
{
    private const string DisplayName = "现场测试者";

    [Theory]
    [InlineData(MeetingPageProvider.DingTalk, "钉钉会议")]
    [InlineData(MeetingPageProvider.WeCom, "企业微信会议")]
    [InlineData(MeetingPageProvider.Feishu, "飞书会议")]
    public async Task Captured_timeline_reaches_transcript_export_and_minutes_and_can_be_disabled(
        MeetingPageProvider provider, string source)
    {
        var root = Directory.CreateTempSubdirectory("dingtalk-speaker-");
        try
        {
            var paths = AppPaths.CreateDefault(Path.Combine(root.FullName, "data"));
            paths.EnsureDirectories();
            var archive = Directory.CreateDirectory(Path.Combine(root.FullName, "archive"));
            var file = Path.Combine(archive.FullName, "fixture.mp3");
            // Use trusted synthetic PCM for the capture fixture so the test needs no ffmpeg installation.
            var stereo = new byte[4800 * 16 * 4];
            for (var frame = 400 * 16; frame < 3400 * 16; frame++)
            {
                var value = frame % 2 == 0 ? (short)2400 : (short)-2400;
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(stereo.AsSpan(frame * 4 + 2), value);
            }
            WavePcm.Write(file, new(16000, 2, 16, stereo));

            var store = new SqliteRepository(paths);
            store.Initialize();
            var settings = new AppSettings
            {
                AutoProcessNewRecordings = false,
                RecordingMinimumSeconds = 0,
                RecordingSpeechMinimumSeconds = 0
            };
            var audio = new AudioService(paths, settings);
            await using var engine = new AgentEngine(paths, settings, store, audio, new NoAsr(), new NoVoice());
            var time = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
            var capture = new CapturedAudio(Guid.NewGuid(), file, archive.FullName, "钉钉测试",
                time, time.AddMilliseconds(4800), TimeSpan.FromMilliseconds(4800))
            {
                DingTalkSpeakerSamples = Samples(provider)
            };
            var id = await engine.RegisterCapturedRecordingAsync(capture);
            var persisted = store.GetRecording(id);
            Assert.NotNull(persisted.Capture?.DingTalkSpeakerSamples);
            var prepared = Assert.Single(await audio.PrepareAsync(persisted));
            Assert.Equal(AudioChannel.Mixed, prepared.Channel);
            Assert.NotNull(prepared.DingTalkLaneSilence);
            var chunk = prepared with { State = ChunkState.Completed };
            store.SaveChunk(chunk);
            var line = MakeLine(chunk, 550, 3200);
            store.SaveUtterances([line]);

            var disabled = await engine.GetTranscriptAsync(id);
            Assert.Null(Assert.Single(disabled.Utterances).MeetingPageSpeakerName);
            Assert.True(disabled.HasMeetingPageAttribution);
            if (provider == MeetingPageProvider.DingTalk) engine.SetDingTalkSpeakerLabelsEnabled(true);
            else engine.SetMeetingPageSpeakerLabelsEnabled(true);
            var display = Assert.Single((await engine.GetTranscriptAsync(id)).Utterances);
            Assert.Equal(DisplayName, display.MeetingPageSpeakerName);
            Assert.Equal(source, display.MeetingPageSpeakerSource);
            Assert.Equal(provider == MeetingPageProvider.DingTalk ? DisplayName : null, display.DingTalkSpeakerName);
            Assert.Equal(provider != MeetingPageProvider.DingTalk, display.MeetingPageSpeakerReliable);
            Assert.Equal(provider == MeetingPageProvider.DingTalk ? MeetingNameConfidence.Low : MeetingNameConfidence.High,
                display.MeetingPageConfidence);
            Assert.Null(display.PersonId);
            Assert.Equal(IdentitySource.Unknown, display.IdentitySource);
            Assert.Null(Assert.Single(store.GetUtterances(id)).MeetingPageSpeakerName);

            var earlier = MakeLine(chunk, 550, 1050, "excluded");
            var later = MakeLine(chunk, 1200, 3200, "remaining");
            Assert.Single(engine.GetMeetingPageLabels(persisted, [chunk], [later], [later]));
            Assert.Empty(engine.GetMeetingPageLabels(persisted, [chunk], [later], [earlier, later]));
            Assert.Empty(engine.GetMeetingPageLabels(persisted, [chunk], [], [line]));

            var meeting = Assert.Single(await engine.GetMeetingSourceSnapshotsAsync());
            Assert.Equal(DisplayName, Assert.Single(meeting.Recording.Utterances).MeetingPageSpeakerName);
            Assert.DoesNotContain("DingTalkSpeakerSamples", JsonSerializer.Serialize(meeting));
            Assert.Null(meeting.Recording.MeetingPageAttributionTimeline);
            var transcriptPath = Path.Combine(root.FullName, "result.txt");
            await engine.ExportAsync(id, ExportFormat.Txt, transcriptPath);
            Assert.Contains($"{DisplayName}（{source}）", await File.ReadAllTextAsync(transcriptPath));

            var lineForMinutes = new MeetingLine("fixture", line.Id, 0, 0, 550, 3200,
                "说话人 1", "Unknown", "原话", true)
            {
                MeetingPageSpeakerName = display.MeetingPageSpeakerName,
                MeetingPageSpeakerSource = display.MeetingPageSpeakerSource
            };
            var minutesInput = new MeetingTranscript(id, "fixture", null, null, 4800, "UTC", true, "", "", [lineForMinutes]);
            Assert.Equal($"{DisplayName} · {source}", new MinutesReaderSpeakers(minutesInput).Display(lineForMinutes));
            Assert.Null(MinutesReaderSpeakers.ConfirmedName(lineForMinutes));

            engine.SetDingTalkSpeakerLabelsEnabled(false);
            engine.SetMeetingPageSpeakerLabelsEnabled(false);
            Assert.Null(Assert.Single((await engine.GetTranscriptAsync(id)).Utterances).MeetingPageSpeakerName);
            Assert.Null(Assert.Single(Assert.Single(await engine.GetMeetingSourceSnapshotsAsync()).Recording.Utterances).MeetingPageSpeakerName);
            Assert.NotNull(store.GetRecording(id).Capture?.DingTalkSpeakerSamples);

            engine.SetDingTalkSpeakerLabelsEnabled(true);
            engine.SetMeetingPageSpeakerLabelsEnabled(true);
            Assert.Equal(1, await engine.RevokeMeetingPageSpeakerLabelsAsync(id));
            // A recorder or processor can still be holding the metadata from before the revoke.
            store.SaveRecording(persisted);
            Assert.True(store.GetRecording(id).Capture!.MeetingPageSpeakerLabelsRevoked);
            var revoked = await engine.GetTranscriptAsync(id);
            Assert.False(revoked.HasMeetingPageAttribution);
            Assert.Null(Assert.Single(revoked.Utterances).MeetingPageSpeakerName);
            Assert.Null(Assert.Single(Assert.Single(await engine.GetMeetingSourceSnapshotsAsync()).Recording.Utterances).MeetingPageSpeakerName);
            Assert.Equal(0, await engine.RevokeMeetingPageSpeakerLabelsAsync(id));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Delayed_name_labels_an_isolated_turn_as_a_whole_but_never_the_next_turn()
    {
        var (recording, chunk) = Fixture();
        var recognized = MakeLine(chunk, 550, 3200);
        var next = MakeLine(chunk, 3250, 3700, "next");
        var labels = DingTalkSpeakerAlignment.Align(recording, [chunk], [recognized, next]);
        Assert.Equal(DisplayName, Assert.Single(labels).Value);
        Assert.Contains(recognized.Id, labels.Keys);
        Assert.DoesNotContain(next.Id, labels.Keys);
        var suggestion = recognized with { SuggestedPersonId = Guid.NewGuid(), IdentitySource = IdentitySource.Suggested };
        Assert.Empty(DingTalkSpeakerAlignment.Align(recording, [chunk], [suggestion]));
        Assert.Equal(DisplayName, Assert.Single(DingTalkSpeakerAlignment.Align(recording, [chunk],
            [suggestion with { VoiceRecheckPending = true }])).Value);
        Assert.Equal(DisplayName, Assert.Single(DingTalkSpeakerAlignment.Align(recording, [chunk],
            [recognized with { AdvisoryPersonId = Guid.NewGuid() }])).Value);
        var manual = suggestion with { ManualPersonId = Guid.NewGuid(), IdentitySource = IdentitySource.Manual };
        Assert.Empty(DingTalkSpeakerAlignment.Align(recording, [chunk], [manual]));
    }

    [Theory]
    [InlineData(MeetingPageProvider.DingTalk)]
    [InlineData(MeetingPageProvider.WeCom)]
    [InlineData(MeetingPageProvider.Feishu)]
    public void Page_names_preserve_speaker_lanes_and_training_confidence(MeetingPageProvider provider)
    {
        var (recording, chunk) = Fixture();
        var line = MakeLine(chunk, 550, 3200);
        var next = MakeLine(chunk, 3450, 4400, "next");
        var sticky = Samples(provider).Select(sample => sample.AtMs >= 1600
            ? sample with { Name = DisplayName, ReliableName = true, LaneHint = AudioChannel.Computer } : sample).ToArray();
        recording = recording with { Capture = recording.Capture! with { DingTalkSpeakerSamples = sticky } };
        var label = Assert.Single(DingTalkSpeakerAlignment.AlignDetailed(recording, [chunk], [line, next]));
        Assert.Equal(line.Id, label.Key);
        Assert.True(label.Value.ReliableName);
        Assert.Equal(MeetingNameConfidence.High, label.Value.Confidence);
        Assert.Equal(provider, label.Value.Provider);

        var weak = sticky.Select(sample => sample.AtMs == 2400 ? sample with { ReliableName = false } : sample).ToArray();
        var weakCapture = recording.Capture! with { DingTalkSpeakerSamples = weak };
        Assert.False(Assert.Single(DingTalkSpeakerAlignment.AlignDetailed(recording with { Capture = weakCapture }, [chunk], [line])).Value.ReliableName);

        var wrongLane = sticky.Select(sample => sample with { LaneHint = AudioChannel.Microphone }).ToArray();
        Assert.Empty(DingTalkSpeakerAlignment.AlignDetailed(
            recording with { Capture = recording.Capture! with { DingTalkSpeakerSamples = wrongLane } }, [chunk], [line]));
        Assert.Empty(DingTalkSpeakerAlignment.AlignDetailed(recording, [chunk], [line], enabled: _ => false));
    }

    [Fact]
    public void Delayed_name_with_two_plausible_turns_is_left_unresolved()
    {
        var (recording, chunk) = Fixture();
        var early = MakeLine(chunk, 500, 1100, "previous");
        var late = MakeLine(chunk, 1200, 3200, "next");
        Assert.Empty(DingTalkSpeakerAlignment.Align(recording, [chunk], [early, late]));
    }

    [Fact]
    public void A_joined_turn_does_not_extend_name_evidence_to_a_later_sentence_after_the_hint_disappears()
    {
        var (recording, chunk) = Fixture();
        var early = MakeLine(chunk, 550, 2100);
        var late = MakeLine(chunk, 2500, 4200);
        var label = Assert.Single(DingTalkSpeakerAlignment.Align(recording, [chunk], [early, late]));
        Assert.Equal(early.Id, label.Key);
        Assert.Equal(DisplayName, label.Value);
    }

    [Fact]
    public void Missing_window_overlap_unknown_lane_and_manual_clear_preserve_existing_labels()
    {
        var (recording, chunk) = Fixture();
        var line = MakeLine(chunk, 550, 3200);
        var interrupted = Samples().Select(sample => sample.AtMs == 800
            ? sample with { Available = false } : sample).ToArray();
        Assert.Empty(DingTalkSpeakerAlignment.Align(
            recording with { Capture = recording.Capture! with { DingTalkSpeakerSamples = interrupted } }, [chunk], [line]));
        Assert.Empty(DingTalkSpeakerAlignment.Align(recording, [chunk], [line with { IsOverlapping = true }]));
        Assert.Empty(DingTalkSpeakerAlignment.Align(recording, [chunk with { DingTalkLaneSilence = new([], []) }], [line]));
        Assert.Empty(DingTalkSpeakerAlignment.Align(recording, [chunk], [line with { ExplicitlyClearedIdentity = true }]));
        Assert.Empty(DingTalkSpeakerAlignment.Align(recording with { SegmentRecordingIds = [Guid.NewGuid()] }, [chunk], [line]));
    }

    [Fact]
    public void A_label_on_the_first_frame_and_a_conflicting_observation_are_not_accepted()
    {
        var (recording, chunk) = Fixture();
        var line = MakeLine(chunk, 550, 3200);
        var alreadyShowing = Samples().Select(sample => sample.AtMs < 1600
            ? sample with { Name = DisplayName } : sample).ToArray();
        Assert.Empty(DingTalkSpeakerAlignment.Align(
            recording with { Capture = recording.Capture! with { DingTalkSpeakerSamples = alreadyShowing } }, [chunk], [line]));
        var conflicting = Samples().Select(sample => sample.AtMs == 2800
            ? sample with { Name = "另一位测试者" } : sample).ToArray();
        Assert.Empty(DingTalkSpeakerAlignment.Align(
            recording with { Capture = recording.Capture! with { DingTalkSpeakerSamples = conflicting } }, [chunk], [line]));
    }

    [Fact]
    public void Line_display_does_not_apply_observed_names_to_a_whole_acoustic_group()
    {
        var id = Guid.NewGuid();
        var first = new MeetingLine("one", Guid.NewGuid(), 0, 0, 0, 1500,
            "说话人 1", "Unknown", "第一段话", true, "meeting-speaker:fixture")
            { DingTalkSpeakerName = DisplayName, MeetingSpeakerNumber = 1 };
        var second = first with
        {
            Id = "two", UtteranceId = Guid.NewGuid(), ChunkIndex = 1, StartMs = 2000, EndMs = 3500,
            DingTalkSpeakerName = "另一个测试者"
        };
        var source = new MeetingTranscript(id, "fixture", null, null, 4000, "UTC", true, "", "", [first, second]);
        var reader = new MinutesReaderSpeakers(source);
        Assert.Equal(DisplayName + " · 钉钉会议", reader.Display(first));
        Assert.Equal("另一个测试者 · 钉钉会议", reader.Display(second));
        var anonymous = Assert.Single(MeetingParticipants.From(source).Speakers);
        Assert.Equal("说话人 1", anonymous.Name);
        Assert.Equal(MeetingParticipantKind.Anonymous, anonymous.Kind);
    }

    private static (Recording Recording, Chunk Chunk, Utterance First, Utterance Second) TwoTurns(
        MeetingPageProvider provider, MeetingNameEvidence first, MeetingNameEvidence second)
    {
        var (recording, chunk) = Fixture();
        var samples = Enumerable.Range(0, 31).Select(step =>
        {
            var named = step is >= 2 and <= 12 or >= 17 and <= 27;
            return new DingTalkSpeakerSample(step * 400, step != 14, named ? DisplayName : null)
            {
                Provider = provider, NameEvidence = !named ? MeetingNameEvidence.None : step <= 12 ? first : second
            };
        }).ToArray();
        recording = recording with { DurationMs = 12000, Capture = recording.Capture! with
            { EndedAt = DateTimeOffset.UnixEpoch.AddSeconds(12), DingTalkSpeakerSamples = samples } };
        chunk = chunk with
        {
            SampleCount = 12000 * 16, Sha256 = new string('a', 64),
            DingTalkLaneSilence = new([new(0, 12000, AudioNonSpeechKind.NearSilence)], [])
        };
        return (recording, chunk, MakeLine(chunk, 800, 4400), MakeLine(chunk, 6800, 10000) with { Index = 1 });
    }

    [Theory]
    [InlineData(MeetingPageProvider.DingTalk, MeetingNameEvidence.CaptionOcr, MeetingNameEvidence.CardOcr)]
    [InlineData(MeetingPageProvider.WeCom, MeetingNameEvidence.CaptionOcr, MeetingNameEvidence.OcrWithDirectName)]
    [InlineData(MeetingPageProvider.Feishu, MeetingNameEvidence.OcrWithDirectName, MeetingNameEvidence.OcrWithDirectName)]
    public void Independent_name_evidence_needs_distinct_clean_turns_and_an_unambiguous_speaker(
        MeetingPageProvider provider, MeetingNameEvidence first, MeetingNameEvidence second)
    {
        var (recording, chunk, a, b) = TwoTurns(provider, first, second);
        var labels = DingTalkSpeakerAlignment.AlignDetailed(recording, [chunk], [a, b]);
        Assert.Equal(MeetingNameConfidence.High, labels[a.Id].Apply(a).MeetingPageConfidence);
        Assert.False(labels[a.Id].ReliableName);
        Assert.Equal(b.Id, labels[a.Id].CorroboratingLineId);
        Assert.Equal(a.Id, labels[b.Id].CorroboratingLineId);
        foreach (var invalid in new[] { b with { VoiceEnrollmentSuppressed = true }, b with { RecognitionWarning = "噪音" },
            b with { IsLocked = true }, b with { VoiceRecheckPending = true }, b with { AdvisoryPersonId = Guid.NewGuid() },
            b with { PossibleStereoEchoOfUtteranceId = Guid.NewGuid() }, b with { LocalEndMs = 9799, EndMs = 9799 } })
        {
            var only = DingTalkSpeakerAlignment.AlignDetailed(recording, [chunk], [a, invalid])[a.Id];
            Assert.Equal(MeetingNameConfidence.Medium, only.Confidence);
            Assert.Null(only.CorroboratingLineId);
        }
        var conflict = DingTalkSpeakerAlignment.AlignDetailed(recording, [chunk],
            [a with { MeetingSpeakerKey = "a" }, b with { MeetingSpeakerKey = "b" }]);
        Assert.All(conflict.Values, label => Assert.Equal(MeetingNameConfidence.Low, label.Confidence));
        var differentRawIds = DingTalkSpeakerAlignment.AlignDetailed(recording, [chunk], [a, b with { RawSpeakerId = "other" }]);
        Assert.Equal(MeetingNameConfidence.Low, differentRawIds[a.Id].Confidence);
        var differentNames = recording with { Capture = recording.Capture! with
        {
            DingTalkSpeakerSamples = recording.Capture!.DingTalkSpeakerSamples!.Select(sample =>
                sample.AtMs >= 6800 && sample.Name is not null ? sample with { Name = "第二个人" } : sample).ToArray()
        } };
        Assert.Equal(MeetingNameConfidence.Low,
            DingTalkSpeakerAlignment.AlignDetailed(differentNames, [chunk], [a, b])[a.Id].Confidence);
        var stereo = chunk with { DingTalkLaneSilence = new([new(0, 5000, AudioNonSpeechKind.NearSilence)],
            [new(6000, 12000, AudioNonSpeechKind.NearSilence)]) };
        var twoLanes = DingTalkSpeakerAlignment.AlignDetailed(recording, [stereo], [a, b]);
        Assert.Equal(2, twoLanes.Count);
        Assert.All(twoLanes.Values, label => Assert.Equal(MeetingNameConfidence.Low, label.Confidence));
    }

    [Theory]
    [InlineData(MeetingNameEvidence.None, MeetingNameConfidence.Low)]
    [InlineData(MeetingNameEvidence.CaptionOcr, MeetingNameConfidence.Medium)]
    [InlineData(MeetingNameEvidence.CardOcr, MeetingNameConfidence.Medium)]
    public void Repeated_ocr_or_legacy_samples_never_become_independent_votes(
        MeetingNameEvidence source, MeetingNameConfidence confidence)
    {
        var (recording, chunk, a, b) = TwoTurns(MeetingPageProvider.DingTalk, source, source);
        var labels = DingTalkSpeakerAlignment.AlignDetailed(recording, [chunk], [a, b]);
        Assert.Equal(2, labels.Count);
        Assert.All(labels.Values, label =>
        {
            Assert.Equal(confidence, label.Confidence);
            Assert.Null(label.CorroboratingLineId);
        });
    }

    [Fact]
    public async Task Learning_is_opt_in_and_a_rejected_pair_cannot_fall_back_to_single_sample()
    {
        var root = Directory.CreateTempSubdirectory("meeting-confidence-");
        try
        {
            var paths = AppPaths.CreateDefault(root.FullName);
            paths.EnsureDirectories();
            var store = new SqliteRepository(paths);
            store.Initialize();
            var settings = new AppSettings { AutoProcessNewRecordings = false };
            var voice = new PageVoice();
            await using var engine = new AgentEngine(paths, settings, store, new AudioService(paths, settings), new NoAsr(), voice);
            var (recording, chunk, a, b) = TwoTurns(MeetingPageProvider.DingTalk, MeetingNameEvidence.CaptionOcr, MeetingNameEvidence.CardOcr);
            store.SaveRecording(recording);
            store.SaveChunk(chunk);
            store.SaveUtterances([a, b]);
            engine.SetDingTalkSpeakerLabelsEnabled(true);
            await engine.TryEnrollMeetingPageVoicesAsync(recording.Id, default);
            Assert.Empty(voice.Pairs);
            engine.SetMeetingPageSpeakerLearningEnabled(true);
            await engine.TryEnrollMeetingPageVoicesAsync(recording.Id, default);
            var pair = Assert.Single(voice.Pairs);
            Assert.Equal(DisplayName, pair.Name);
            Assert.Equal(a.Id, Assert.Single(pair.Primary.Components).UtteranceId);
            Assert.Equal(b.Id, Assert.Single(pair.Witness!.Components).UtteranceId);
            Assert.Equal(chunk.Sha256, pair.Witness!.ExpectedSourceSha256);
            Assert.False(pair.Primary.UserConfirmed);
            Assert.False(pair.WriteEnabled);
            store.RevokeMeetingPageSpeakerLabels(recording.Id);
            await engine.TryEnrollMeetingPageVoicesAsync(recording.Id, default);
            Assert.Single(voice.Pairs);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Direct_controls_are_independent_evidence_even_if_voice_already_matched()
    {
        var root = Directory.CreateTempSubdirectory("meeting-pair-");
        try
        {
            var paths = AppPaths.CreateDefault(root.FullName);
            paths.EnsureDirectories();
            var store = new SqliteRepository(paths);
            store.Initialize();
            var settings = new AppSettings { AutoProcessNewRecordings = false };
            var voice = new PageVoice();
            await using var engine = new AgentEngine(paths, settings, store, new AudioService(paths, settings), new NoAsr(), voice);
            var (recording, chunk, a, b) = TwoTurns(MeetingPageProvider.WeCom, MeetingNameEvidence.None, MeetingNameEvidence.None);
            var samples = recording.Capture!.DingTalkSpeakerSamples!.Select(s => s with { ReliableName = s.Name != null }).ToArray();
            recording = recording with { Capture = recording.Capture with { DingTalkSpeakerSamples = samples } };
            var person = Guid.NewGuid();
            voice.Profiles = [new(person, DisplayName, 1, null)];
            a = a with { SuggestedPersonId = person };
            b = b with { SuggestedPersonId = person };
            store.SaveRecording(recording);
            store.SaveChunk(chunk);
            store.SaveUtterances([a, b]);
            engine.SetMeetingPageSpeakerLabelsEnabled(true);
            engine.SetMeetingPageSpeakerLearningEnabled(true, true);
            Assert.Empty(engine.GetMeetingPageLabels(recording, [chunk], [a, b], [a, b]));
            await engine.TryEnrollMeetingPageVoicesAsync(recording.Id, default);
            var pair = Assert.Single(voice.Pairs);
            Assert.True(pair.WriteEnabled);
            Assert.Equal(person, pair.ExpectedPerson);
            Assert.Equal("meeting-page:WeCom", Assert.Single(pair.Primary.Components).ConfirmationBasis);
            Assert.Equal(b.Id, Assert.Single(pair.Witness!.Components).UtteranceId);
            Assert.Empty(engine.GetMeetingPageLabels(recording, [chunk],
                [a with { IsLocked = true }, b with { ManualPersonId = person }], [a,b], learning: true));
        }
        finally { root.Delete(true); }
    }

    private static (Recording Recording, Chunk Chunk) Fixture()
    {
        var id = Guid.NewGuid();
        var time = DateTimeOffset.UnixEpoch;
        var recording = new Recording(id, "fixture", null, null, "fixture", RecordingState.Completed)
        {
            Capture = new("fixture", "fixture", time, time.AddMilliseconds(4800), false)
                { DingTalkSpeakerSamples = Samples() }
        };
        return (recording, new(Id: Guid.NewGuid(), RecordingId: id, Index: 0,
            ConfigVersion: "fixture", WavPath: "fixture", StartSample: 0, SampleCount: 4800 * 16,
            SampleRate: 16000, Sha256: "fixture", State: ChunkState.Completed)
        {
            DingTalkLaneSilence = new([new(0, 4800, AudioNonSpeechKind.NearSilence)], [])
        });
    }

    private static DingTalkSpeakerSample[] Samples(MeetingPageProvider provider = MeetingPageProvider.DingTalk) =>
        Enumerable.Range(0, 13).Select(step => new DingTalkSpeakerSample(step * 400, true, step is >= 4 and <= 8 ? DisplayName : null)
        {
            Provider = provider,
            ReliableName = provider != MeetingPageProvider.DingTalk && step is >= 4 and <= 8,
            LaneHint = provider != MeetingPageProvider.DingTalk && step is >= 4 and <= 8 ? AudioChannel.Computer : null
        }).ToArray();

    private static Utterance MakeLine(Chunk chunk, long start, long end, string speaker = "remote") =>
        new(Guid.NewGuid(), chunk.RecordingId, chunk.Id, 0, "测试发言", null, speaker, start, end, start, end);

    private sealed class NoAsr : IAsrClient
    {
        public Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException("The fixture supplies recognized lines locally.");
    }

    private sealed class PageVoice : NoVoice, IMeetingPageVoiceEnrollment
    {
        public List<MeetingLearningRequest> Pairs { get; } = [];
        public Task<bool> EvaluateMeetingPageAsync(MeetingLearningRequest request, CancellationToken ct)
        {
            Pairs.Add(request);
            return Task.FromResult(false);
        }
        public Task<IReadOnlyList<MeetingLearningEvent>> LearningEventsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MeetingLearningEvent>>([]);
        public Task PauseLearningAsync(Guid person, bool paused, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> RevokeMeetingPageSamplesAsync(Guid recordingId, CancellationToken ct) => Task.FromResult(0);
    }

    private class NoVoice : IVoiceService
    {
        public IReadOnlyList<PersonProfile> Profiles { get; set; } = [];
        public Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct = default) => Task.FromResult(Profiles);
        public Task<VoiceStatus> GetStatusAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<VoiceMatchResult> MatchAsync(VoiceMatchRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PersonProfile> CreatePersonAsync(string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenamePersonAsync(Guid personId, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<VoiceSampleInfo>> GetSamplesAsync(Guid personId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<VoiceSampleInfo> RegisterSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveSampleAsync(Guid sampleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task MergePersonsAsync(Guid sourcePersonId, Guid targetPersonId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeletePersonAsync(Guid personId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task BackupAsync(string destinationPath, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
