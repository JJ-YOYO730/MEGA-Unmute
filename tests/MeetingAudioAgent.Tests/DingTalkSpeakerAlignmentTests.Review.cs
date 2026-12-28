using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Tests;

public sealed partial class DingTalkSpeakerAlignmentTests
{
    [Fact]
    public void Page_conflicts_veto_the_same_group_but_not_a_different_source_or_another_raw_speaker()
    {
        var (_, chunk) = Fixture();
        var one = MakeLine(chunk, 600, 3000) with { MeetingSpeakerKey = "group" };
        var two = MakeLine(chunk, 3100, 3900) with { MeetingSpeakerKey = "group", Index = 1 };
        var other = MakeLine(chunk, 4000, 4700, "distinct") with { MeetingSpeakerKey = "other", Index = 2 };
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var people = new Dictionary<Guid, string> { [alice] = "甲", [bob] = "乙" };
        var proof = new MeetingPageSpeakerLabel("甲", MeetingPageProvider.WeCom, true) { Lane = AudioChannel.Computer };
        var labels = new Dictionary<Guid, MeetingPageSpeakerLabel> { [one.Id] = proof, [other.Id] = proof };
        foreach (var blocked in new[] { two with { ManualPersonId = bob }, two with { AdvisoryPersonId = bob },
                     two with { RejectedVoicePersonIds = [alice] }, two with { MeetingMatchedPersonId = bob } })
        {
            var issues = new HashSet<Guid>();
            var result = MeetingPageConflicts.Screen(labels, [chunk], [one, blocked, other], people, issues);
            Assert.Equal(other.Id, Assert.Single(result).Key);
            Assert.Equal(one.Id, Assert.Single(issues));
        }
        Assert.Empty(MeetingPageConflicts.Screen(labels, [chunk with { MicrophoneSelfPersonId = alice }], [one, two, other], people));
        var independent = two with { ChunkId = Guid.NewGuid(), ManualPersonId = bob };
        Assert.Equal(2, MeetingPageConflicts.Screen(labels, [chunk], [one, independent, other], people).Count);
    }

