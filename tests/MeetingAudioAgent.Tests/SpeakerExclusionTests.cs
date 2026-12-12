using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Tests;

public sealed class SpeakerExclusionTests : IDisposable
{
    private readonly AppPaths paths = new(Path.Combine(Path.GetTempPath(), "meeting-exclusion-tests-" + Guid.NewGuid().ToString("N")));

    [Fact]
    public async Task Exclusion_survives_reopen_filters_transcript_and_exports_and_restores_original()
    {
        var store = new SqliteRepository(paths);
        store.Initialize();
        // A version 3 installation can be opened without rebuilding utterance rows.
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE recording_speaker_exclusions";
            command.ExecuteNonQuery();
        }
        var originalAudio = Path.Combine(paths.DataRoot, "original.wav");
        await File.WriteAllTextAsync(originalAudio, "untouched recording");
        var recording = SeedRecording(store, "plan.wav", originalAudio);
        var earlier = SeedRecording(store, "earlier.wav");
        var chunk = SeedChunk(store, recording.Id, 0, 0);
        var secondChunk = SeedChunk(store, recording.Id, 1, 10_000);
        var earlierChunk = SeedChunk(store, earlier.Id, 0, 0);
        var excluded = Person("Removed");
        var retained = Person("Retained");
        var first = Line(chunk, 0, 0, 1000, "excluded turn A", excluded.Id);
        var second = Line(secondChunk, 0, 1000, 2000, "excluded turn B", excluded.Id);
        var keep = Line(secondChunk, 1, 1050, 1700, "retained decision", retained.Id) with
        {
            OriginalSentenceText = "excluded turn B / retained decision", OriginalWordsJson = "excluded turn B"
        };
        var other = Line(earlierChunk, 0, 2000, 3000, "same speaker in another meeting", excluded.Id);
        store.SaveUtterances([first, second, keep, other]);

        store.Initialize();
        var settings = new AppSettings { OutputDirectory = Path.Combine(paths.DataRoot, "exports") };
        var names = new ReadOnlyVoice([excluded, retained]);
        await using (var engine = MakeEngine(store, settings, names))
        {
            var changeObserved = false;
            engine.StateChanged += (_, args) => changeObserved |= args.RecordingId == recording.Id;
            var transcript = await engine.GetTranscriptAsync(recording.Id);
            var identity = Assert.Single(transcript.Speakers, speaker => speaker.Name == "Removed");
            Assert.Equal(2, identity.UtteranceCount);
            await engine.SetSpeakerExclusionAsync(recording.Id, identity.Key, true);
            Assert.True(changeObserved);
        }

