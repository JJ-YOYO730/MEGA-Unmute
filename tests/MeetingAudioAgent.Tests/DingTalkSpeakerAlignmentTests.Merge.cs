using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Tests;

public sealed partial class DingTalkSpeakerAlignmentTests
{
    private sealed class MergedFixture : IAsyncDisposable
    {
        internal readonly DirectoryInfo Directory = System.IO.Directory.CreateTempSubdirectory("merge-labels-");
        internal readonly SqliteRepository Store;
        internal readonly AgentEngine Engine;
        internal readonly PageVoice Voice = new();

        internal MergedFixture()
        {
            var paths = AppPaths.CreateDefault(Path.Combine(Directory.FullName, "data"));
            var settings = new AppSettings { AutoProcessNewRecordings = false, OutputDirectory = Directory.FullName };
            Store = new(paths);
            Store.Initialize();
            Engine = new(paths, settings, Store, new AudioService(paths, settings), new NoAsr(), Voice);
            Engine.SetMeetingPageSpeakerLabelsEnabled(true);
        }

        internal Recording Add(int seconds, string name, MeetingPageProvider provider = MeetingPageProvider.WeCom,
            bool separateRoot = false)
        {
            var (recording, chunk) = Fixture();
            var start = DateTimeOffset.UnixEpoch.AddSeconds(seconds);
            var first = Store.SaveRecording(recording with
            {
                Name = $"part-{seconds}", ContentHash = Guid.NewGuid().ToString("N"), DurationMs = 4800,
                ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer,
                Capture = new(separateRoot ? Path.Combine(Directory.FullName, "other") : Directory.FullName,
                    "merged fixture", start, start.AddMilliseconds(4800), false)
                {
                    DingTalkSpeakerSamples = Samples(provider).Select(s => s.Name == null ? s : s with { Name = name }).ToArray()
                }
            });
            Store.SaveChunk(chunk with { Sha256 = Guid.NewGuid().ToString("N") });
            Store.SaveUtterances([MakeLine(chunk, 550, 3200)]);
            return first;
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Directory.Delete(true);
        }
    }