    [Fact]
    public void Review_recommends_only_nearby_uncontested_turns_in_the_same_local_and_meeting_group()
    {
        var (recording, chunk) = Fixture();
        var person = Guid.NewGuid();
        var a = MakeLine(chunk, 500, 1700) with
            { ManualPersonId = person, IdentitySource = IdentitySource.Manual, IsLocked = true, MeetingSpeakerKey = "m" };
        var b = MakeLine(chunk, 2200, 3900) with { MeetingSpeakerKey = "m" };
        var people = new Dictionary<Guid, string> { [person] = "甲" };
        SpeakerReviewSummary Recommend(params Utterance[] lines) =>
            SpeakerReviewSummary.Build(recording, [chunk], lines, people, new HashSet<Guid>(), true, true, null);
        var suggested = Recommend(a, b);
        Assert.Equal(SpeakerReviewKind.Manual, suggested.Kind(a));
        Assert.Equal(SpeakerReviewKind.Candidate, suggested.Kind(b));
        Assert.Equal(person, Assert.Single(suggested.Matches).Value.PersonId);
        Assert.Null(b.PersonId);
        foreach (var ineligible in new[] { b with { MeetingSpeakerKey = "other" }, b with { RawSpeakerId = "different" },
                     b with { ChunkId = Guid.NewGuid() }, b with { IsOverlapping = true }, b with { IsLocked = true },
                     b with { ExplicitlyClearedIdentity = true }, b with { RejectedVoicePersonIds = [person] },
                     b with { StartMs = 35000, EndMs = 39000 }, b with { RecognitionWarning = "不可靠" } })
            Assert.Empty(Recommend(a, ineligible).Matches);
        Assert.Empty(Recommend(a with { PossibleStereoEchoOfUtteranceId = Guid.NewGuid() }, b).Matches);
        Assert.Empty(Recommend(a with { VerifiedMicrophonePersonId = Guid.NewGuid() }, b).Matches);
        var remote = chunk with { Id = Guid.NewGuid(), Index = 1 };
        var contrary = MakeLine(remote, 5300, 7600, "new-raw-id") with
            { MeetingSpeakerKey = "m", ManualPersonId = Guid.NewGuid(), IdentitySource = IdentitySource.Manual };
        SpeakerReviewSummary Across(Chunk different) => SpeakerReviewSummary.Build(recording, [chunk, different],
            [a, b, contrary], people, new HashSet<Guid>(), true, true, null);
        Assert.Empty(Across(remote).Matches);
        Assert.Equal(b.Id, Assert.Single(Across(remote with { SourceRecordingId = Guid.NewGuid() }).Matches).Key);
        var concurrent = MakeLine(chunk, 1400, 1600) with { RawSpeakerId = "interruption" };
        Assert.Empty(Recommend(a, concurrent, b).Matches);
        Assert.Empty(Recommend(a, concurrent with { StartMs = 2400, EndMs = 2500 }, b).Matches);
        var c = a with { Id = Guid.NewGuid(), ManualPersonId = Guid.NewGuid(), Index = 3 };
        Assert.Empty(Recommend(a, b, c).Matches);
        people[Guid.NewGuid()] = " 甲 ";
        Assert.Empty(Recommend(a, b).Matches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Wrong_route_is_neither_a_source_nor_a_target_for_manual_group_recommendations(bool badAnchor)
    {
        var (recording, chunk) = Fixture();
        var person = Guid.NewGuid();
        var anchor = MakeLine(chunk, 500, 1700) with
            { ManualPersonId = person, IdentitySource = IdentitySource.Manual, IsLocked = true, MeetingSpeakerKey = "m" };
        var target = MakeLine(chunk, 2200, 3900) with { MeetingSpeakerKey = "m" };
        var at = badAnchor ? 1600 : 2400;
        var frames = Samples().Select(s => s.AtMs == at
            ? new DingTalkSpeakerSample(at, false, null) { WrongOutputUntilMs = at + 20 } : s).ToArray();
        var review = SpeakerReviewSummary.Build(recording with { Capture = recording.Capture! with { DingTalkSpeakerSamples = frames } },
            [chunk], [target, anchor], new Dictionary<Guid, string> { [person] = "甲" }, new HashSet<Guid>(), true, true, null);
        Assert.Empty(review.Matches);
        Assert.Equal(SpeakerReviewKind.Manual, review.Kind(anchor));
        Assert.Equal(person, anchor.PersonId);
        Assert.Contains("会议输出不一致", review.Detail);
    }

    [Fact]
    public void A_page_hint_cannot_choose_between_homonyms_or_override_a_voice_rejection()
    {
        var (recording, chunk) = Fixture();
        var person = Guid.NewGuid();
        var people = new Dictionary<Guid, string>();
        var line = MakeLine(chunk, 550, 3200) with
            { MeetingPageSuggestion = new("甲", "企业微信会议", MeetingPageSuggestionKind.MergedSegment) };
        SpeakerReviewSummary Review(Utterance l) =>
            SpeakerReviewSummary.Build(recording, [chunk], [l], people, new HashSet<Guid>(), true, true, null);
        Assert.Null(Assert.Single(Review(line).Matches).Value.PersonId);
        people[person] = "甲";
        Assert.Equal(person, Assert.Single(Review(line).Matches).Value.PersonId);
        Assert.Empty(Review(line with { RejectedVoicePersonIds = [person] }).Matches);
        people[Guid.NewGuid()] = "甲";
        Assert.Empty(Review(line).Matches);
        Assert.Equal(SpeakerReviewKind.Candidate, Review(line).Kind(line));
    }

    [Theory]
    [InlineData(nameof(PageSamplingIssue.DisabledAtStop), "录音结束时")]
    [InlineData(nameof(PageSamplingIssue.NoReader), "未接入会议页面")]
    [InlineData(nameof(PageSamplingIssue.NoObservation), "未完成")]
    [InlineData(nameof(PageSamplingIssue.WindowUnavailable), "未能读取会议窗口")]
    [InlineData(nameof(PageSamplingIssue.NoName), "页面可读")]
    [InlineData(nameof(PageSamplingIssue.Filtered), "未通过")]
    public async Task No_name_diagnostics_survive_registration_but_are_not_sent_to_minutes(string issue, string explanation)
    {
        await using var h = new MergedFixture();
        var expected = Enum.Parse<PageSamplingIssue>(issue);
        var archive = h.Directory.CreateSubdirectory("archive").FullName;
        var path = Path.Combine(archive, "synthetic.mp3");
        var id = Guid.NewGuid();
        await File.WriteAllBytesAsync(path, id.ToByteArray());
        var start = DateTimeOffset.UnixEpoch;
        var input = new CapturedAudio(id, path, archive, "test", start, start.AddSeconds(90), TimeSpan.FromSeconds(90))
        {
            Screening = new(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(id.ToByteArray())), null, null),
            // An impossible timestamp is rejected during normalization.
            SpeakerPageIssue = expected == PageSamplingIssue.Filtered ? default : expected,
            DingTalkSpeakerSamples = expected == PageSamplingIssue.Filtered ? [new(91000, true, "测试姓名")] : null
        };
        Assert.Equal(id, await h.Engine.RegisterCapturedRecordingAsync(input));
        var stored = h.Store.GetRecording(id);
        Assert.Equal(expected, stored.Capture!.SpeakerPageIssue);
        Assert.Null(stored.Capture.DingTalkSpeakerSamples);
        Assert.Contains(explanation, (await h.Engine.GetReviewTranscriptAsync(id)).SpeakerReview!.Evidence);
        var snapshot = Assert.Single(await h.Engine.GetMeetingSourceSnapshotsAsync());
        Assert.Equal(PageSamplingIssue.Unknown, snapshot.Recording.Recording.Capture!.SpeakerPageIssue);
        Assert.DoesNotContain("SpeakerPageIssue", System.Text.Json.JsonSerializer.Serialize(snapshot.Recording.Recording));
        Assert.Equal(expected, h.Store.GetRecording(id).Capture!.SpeakerPageIssue);
    }

    [Fact]
    public void Missing_samples_do_not_imply_that_observation_was_off_or_the_window_was_unreadable()
    {
        var (recording, chunk) = Fixture();
        var line = MakeLine(chunk, 500, 3100);
        string Explanation(Recording r, Chunk c, bool dingTalk = true, bool others = true) =>
            SpeakerReviewSummary.Build(r, [c], [line], new Dictionary<Guid, string>(), new HashSet<Guid>(),
                dingTalk, others, null).Evidence;
        Assert.Contains("无法从现有记录判断", Explanation(recording with { Capture = recording.Capture! with { DingTalkSpeakerSamples = null } }, chunk));
        Assert.Contains("已关闭", Explanation(recording, chunk, false, false));
        Assert.Contains("已撤销", Explanation(recording with { Capture = recording.Capture! with { MeetingPageSpeakerLabelsRevoked = true } }, chunk));
        Assert.Contains("声道", Explanation(recording, chunk with { DingTalkLaneSilence = null }));
        Assert.Contains("钉钉", Explanation(recording, chunk));
    }
}