        var reopened = new SqliteRepository(paths);
        reopened.Initialize();
        await using (var engine = MakeEngine(reopened, settings, names))
        {
            var caller = await engine.GetTranscriptAsync(recording.Id);
            Assert.Equal(keep.Id, Assert.Single(caller.Utterances).Id);
            Assert.Equal(2, Assert.Single(caller.Speakers, speaker => speaker.IsExcluded).UtteranceCount);
            Assert.Equal(other.Id, Assert.Single((await engine.GetTranscriptAsync(earlier.Id)).Utterances).Id);
            var snapshot = Assert.Single(await engine.GetMeetingSourceSnapshotsAsync(), snapshot => snapshot.Recording.Recording.Id == recording.Id).Recording;
            Assert.True(snapshot.HasSpeakerExclusions);
            Assert.Equal(await engine.GetSpeakerExclusionVersionAsync(recording.Id), snapshot.SpeakerExclusionVersion);
            Assert.Equal(keep.Id, Assert.Single(snapshot.Utterances).Id);
            var rendered = Assert.Single(Directory.EnumerateFiles(settings.OutputDirectory, "*_转写稿.md", SearchOption.AllDirectories));
            Assert.Contains("retained decision", await File.ReadAllTextAsync(rendered));
            Assert.DoesNotContain("excluded turn", await File.ReadAllTextAsync(rendered));
            Assert.Equal(3, reopened.GetUtterances(recording.Id).Count);
            Assert.Equal("untouched recording", await File.ReadAllTextAsync(originalAudio));

            // Removing the last visible speaker must also replace automatic exports with an empty effective transcript.
            var keepGroup = Assert.Single(caller.Speakers, speaker => speaker.Name == "Retained");
            await engine.SetSpeakerExclusionAsync(recording.Id, keepGroup.Key, true);
            Assert.Empty((await engine.GetTranscriptAsync(recording.Id)).Utterances);
            Assert.DoesNotContain("retained decision", await File.ReadAllTextAsync(rendered));

            await engine.SetSpeakerExclusionAsync(recording.Id, keepGroup.Key, false);
            var hidden = Assert.Single((await engine.GetTranscriptAsync(recording.Id)).Speakers, speaker => speaker.IsExcluded);
            await engine.SetSpeakerExclusionAsync(recording.Id, hidden.Key, false);
            Assert.Null(await engine.GetSpeakerExclusionVersionAsync(recording.Id));
            Assert.Equal(3, (await engine.GetTranscriptAsync(recording.Id)).Utterances.Count);
            Assert.Contains("excluded turn B", await File.ReadAllTextAsync(rendered));
        }
    }

    [Fact]
    public async Task Meeting_noise_pins_only_the_current_meeting_speaker_and_is_not_inherited()
    {
        var store = new SqliteRepository(paths);
        store.Initialize();
        var recording = SeedRecording(store, "first-meeting.wav");
        var another = SeedRecording(store, "other-meeting.wav");
        var first = SeedChunk(store, recording.Id, 0, 0);
        var continued = SeedChunk(store, recording.Id, 1, 10_000);
        var otherChunk = SeedChunk(store, another.Id, 0, 0);
        var person = Person("同名声纹档案");
        const string key = "meeting:local-group";
        var noise = Line(first, 0, 0, 1000, "旁人第一句") with { MeetingSpeakerKey = key };
        var moreNoise = Line(continued, 0, 0, 1000, "旁人第二句") with { MeetingSpeakerKey = key };
        var protectedLine = Line(continued, 1, 1300, 2300, "已确认发言", person.Id) with
            { MeetingSpeakerKey = key, IsLocked = true };
        var anotherSpeaker = Line(otherChunk, 0, 0, 1000, "另一场相同说话人标签", person.Id) with { MeetingSpeakerKey = key };
        store.SaveUtterances([noise, moreNoise, protectedLine, anotherSpeaker]);

        var settings = new AppSettings { OutputDirectory = Path.Combine(paths.DataRoot, "meeting-noise-exports") };
        await using var engine = MakeEngine(store, settings, new ReadOnlyVoice([person]));
        HashSet<Guid> selected = [noise.Id];
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.MarkMeetingNoiseAsync(
            recording.Id, selected, TranscriptAssignmentScope.MeetingSpeaker, selected));
        Assert.True(AgentEngine.IsPersonAssignmentValidationError(failed));
        Assert.Null(await engine.GetSpeakerExclusionVersionAsync(recording.Id));

        HashSet<Guid> expected = [noise.Id, moreNoise.Id];
        Assert.Equal(2, await engine.MarkMeetingNoiseAsync(recording.Id, selected, TranscriptAssignmentScope.MeetingSpeaker, expected));
        var visible = await engine.GetTranscriptAsync(recording.Id);
        Assert.Equal(protectedLine.Id, Assert.Single(visible.Utterances).Id);
        var rule = Assert.Single(visible.Speakers, speaker => speaker.IsExcluded);
        Assert.StartsWith("路人杂音", rule.Name);
        Assert.Equal(2, rule.UtteranceCount);
        Assert.Equal(anotherSpeaker.Id, Assert.Single((await engine.GetTranscriptAsync(another.Id)).Utterances).Id);
        Assert.Null(await engine.GetSpeakerExclusionVersionAsync(another.Id));
        Assert.Equal(person.Id, Assert.Single(store.GetUtterances(another.Id)).PersonId);

        var combinedId = Guid.NewGuid();
        var merged = new Recording(combinedId, "combined-fixture.wav", combinedId.ToString("N"), null, "config", RecordingState.Completed)
            { SegmentRecordingIds = [recording.Id, another.Id] };
        var firstCopy = first with { Id = Guid.NewGuid(), RecordingId = combinedId, SourceRecordingId = recording.Id };
        var continuedCopy = continued with { Id = Guid.NewGuid(), RecordingId = combinedId, SourceRecordingId = recording.Id };
        var otherCopy = otherChunk with { Id = Guid.NewGuid(), RecordingId = combinedId, Index = 2, StartSample = 320_000, SourceRecordingId = another.Id };
        store.SaveCombinedRecording(merged, [firstCopy, continuedCopy, otherCopy], new Dictionary<Guid, (Guid, long)>
        {
            [first.Id] = (firstCopy.Id, 0),
            [continued.Id] = (continuedCopy.Id, 0),
            [otherChunk.Id] = (otherCopy.Id, 20_000)
        });
        var combined = await engine.GetTranscriptAsync(combinedId);
        Assert.Null(await engine.GetSpeakerExclusionVersionAsync(combinedId));
        Assert.Contains(combined.Utterances, line => line.DisplayText == noise.DisplayText);
        Assert.Contains(combined.Utterances, line => line.DisplayText == moreNoise.DisplayText);
        Assert.Equal(protectedLine.Id, Assert.Single((await engine.GetTranscriptAsync(recording.Id)).Utterances).Id);

        await engine.SetSpeakerExclusionAsync(recording.Id, rule.Key, false);
        Assert.Null(await engine.GetSpeakerExclusionVersionAsync(recording.Id));
        Assert.Equal(3, (await engine.GetTranscriptAsync(recording.Id)).Utterances.Count);
    }

    [Fact]
    public void Anonymous_groups_are_chunk_scoped_and_remain_recoverable_after_local_matching()
    {
        var store = new SqliteRepository(paths);
        store.Initialize();
        var recording = SeedRecording(store, "anonymous.wav");
        var first = SeedChunk(store, recording.Id, 0, 0);
        var second = SeedChunk(store, recording.Id, 1, 10_000);
        var hidden = Line(first, 0, 0, 1000, "first chunk");
        var keep = Line(second, 0, 0, 1000, "different speaker with same raw number");
        store.SaveUtterances([hidden, keep]);
        var key = TranscriptSpeechFilter.Key(hidden)!;
        var names = new Dictionary<Guid, string>();
        Assert.True(store.SetSpeakerExclusion(recording.Id, key, true, names));
        Assert.False(store.SetSpeakerExclusion(recording.Id, key, true, names));
        store.AssignUtterancePerson([hidden.Id], Guid.NewGuid(), isLocked: true);
        var newMatch = Line(first, 1, 0, 1000, "later matched raw range");
        store.SaveUtterances([newMatch]);

        var current = Assert.Single(store.GetRecordingTranscriptSnapshots());
        Assert.Equal(keep.Id, Assert.Single(current.Utterances).Id);
        Assert.True(store.SetSpeakerExclusion(recording.Id, key, false, names));
        Assert.Equal(3, Assert.Single(store.GetRecordingTranscriptSnapshots()).Utterances.Count);
    }

    [Fact]
    public void Playback_skips_only_removed_speech_and_keeps_overlap_on_other_tracks()
    {
        var recordingId = Guid.NewGuid();
        var first = Chunk(recordingId, 0, 0, 8000);
        var second = Chunk(recordingId, 1, 7000, 6000);
        var removed = Guid.NewGuid();
        var retained = Guid.NewGuid();
        var firstRemoved = Line(first, 0, 1000, 4000, "remove", removed);
        var lines = new List<Utterance>
        {
            firstRemoved, Line(first, 1, 4000, 6500, "remove", removed),
            Line(first, 2, 2500, 3000, "simultaneous retained words", retained),
            Line(first, 3, 4800, 5500, "overlap explicitly marked", removed) with { IsOverlapping = true },
            Line(first, 4, 7000, 7900, "remove at end of first source", removed),
            Line(second, 0, 800, 1500, "keep during source overlap", retained),
            Line(second, 1, 2000, 2500, "remove in second source", removed)
        };
        var filter = new TranscriptSpeechFilter([new(recordingId, TranscriptSpeechFilter.Key(firstRemoved)!, "Removed", [firstRemoved.Id])]);

        Assert.Equal([new(1000, 2500), new(3000, 4800), new(5500, 6500), new(7000, 7800), new(9000, 9500)],
            filter.Skippable(lines, [first, second]));
        lines.Add(Line(second, 2, 0, 1, "untimed voice") with { StartMs = null, EndMs = null, TimingWarning = "unknown" });
        Assert.Equal([new(1000, 2500), new(3000, 4800), new(5500, 6500)], filter.Skippable(lines, [first, second]));
    }

    [Fact]
    public async Task Preview_uses_distinct_preserved_sources_and_combined_timeline_offsets()
    {
        var store = new SqliteRepository(paths);
        store.Initialize();
        var firstPath = Path.Combine(paths.DataRoot, "first.wav");
        var secondPath = Path.Combine(paths.DataRoot, "second.wav");
        await File.WriteAllTextAsync(firstPath, "first");
        await File.WriteAllTextAsync(secondPath, "second");
        var first = SeedRecording(store, "first.wav", firstPath);
        var second = SeedRecording(store, "second.wav", secondPath);
        var combined = new Recording(Guid.NewGuid(), "combined.wav", "combined-001", null, "config", RecordingState.Completed)
            { SegmentRecordingIds = [first.Id, second.Id] };
        var firstChunk = Chunk(combined.Id, 0, 0, 10_000) with { SourceRecordingId = first.Id };
        var secondChunk = Chunk(combined.Id, 1, 12_000, 9_000) with { SourceRecordingId = second.Id };
        store.SaveCombinedRecording(combined, [firstChunk, secondChunk], new Dictionary<Guid, (Guid, long)>());

        await using var engine = MakeEngine(store, new AppSettings(), new ReadOnlyVoice([]));
        Assert.Equal(firstPath, engine.GetContinuationPreviewPath(first.Id));
        Assert.Equal(secondPath, engine.GetContinuationPreviewPath(second.Id));
        Assert.Equal([new(firstPath, 0, 10_000), new(secondPath, 12_000, 9000)], engine.GetTranscriptPlaybackTracks(combined.Id));
        Assert.Equal(new(secondPath, 12_000, 9000), Assert.Single(engine.GetTranscriptPlaybackTracks(combined.Id, secondChunk.Id)));
        Assert.Equal("first", await File.ReadAllTextAsync(firstPath));
        Assert.Equal("second", await File.ReadAllTextAsync(secondPath));
    }

    [Fact]
    public async Task Combining_inherits_named_exclusions_and_remaps_only_the_selected_anonymous_fragment()
    {
        var store = new SqliteRepository(paths);
        store.Initialize();
        var removed = Person("Removed");
        var first = Source("20261117_090000_需求评审第1段.wav", 5000);
        var second = Source("20261117_090005_需求评审第2段.wav", 8000);
        var a = Chunk(first.Id, 0, 0, 5000);
        var b = Chunk(second.Id, 0, 0, 8000);
        store.SaveChunk(a);
        store.SaveChunk(b);
        var firstNamed = Line(a, 0, 1500, 2100, "removed first", removed.Id);
        var firstAnonymous = Line(a, 1, 2200, 3000, "retained scope") with { RawSpeakerId = "speaker:0" };
        var secondNamed = Line(b, 0, 200, 900, "removed across recording parts", removed.Id);
        var secondAnonymous = Line(b, 1, 1000, 2000, "removed only in this scope") with { RawSpeakerId = "speaker:0" };
        store.SaveUtterances([firstNamed, firstAnonymous, secondNamed, secondAnonymous]);
        var names = new Dictionary<Guid, string> { [removed.Id] = removed.Name };
        Assert.True(store.SetSpeakerExclusion(first.Id, TranscriptSpeechFilter.Key(firstNamed)!, true, names));
        Assert.True(store.SetSpeakerExclusion(second.Id, TranscriptSpeechFilter.Key(secondAnonymous)!, true, names));
        // A previously excluded turn's pin must survive identity corrections and the new utterance ID.
        store.AssignUtterancePerson([firstNamed.Id], Guid.NewGuid(), isLocked: true);

        var settings = new AppSettings { OutputDirectory = Path.Combine(paths.DataRoot, "combined-exports") };
        await using var engine = MakeEngine(store, settings, new ReadOnlyVoice([removed]));
        var match = Assert.Single(await engine.GetContinuationSuggestionsAsync());
        var combined = await engine.CombineContinuationAsync(match);
        var transcript = await engine.GetTranscriptAsync(combined.Id);
        Assert.Equal("retained scope", Assert.Single(transcript.Utterances).DisplayText);
        Assert.Equal(4, store.GetUtterances(combined.Id).Count);
        Assert.Equal([new(1500, 2100), new(5200, 5900), new(6000, 7000)], transcript.AudioSkips);
        Assert.Contains(transcript.Speakers, speaker => speaker.IsExcluded && speaker.Name == "片段 2 · 说话人 speaker:0");
        Assert.Contains(transcript.Speakers, speaker => speaker.IsExcluded && speaker.Name == removed.Name && speaker.UtteranceCount == 2);
        Assert.Equal("retained scope", Assert.Single(Assert.Single(store.GetRecordingTranscriptSnapshots(), snapshot => snapshot.Recording.Id == combined.Id).Utterances).DisplayText);
        var rendered = await File.ReadAllTextAsync(Assert.Single(Directory.EnumerateFiles(settings.OutputDirectory, "*_转写稿.md", SearchOption.AllDirectories)));
        Assert.Contains("retained scope", rendered);
        Assert.DoesNotContain("removed", rendered);

        foreach (var rule in transcript.Speakers.Where(speaker => speaker.IsExcluded))
            await engine.SetSpeakerExclusionAsync(combined.Id, rule.Key, false);
        Assert.Equal(4, (await engine.GetTranscriptAsync(combined.Id)).Utterances.Count);
        Assert.Equal("retained scope", Assert.Single((await engine.GetTranscriptAsync(first.Id)).Utterances).DisplayText);
        Assert.Equal("removed across recording parts", Assert.Single((await engine.GetTranscriptAsync(second.Id)).Utterances).DisplayText);
        Assert.True(SourceSnapshot.Verify(Assert.Single(store.GetSources(first.Id))));
        Assert.True(SourceSnapshot.Verify(Assert.Single(store.GetSources(second.Id))));

        Recording Source(string filename, int duration)
        {
            var path = Path.Combine(paths.DataRoot, filename);
            WavePcm.Write(path, new(16000, 1, 16, new byte[duration * 32]));
            var source = SourceSnapshot.CaptureVersion(path, includeHash: true);
            return store.SaveRecording(new(Guid.NewGuid(), filename, source.Sha256, path, "fixture", RecordingState.Completed, DurationMs: duration), source);
        }
    }

    private AgentEngine MakeEngine(SqliteRepository store, AppSettings settings, ReadOnlyVoice voice) =>
        new(paths, settings, store, new AudioService(paths, settings), new NoAsr(), voice);

    [Fact]
    public async Task Confirmed_capture_centers_both_inputs_for_full_and_excerpt_playback_without_changing_source()
    {
        var store = new SqliteRepository(paths);
        store.Initialize();
        using var original = new MemoryStream();
        using (var writer = new BinaryWriter(original, System.Text.Encoding.UTF8, leaveOpen: true))
            for (var i = 0; i < 16000; i++)
            {
                writer.Write((short)(i < 8000 ? 1000 : 0)); // left only
                writer.Write((short)(i < 8000 ? 0 : 8000)); // right only
            }
        var path = Path.Combine(paths.DataRoot, "capture.wav");
        WavePcm.Write(path, new(16000, 2, 16, original.ToArray()));
        var recording = store.SaveRecording(SeedRecording(store, "capture", path) with
            { ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer, DurationMs = 1000 });
        await using var engine = MakeEngine(store, new(), new ReadOnlyVoice([]));
        var track = Assert.Single(engine.GetTranscriptPlaybackTracks(recording.Id));
        Assert.True(track.CenterCaptureChannels);
        await Check(track, 16000, 500, 4000);
        await Check(track with { MediaOffsetMs = 750, DurationMs = 50 }, 800, 4000, 4000);
        var unchanged = WavePcm.Read(path);
        Assert.Equal(2, unchanged.Channels);
        Assert.Equal(original.ToArray(), unchanged.Data);
        store.SaveRecording(recording with { ChannelLayout = CaptureChannelLayout.Unknown });
        Assert.False(Assert.Single(engine.GetTranscriptPlaybackTracks(recording.Id)).CenterCaptureChannels);

        async Task Check(TranscriptPlaybackTrack input, int expectedFrames, short first, short last)
        {
            var temporary = await engine.DecodePlaybackFileAsync(input, CancellationToken.None);
            try
            {
                var output = WavePcm.Read(temporary);
                Assert.Equal(1, output.Channels);
                Assert.Equal(expectedFrames, output.SampleCount);
                Assert.Equal(first, BitConverter.ToInt16(output.Data, 0));
                Assert.Equal(last, BitConverter.ToInt16(output.Data, output.Data.Length - 2));
            }
            finally { File.Delete(temporary); }
        }
    }

    [Fact]
    public async Task Missing_original_plays_synchronized_cached_lanes_once_on_the_same_timeline()
    {
        var store = new SqliteRepository(paths);
        store.Initialize();
        var recording = SeedRecording(store, "capture");
        var mic = new Chunk(Guid.NewGuid(), recording.Id, 0, "cfg", Path.Combine(paths.DataRoot, "left.wav"), 8000, 16000, 16000, "a")
            { Channel = AudioChannel.Microphone };
        var pc = mic with { Id = Guid.NewGuid(), Index = 1, Channel = AudioChannel.Computer, WavPath = Path.Combine(paths.DataRoot, "right.wav") };
        store.SaveChunk(mic);
        store.SaveChunk(pc);
        foreach (var (chunk, sample) in new[] { (mic, (short)100), (pc, (short)1900) })
        {
            var data = new byte[32000];
            for (var i = 0; i < data.Length; i += 2) BitConverter.TryWriteBytes(data.AsSpan(i), sample);
            WavePcm.Write(chunk.WavPath, new(16000, 1, 16, data));
        }
        await using var engine = MakeEngine(store, new(), new ReadOnlyVoice([]));
        var track = Assert.Single(engine.GetTranscriptPlaybackTracks(recording.Id));
        Assert.Equal(track, Assert.Single(engine.GetTranscriptPlaybackTracks(recording.Id, pc.Id)));
        Assert.Equal(500, track.TimelineOffsetMs);
        Assert.Equal(1000, track.DurationMs);
        var path = await engine.DecodePlaybackFileAsync(track, CancellationToken.None);
        try
        {
            var output = WavePcm.Read(path);
            Assert.Equal(1, output.Channels);
            Assert.Equal(16000, output.SampleCount);
            Assert.Equal((short)1000, BitConverter.ToInt16(output.Data, 0));
        }
        finally { File.Delete(path); }
    }

    private static PersonProfile Person(string name) => new(Guid.NewGuid(), name, 0, null);

    [Fact]
    public async Task Centered_source_and_paired_chunk_playback_preserve_a_polarity_reversed_section_identically()
    {
        var store = new SqliteRepository(paths);
        store.Initialize();
        const int count = 16384 * 2;
        var stereo = new byte[count * 4];
        var left = new byte[count * 2];
        var right = new byte[count * 2];
        for (var i = 0; i < count; i++)
        {
            short a = (short)(i % 2 == 0 ? 1000 : -1000);
            var b = i < count / 2 ? a : (short)-a;
            BitConverter.TryWriteBytes(left.AsSpan(i * 2), a);
            BitConverter.TryWriteBytes(right.AsSpan(i * 2), b);
            BitConverter.TryWriteBytes(stereo.AsSpan(i * 4), a);
            BitConverter.TryWriteBytes(stereo.AsSpan(i * 4 + 2), b);
        }
        var original = Path.Combine(paths.DataRoot, "source.wav");
        var mic = Path.Combine(paths.DataRoot, "mic.wav");
        var pc = Path.Combine(paths.DataRoot, "computer.wav");
        WavePcm.Write(original, new(16000, 2, 16, stereo));
        WavePcm.Write(mic, new(16000, 1, 16, left));
        WavePcm.Write(pc, new(16000, 1, 16, right));
        await using var engine = MakeEngine(store, new(), new ReadOnlyVoice([]));
        var track = new TranscriptPlaybackTrack(original, 0, null) { CenterCaptureChannels = true };
        foreach (var input in new[] { track, track with { Path = mic, ComputerChannelPath = pc } })
        {
            var converted = await engine.DecodePlaybackFileAsync(input, CancellationToken.None);
            try { Assert.Equal(left, WavePcm.Read(converted).Data); }
            finally { File.Delete(converted); }
        }
    }

    private static Recording SeedRecording(SqliteRepository store, string name, string? snapshot = null) =>
        store.SaveRecording(new(Guid.NewGuid(), name, Guid.NewGuid().ToString("N"), snapshot, "config", RecordingState.Completed));

    private static Chunk SeedChunk(SqliteRepository store, Guid recordingId, int ordinal, long offsetMs)
    {
        var chunk = Chunk(recordingId, ordinal, offsetMs, 10_000);
        store.SaveChunk(chunk);
        return chunk;
    }

    private static Chunk Chunk(Guid recordingId, int ordinal, long offsetMs, long durationMs) =>
        new(Guid.NewGuid(), recordingId, ordinal, "config", "fixture.wav", offsetMs * 16, durationMs * 16, 16000, "chunk", ChunkState.Completed);

    private static Utterance Line(Chunk chunk, int ordinal, long startMs, long endMs, string text, Guid? person = null) =>
        new(Guid.NewGuid(), chunk.RecordingId, chunk.Id, ordinal, text, null, "0", chunk.StartMs + startMs, chunk.StartMs + endMs,
            startMs, endMs, ManualPersonId: person, IdentitySource: person.HasValue ? IdentitySource.Manual : IdentitySource.Unknown);

    public void Dispose()
    {
        if (Directory.Exists(paths.DataRoot)) Directory.Delete(paths.DataRoot, recursive: true);
    }

    private sealed class NoAsr : IAsrClient
    {
        public Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class ReadOnlyVoice(IReadOnlyList<PersonProfile> people) : IVoiceService
    {
        public Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct = default) => Task.FromResult(people);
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