    [Theory]
    [InlineData(12, 12550)]
    [InlineData(300, 5350)]
    public async Task Merged_review_respects_actual_gap_limits_and_keeps_source_names_local(int second, int expectedStart)
    {
        await using var h = new MergedFixture();
        var a = h.Add(0, "测试甲");
        var b = h.Add(second, "测试乙", MeetingPageProvider.Feishu);
        var merged = await h.Engine.CombineRecordingsAsync([b.Id, a.Id]);

        var review = await h.Engine.GetReviewTranscriptAsync(merged.Id);
        Assert.True(review.HasMeetingPageAttribution);
        Assert.Equal(expectedStart, review.Utterances[1].StartMs);
        Assert.Equal(["测试甲", "测试乙"], review.Utterances.Select(x => x.MeetingPageSuggestion?.Name));
        Assert.Equal(["企业微信会议", "飞书会议"], review.Utterances.Select(x => x.MeetingPageSuggestion?.Source));
        Assert.All(review.Utterances, x =>
        {
            Assert.Null(x.PersonId);
            Assert.Null(x.MeetingPageSpeakerName);
            Assert.Equal("待核对", x.MeetingPageSuggestion?.Status);
        });
        Assert.All((await h.Engine.GetTranscriptAsync(merged.Id)).Utterances, x => Assert.Null(x.MeetingPageSuggestion));
        Assert.All(h.Store.GetUtterances(merged.Id), x => Assert.Null(x.MeetingPageSuggestion));
        var raw = (await h.Engine.GetMeetingSourceSnapshotsAsync()).Single(s => s.Recording.Recording.Id == merged.Id);
        Assert.All(raw.Recording.Chunks, x => Assert.Null(x.MergedOrigin));
        Assert.All(raw.Recording.Utterances, x =>
        {
            Assert.Null(x.MeetingPageSuggestion);
            Assert.Null(x.MeetingPageSpeakerName);
        });
        h.Engine.SetMeetingPageSpeakerLearningEnabled(true, true);
        await h.Engine.TryEnrollMeetingPageVoicesAsync(merged.Id, default);
        Assert.Empty(h.Voice.Pairs);
        var export = Path.Combine(h.Directory.FullName, "export.json");
        await h.Engine.ExportAsync(merged.Id, ExportFormat.Json, export);
        using var json = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(export));
        foreach (var l in json.RootElement.GetProperty("Utterances").EnumerateArray())
            Assert.Equal(System.Text.Json.JsonValueKind.Null, l.GetProperty("MeetingPageSuggestion").ValueKind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Merged_review_follows_source_revoke_and_has_an_independent_veto_even_without_capture(bool separateRoot)
    {
        await using var h = new MergedFixture();
        var a = h.Add(0, "测试甲");
        var b = h.Add(20, "测试乙", separateRoot: separateRoot);
        var merged = await h.Engine.CombineRecordingsAsync([a.Id, b.Id]);
        var stale = h.Store.GetRecording(merged.Id);
        Assert.Equal(separateRoot, stale.Capture == null);
        h.Engine.SetMeetingPageSpeakerLabelsEnabled(false);
        var disabled = await h.Engine.GetReviewTranscriptAsync(merged.Id);
        Assert.Contains("已关闭", disabled.SpeakerReview!.Evidence);
        Assert.All(disabled.Utterances, l => Assert.Null(l.MeetingPageSuggestion));

        h.Engine.SetMeetingPageSpeakerLabelsEnabled(true);
        Assert.Equal(1, await h.Engine.RevokeMeetingPageSpeakerLabelsAsync(a.Id));
        var after = await h.Engine.GetReviewTranscriptAsync(merged.Id);
        Assert.Null(after.Utterances[0].MeetingPageSuggestion);
        Assert.Equal("测试乙", after.Utterances[1].MeetingPageSuggestion?.Name);
        Assert.Equal(1, await h.Engine.RevokeMeetingPageSpeakerLabelsAsync(merged.Id));
        h.Store.SaveRecording(stale);
        var revoked = await h.Engine.GetReviewTranscriptAsync(merged.Id);
        Assert.Contains("撤销", revoked.SpeakerReview!.Evidence);
        Assert.False(revoked.HasMeetingPageAttribution);
        var export = (await h.Engine.GetMeetingSourceSnapshotsAsync()).Single(x => x.Recording.Recording.Id == merged.Id);
        Assert.False(export.Recording.Recording.MergedPageCandidatesRevoked);
        Assert.All(revoked.Utterances, l => Assert.Null(l.MeetingPageSuggestion));
        Assert.Equal("测试乙", (await h.Engine.GetReviewTranscriptAsync(b.Id)).Utterances.Single().MeetingPageSpeakerName);
        Assert.Equal(0, await h.Engine.RevokeMeetingPageSpeakerLabelsAsync(merged.Id));
    }

    [Fact]
    public async Task Merged_review_ignores_source_after_a_speaker_exclusion_and_rechecks_person_changes()
    {
        await using var h = new MergedFixture();
        var a = h.Add(0, "测试甲");
        var b = h.Add(20, "测试乙");
        var merged = await h.Engine.CombineRecordingsAsync([a.Id, b.Id]);
        var first = h.Store.GetUtterances(a.Id).Single();
        await h.Engine.SetSpeakerExclusionAsync(a.Id, TranscriptSpeechFilter.Key(first)!, true);
        var second = h.Store.GetUtterances(b.Id).Single();
        h.Store.SaveUtterances([second with { IsLocked = true, ManualPersonId = Guid.NewGuid(), IdentitySource = IdentitySource.Manual }]);
        var after = await h.Engine.GetReviewTranscriptAsync(merged.Id);
        Assert.All(after.Utterances, l => Assert.Null(l.MeetingPageSuggestion));
        Assert.Equal(2, after.Utterances.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Merged_review_rechecks_corrections_to_other_members_of_the_original_group(bool clustered)
    {
        await using var h = new MergedFixture();
        var a = h.Add(0, "测试甲");
        var b = h.Add(20, "测试丙");
        var other = Guid.NewGuid();
        h.Voice.Profiles = [new(other, "测试乙", 0, null)];
        var chunk = h.Store.GetChunks(a.Id).Single();
        var first = h.Store.GetUtterances(a.Id).Single() with { MeetingSpeakerKey = clustered ? "original" : null };
        var later = MakeLine(chunk, 3800, 4700, clustered ? "another-local-id" : "remote") with
        {
            Index = 1, MeetingSpeakerKey = first.MeetingSpeakerKey
        };
        h.Store.SaveUtterances([first, later]);
        var merged = await h.Engine.CombineRecordingsAsync([a.Id, b.Id]);
        var before = await h.Engine.GetReviewTranscriptAsync(merged.Id);
        Assert.Equal("测试甲", before.Utterances[0].MeetingPageSuggestion?.Name);
        var mergedHistory = System.Text.Json.JsonSerializer.Serialize(h.Store.GetUtterances(merged.Id));

        var corrected = later with { ManualPersonId = other, IsLocked = true, IdentitySource = IdentitySource.Manual };
        h.Store.SaveUtterances([corrected]);
        var source = await h.Engine.GetReviewTranscriptAsync(a.Id);
        Assert.Null(source.Utterances.Single(line => line.Id == first.Id).MeetingPageSpeakerName);
        var review = await h.Engine.GetReviewTranscriptAsync(merged.Id);
        Assert.Null(review.Utterances[0].MeetingPageSuggestion);
        Assert.Null(review.Utterances[1].MeetingPageSuggestion);
        Assert.Equal("测试丙", review.Utterances[2].MeetingPageSuggestion?.Name);

        // An unrelated current group in the same original must not suppress the valid hint.
        h.Store.SaveUtterances([corrected with { MeetingSpeakerKey = "unrelated" }]);
        var separate = await h.Engine.GetReviewTranscriptAsync(merged.Id);
        Assert.Equal("测试甲", separate.Utterances[0].MeetingPageSuggestion?.Name);
        Assert.Equal(mergedHistory, System.Text.Json.JsonSerializer.Serialize(h.Store.GetUtterances(merged.Id)));
    }

    [Fact]
    public async Task Merged_review_does_not_trust_unanchored_time_or_stale_source_audio()
    {
        await using var h = new MergedFixture();
        var a = h.Add(0, "测试甲");
        var b = h.Add(20, "测试乙");
        var merged = await h.Engine.CombineRecordingsAsync([a.Id, b.Id]);
        var chunks = h.Store.GetChunks(merged.Id);
        // Simulate two legacy copies with matching source audio chunks.
        foreach (var c in chunks) h.Store.SaveChunk(c with { MergedOrigin = null });
        Assert.All((await h.Engine.GetReviewTranscriptAsync(merged.Id)).Utterances, l => Assert.NotNull(l.MeetingPageSuggestion));
        var line = h.Store.GetUtterances(merged.Id).First(l => l.ChunkId == chunks[0].Id);
        h.Store.SaveUtterances([line with { StartMs = line.StartMs + 17 }]);
        h.Store.SaveChunk(h.Store.GetChunks(b.Id).Single() with { Sha256 = "replacement" });
        Assert.All((await h.Engine.GetReviewTranscriptAsync(merged.Id)).Utterances, l => Assert.Null(l.MeetingPageSuggestion));
    }

    [Fact]
    public void A_ready_part_requires_its_exact_clock_and_hash_and_never_names_an_overlapping_source()
    {
        var (part, chunk) = Fixture();
        var source = part with { ContentHash = "content", State = RecordingState.Ready,
            Capture = part.Capture! with { DingTalkSpeakerSamples = Samples(MeetingPageProvider.Feishu) } };
        var merged = part with { Id = Guid.NewGuid(), Capture = null, SegmentRecordingIds = [Guid.NewGuid(), part.Id] };
        var other = chunk with { Id = Guid.NewGuid(), RecordingId = merged.Id, SourceRecordingId = merged.SegmentRecordingIds![0] };
        var copy = chunk with { RecordingId = merged.Id, SourceRecordingId = source.Id,
            StartSample = 12000 * 16, MergedOrigin = MergedChunkOrigin.From("content", chunk) };
        var line = MakeLine(copy, 550, 3200) with { StartMs = 12550, EndMs = 15200 };
        MergedPageReview Read(Chunk selected, Chunk preceding, Utterance target) =>
            MergedPageReview.Build(merged, [preceding, selected], [target], [target],
                [new(source, [], [])], _ => true, new Dictionary<Guid,string>(), default);
        Assert.Single(Read(copy, other, line).Labels);
        Assert.Empty(Read(copy with { MergedOrigin = null }, other, line).Labels);
        Assert.Empty(Read(copy with { MergedOrigin = MergedChunkOrigin.From("not this audio", chunk) }, other, line).Labels);
        Assert.Empty(Read(copy with { Sha256 = "different" }, other, line).Labels);
        Assert.Empty(Read(copy with { Channel = AudioChannel.Microphone }, other, line).Labels);
        Assert.Empty(Read(copy with { SampleCount = copy.SampleCount - 1 }, other, line).Labels);
        Assert.Empty(Read(copy, other with { StartSample = 12800 * 16 }, line).Labels);
        Assert.Empty(Read(copy, other, line with { IsLocked = true }).Labels);
        Assert.Empty(Read(copy, other, line with { RejectedVoicePersonIds = [Guid.NewGuid()] }).Labels);
        Assert.Empty(Read(copy, other, line with { ExplicitlyClearedIdentity = true }).Labels);

        // A marker at 1.6 seconds of the source belongs to the line at 13.6 seconds of the merge.
        var samples = Samples(MeetingPageProvider.Feishu).Select(s => s.AtMs == 1600
            ? new DingTalkSpeakerSample(1600, false, null) { WrongOutputUntilMs = 1620 } : s).ToArray();
        source = source with { Capture = source.Capture! with { DingTalkSpeakerSamples = samples } };
        var mismatch = Read(copy, other, line);
        Assert.Empty(mismatch.Labels);
        Assert.Equal(line.Id, Assert.Single(mismatch.WrongOutput!));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("revoked-merge")]
    [InlineData("revoked-part")]
    public async Task Hiding_merged_names_cannot_restore_a_group_hint_during_wrong_output(string mode)
    {
        await using var h = new MergedFixture();
        var first = h.Add(0, "前段");
        var part = h.Add(15, "不再显示的姓名");
        h.Store.SaveRecording(first with { Capture = first.Capture! with { DingTalkSpeakerSamples = null } });
        var frames = part.Capture!.DingTalkSpeakerSamples!.Select(s => s.AtMs is >= 2000 and < 4000
            ? new DingTalkSpeakerSample(s.AtMs, false, null) { WrongOutputUntilMs = s.AtMs == 2000 ? 4000 : 0 } : s).ToArray();
        h.Store.SaveRecording(part with { Capture = part.Capture with { DingTalkSpeakerSamples = frames } });
        var merged = await h.Engine.CombineRecordingsAsync([first.Id, part.Id]);
        var chunk = h.Store.GetChunks(merged.Id).Single(c => c.SourceRecordingId == part.Id);
        var person = Guid.NewGuid();
        h.Voice.Profiles = [new(person, "已确认人物", 0, null)];
        var original = h.Store.GetUtterances(merged.Id).Single(l => l.ChunkId == chunk.Id);
        Utterance Turn(int index, int start, int end) => original with
        {
            Id = index == 0 ? original.Id : Guid.NewGuid(), Index = index, MeetingSpeakerKey = "same", RawSpeakerId = "a",
            StartMs = chunk.StartMs + start, EndMs = chunk.StartMs + end, LocalStartMs = start, LocalEndMs = end
        };
        var anchor = Turn(0, 500, 1700) with { ManualPersonId = person, IdentitySource = IdentitySource.Manual, IsLocked = true };
        var blocked = Turn(1, 2200, 3900);
        var clean = Turn(2, 4100, 4600);
        h.Store.SaveUtterances([anchor, blocked, clean]);
        var before = await h.Engine.GetReviewTranscriptAsync(merged.Id);
        Assert.False(before.SpeakerReview!.Matches.ContainsKey(blocked.Id));
        Assert.Equal(person, before.SpeakerReview.Matches[clean.Id].PersonId);
        if (mode == "disabled") h.Engine.SetMeetingPageSpeakerLabelsEnabled(false);
        else await h.Engine.RevokeMeetingPageSpeakerLabelsAsync(mode == "revoked-part" ? part.Id : merged.Id);
        var review = await h.Engine.GetReviewTranscriptAsync(merged.Id);
        Assert.False(review.SpeakerReview!.Matches.ContainsKey(blocked.Id));
        Assert.Equal(person, review.SpeakerReview.Matches[clean.Id].PersonId);
        var projected = Assert.Single(h.Store.ReadMergedPageSources(merged.Id, mode != "disabled", default));
        Assert.Empty(projected.Lines);
        Assert.Equal(new DingTalkSpeakerSample(2000, false, null) { WrongOutputUntilMs = 4000 },
            Assert.Single(projected.Recording.Capture!.DingTalkSpeakerSamples!));
        Assert.Null(h.Store.GetPartWithoutPageSamples(part.Id).Capture!.DingTalkSpeakerSamples);
        Assert.Contains("会议输出不一致", review.SpeakerReview.Detail);
        Assert.False(review.HasMeetingPageAttribution);
        Assert.All(review.Utterances, l =>
        {
            Assert.Null(l.MeetingPageSuggestion);
            Assert.Null(l.MeetingPageSpeakerName);
        });
    }

    [Fact]
    public async Task Anonymous_route_markers_survive_a_merge_without_offering_page_labels_or_learning()
    {
        await using var h = new MergedFixture();
        var first = h.Add(0, "测试甲");
        var second = h.Add(15, "测试乙");
        h.Store.SaveRecording(first with { Capture = first.Capture! with { DingTalkSpeakerSamples = null } });
        h.Store.SaveRecording(second with { Capture = second.Capture! with
        {
            DingTalkSpeakerSamples = [new(2000, false, null) { WrongOutputUntilMs = 4000 }]
        } });
        var merged = await h.Engine.CombineRecordingsAsync([first.Id, second.Id]);
        h.Engine.SetMeetingPageSpeakerLearningEnabled(true, true);
        foreach (var id in new[] { second.Id, merged.Id })
        {
            var review = await h.Engine.GetReviewTranscriptAsync(id);
            Assert.False(review.HasMeetingPageAttribution);
            Assert.Contains("会议输出不一致", review.SpeakerReview!.Detail);
            Assert.All(review.Utterances, l => Assert.Null(l.MeetingPageSuggestion));
            await h.Engine.TryEnrollMeetingPageVoicesAsync(id, default);
        }
        Assert.Empty(h.Voice.Pairs);
    }

    [Fact]
    public async Task Changed_page_samples_still_invalidate_a_pending_merge()
    {
        await using var h = new MergedFixture();
        var a = h.Add(0, "测试甲");
        var b = h.Add(15, "测试乙");
        var input = new MergeInput(a, h.Store.GetChunks(a.Id), null);
        h.Store.SaveRecording(a with { Capture = a.Capture! with { DingTalkSpeakerSamples = Samples(MeetingPageProvider.Feishu) } });
        var target = new Recording(Guid.NewGuid(), "fixture", "merged", null, "config", RecordingState.Completed)
            { SegmentRecordingIds = [a.Id, b.Id] };
        var copied = input.Chunks.Single() with { RecordingId = target.Id, Id = Guid.NewGuid(), SourceRecordingId = a.Id };
        var error = Assert.Throws<InvalidOperationException>(() => h.Store.SaveCombinedRecording(target, [copied],
            new Dictionary<Guid,(Guid,long)>(), [input]));
        Assert.Contains("合并期间已变化", error.Message);
        Assert.Null(h.Store.FindRecording(target.Id));
    }
}
