using MeetingAudioAgent.Core.Meetings;
using Xunit;

namespace MeetingAudioAgent.Tests;

public sealed class MeetingParticipantsTests
{
    [Fact]
    public void EstimateIncludesMatchedSpeechButDoesNotCreditUnconfirmedGroupLines()
    {
        var self = Guid.NewGuid();
        var other = Guid.NewGuid();
        var confirmed = Line(0, 4_800, "周宁", "Manual", Person(self), 1);
        var matched = Line(1, 132_000, "周宁", "GroupInherited", Person(self), 1);
        var sameGroupPending = Line(0, 12_080, "说话人 1", "Unknown", "meeting-speaker:a", 1);
        var unassigned = Line(1, 88_560, "未知说话人", "Unknown");
        var colleague = Line(0, 156_080, "许舟", "Manual", Person(other), 2);
        var stats = MeetingParticipants.From(Source(confirmed, matched, sameGroupPending, unassigned, colleague));

        var mine = Assert.Single(stats.Speakers, speaker => speaker.PersonId == self);
        Assert.Equal(393_520, stats.TotalSpeechMs);
        Assert.Equal(35, stats.Share(mine.SpeechMs));
        Assert.Equal(4_800, mine.ConfirmedSpeechMs);
        Assert.Equal(new[] { confirmed.UtteranceId, matched.UtteranceId }, mine.LineIds);
        Assert.Equal(sameGroupPending.UtteranceId,
            Assert.Single(Assert.Single(stats.Speakers, speaker => speaker.Kind == MeetingParticipantKind.Pending).LineIds));
        Assert.Equal(unassigned.UtteranceId,
            Assert.Single(Assert.Single(stats.Speakers, speaker => speaker.Kind == MeetingParticipantKind.Unassigned).LineIds));
        Assert.DoesNotContain(stats.Speakers, speaker => speaker.Kind == MeetingParticipantKind.Anonymous);
    }

    [Fact]
    public void OnlyMeetingWideAnonymousGroupsAreShownIndividually()
    {
        var established = Line(0, 4000, "说话人 4", "Unknown", "meeting-speaker:stable", 4);
        var continued = established with { UtteranceId = Guid.NewGuid(), ChunkIndex = 1 };
        var lone = Line(0, 900, "说话人 8", "Unknown", "meeting-speaker:fragment", 8);
        var local = Line(0, 800, "片段1说话人5", "Unknown", "chunk:0:speaker:5");
        var otherLocal = Line(1, 1200, "片段2说话人5", "Unknown", "chunk:1:speaker:5");
        var stats = MeetingParticipants.From(Source(established, lone, local, continued, otherLocal));

        var group = Assert.Single(stats.Speakers, speaker => speaker.Kind == MeetingParticipantKind.Anonymous);
        Assert.Equal("说话人 4", group.Name);
        Assert.Equal(new[] { established.UtteranceId, continued.UtteranceId }, group.LineIds);
        var pending = Assert.Single(stats.Speakers, speaker => speaker.Kind == MeetingParticipantKind.Pending);
        Assert.Equal(new[] { lone.UtteranceId, local.UtteranceId, otherLocal.UtteranceId }, pending.LineIds);
    }

    [Fact]
    public void DistinctPeopleWithTheSameDisplayNameKeepSeparateShares()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var stats = MeetingParticipants.From(Source(
            Line(0, 3000, "李宁", "Manual", Person(first)),
            Line(0, 1000, "李宁", "Manual", Person(second))));

        Assert.Equal(2, stats.Speakers.Count);
        Assert.Equal(75, stats.Share(Assert.Single(stats.Speakers, speaker => speaker.PersonId == first).SpeechMs));
        Assert.Equal(25, stats.Share(Assert.Single(stats.Speakers, speaker => speaker.PersonId == second).SpeechMs));
    }

    private static MeetingTranscript Source(params MeetingLine[] lines) =>
        new(Guid.NewGuid(), "合成会议", null, null, null, "Asia/Shanghai", true, "", "fixture", lines);

    private static string Person(Guid id) => "person:" + id.ToString("N");

    private static MeetingLine Line(int chunk, long duration, string speaker, string identity, string? key = null, int? number = null)
    {
        var id = Guid.NewGuid();
        return new(id.ToString("N"), id, chunk, 0, 0, duration, speaker, identity, "有效发言", true, key)
        {
            MeetingSpeakerNumber = number
        };
    }
}
