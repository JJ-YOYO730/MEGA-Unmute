using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Tests;

public sealed partial class ConfirmedPersonAssignmentTests
{
    private const string SpeakerThree = "meeting:chunk:fixture:3";

    [Fact]
    public async Task OneManualConfirmationNamesNineOverlapsAcrossFourChunksWithoutLearningTheirVoices()
    {
        await using var fixture = new Fixture(backfill: true);
        var person = Guid.NewGuid();
        fixture.Voice.PersonIds.Add(person);
        fixture.Voice.PersistRegistrations = true;
        var chunks = Enumerable.Range(0, 4).Select(i => fixture.AddChunk(i, fingerprinted: true)).ToArray();
        var clean = fixture.Line(chunks[0], 0, 0, 4000) with { MeetingSpeakerKey = SpeakerThree };
        var targets = Enumerable.Range(0, 9).Select(i =>
        {
            var start = 5000 + i / 4 * 4500;
            return fixture.Line(chunks[i % 4], 1 + i / 4, start, start + 4000) with
            {
                RawSpeakerId = (i % 4).ToString(), MeetingSpeakerNumber = 3, MeetingSpeakerKey = SpeakerThree, IsOverlapping = true
            };
        }).ToArray();
        fixture.Store.SaveUtterances([clean, .. targets]);

        var result = await fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId, [clean.Id], person, true);

        Assert.Equal(1, result.SampleCount);
        var current = fixture.Store.GetUtterances(fixture.RecordingId).ToDictionary(l => l.Id);
        Assert.All(targets, target => AssertGroupOverlap(current[target.Id], person));
        Assert.Equal(IdentitySource.Manual, current[clean.Id].IdentitySource);
        var learned = Assert.Single(fixture.Voice.Enrollments);
        Assert.Equal(new TimeRange(0, 4000), Assert.Single(learned.Ranges));
        Assert.Equal(clean.Id, Assert.Single(learned.Components).UtteranceId);
        await fixture.RestartAsync();
        Assert.All(fixture.Voice.Enrollments, request =>
            Assert.All(request.Components, part => Assert.Equal(clean.Id, part.UtteranceId)));
        Assert.Empty(fixture.Engine.GetEnrollmentCandidates(person, fixture.Voice.Samples));
    }

    [Fact]
    public async Task GroupInheritanceRespectsSpeakerKeyRecordingAndExplicitActionsAndReconcilesCorrections()
    {
        await using var fixture = new Fixture();
        var person = Guid.NewGuid();
        var corrected = Guid.NewGuid();
        var chunk = fixture.AddChunk(0);
        var second = fixture.AddChunk(1);
        var otherMeeting = fixture.AddOtherMeetingChunk();
        Utterance Member(Chunk source, int index) => fixture.Line(source, index, 1200 * index, 1200 * index + 900)
            with { MeetingSpeakerKey = SpeakerThree, MeetingSpeakerNumber = 3, IsOverlapping = true };
        var anchor = Member(chunk, 0);
        var sibling = Member(second, 0);
        var locked = Member(second, 1) with { IsLocked = true };
        var cleared = Member(second, 2) with { ExplicitlyClearedIdentity = true };
        var rejected = Member(second, 3) with { RejectedVoicePersonIds = [person] };
        var reviewed = Member(second, 8) with { RejectedVoicePersonIds = [Guid.NewGuid()] };
        var clean = Member(second, 4) with { IsOverlapping = false };
        var otherKey = Member(second, 5) with { MeetingSpeakerKey = "meeting:another" };
        var differentRecording = Member(otherMeeting, 0);
        fixture.Store.SaveUtterances([anchor, sibling, locked, cleared, rejected, reviewed, clean, otherKey, differentRecording]);
        async Task Confirm(Utterance row, Guid? id) => await fixture.Engine.ConfirmPersonAssignmentAsync(
            fixture.RecordingId, [row.Id], id, true, learnVoice: false);
        Utterance Read(Utterance row) => fixture.Store.GetUtterances(row.RecordingId).Single(x => x.Id == row.Id);

        await Confirm(anchor, person);
        AssertGroupOverlap(Read(sibling), person);
        foreach (var excluded in new[] { locked, cleared, rejected, reviewed, clean, otherKey, differentRecording })
            Assert.Null(Read(excluded).PersonId);
        await Confirm(anchor, corrected);
        AssertGroupOverlap(Read(sibling), corrected);
        await Confirm(clean, person); // Two independently confirmed owners make the group ambiguous.
        Assert.Null(Read(sibling).PersonId);
        Assert.Equal(person, Read(clean).ManualPersonId);
        Assert.Equal(corrected, Read(anchor).ManualPersonId);
        await Confirm(clean, null);
        AssertGroupOverlap(Read(sibling), corrected);
        await Confirm(sibling, null);
        await Confirm(anchor, person);
        Assert.Null(Read(sibling).PersonId);
        Assert.True(Read(sibling).ExplicitlyClearedIdentity);
    }

    [Fact]
    public async Task MeetingVoiceMatchNamesUnmatchedOverlapsWithoutMakingEnrollmentSamples()
    {
        await using var fixture = new Fixture();
        var person = Guid.NewGuid();
        var reference = fixture.AddOtherMeetingChunk();
        fixture.Voice.Samples.Add(new(Guid.NewGuid(), person, reference.RecordingId, "reference", [], "fixture", "fixture", DateTimeOffset.UtcNow));
        var chunks = new[] { fixture.AddChunk(0, true), fixture.AddChunk(1, true) };
        foreach (var chunk in chunks)
        {
            var clean = fixture.Line(chunk, 0, 0, 5000);
            var overlap = fixture.Line(chunk, 1, 6000, 6800) with { IsOverlapping = true };
            fixture.Store.SaveUtterances([clean, overlap]);
        }
        await fixture.Engine.RematchAsync(fixture.RecordingId);
        var rows = fixture.Store.GetUtterances(fixture.RecordingId);
        Assert.Single(rows.Select(l => l.MeetingSpeakerKey).Distinct());
        Assert.All(rows.Where(l => l.IsOverlapping), l => AssertGroupOverlap(l, person));
        Assert.All(rows.Where(l => !l.IsOverlapping), l =>
        {
            Assert.Equal(person, l.SuggestedPersonId);
            Assert.Equal(IdentitySource.Suggested, l.IdentitySource);
            Assert.Null(l.GroupInheritedPersonId);
        });
        Assert.Empty(fixture.Voice.Enrollments);
    }

    private static void AssertGroupOverlap(Utterance row, Guid person)
    {
        Assert.True(row.IsOverlapping);
        Assert.Equal(person, row.PersonId);
        Assert.Equal(person, row.GroupInheritedPersonId);
        Assert.Equal(IdentitySource.GroupInherited, row.IdentitySource);
        Assert.Null(row.ManualPersonId);
        Assert.Null(row.SuggestedPersonId);
        Assert.False(row.IsLocked);
    }

    [Fact]
    public async Task AMatchedMeetingGroupCanNameAnOverlapEvenWhenNoIndividualLineGetsADirectMatch()
    {
        await using var fixture = new Fixture();
        var flagged = fixture.Line(fixture.AddChunk(0), 0, 0, 4000) with { RecognitionWarning = "听辨疑点" };
        var target = fixture.Line(fixture.AddChunk(1), 0, 0, 1000) with { IsOverlapping = true };
        fixture.Store.SaveUtterances([flagged, target]);
        var owner = Guid.NewGuid();
        void Apply(Guid? matched, Guid? advisory)
        {
            var decision = new MeetingVoiceDecision(SpeakerThree, 3, null, advisory, null) { MeetingMatchedPersonId = matched };
            fixture.Store.ApplyMeetingVoiceDecisions(fixture.RecordingId,
                new Dictionary<Guid, MeetingVoiceDecision> { [flagged.Id] = decision, [target.Id] = decision },
                false, DateTimeOffset.UtcNow);
        }
        var read = () => fixture.Store.GetUtterances(fixture.RecordingId).ToDictionary(line => line.Id);
        Apply(null, owner);
        Assert.Null(read()[target.Id].PersonId);
        Apply(owner, null);
        var current = read();
        Assert.Null(current[flagged.Id].PersonId);
        AssertGroupOverlap(current[target.Id], owner);
        Apply(null, null);
        Assert.Null(read()[target.Id].PersonId);
        Assert.Empty(fixture.Voice.Enrollments);
    }

    [Fact]
    public async Task AnAdvisoryAStaleMatchOrAnIdentityConfirmedForOnlyOneClipCannotNameOtherOverlaps()
    {
        await using var fixture = new Fixture();
        var person = Guid.NewGuid();
        var chunk = fixture.AddChunk(0);
        var anchor = fixture.Line(chunk, 0, 0, 4000) with { MeetingSpeakerKey = SpeakerThree };
        var target = fixture.Line(chunk, 1, 5000, 6000) with { MeetingSpeakerKey = SpeakerThree, IsOverlapping = true };
        var selected = fixture.Line(chunk, 2, 8000, 9000) with { MeetingSpeakerKey = "meeting:other" };
        fixture.Store.SaveUtterances([target, selected]);
        foreach (var evidence in new[]
        {
            anchor with { AdvisoryPersonId = person },
            anchor with { IdentitySource = IdentitySource.Suggested, SuggestedPersonId = person, VoiceRecheckPending = true },
            anchor with { IdentitySource = IdentitySource.Manual, ManualPersonId = person, VoiceConfirmationBasis = "manual-clip", IsOverlapping = true }
        })
        {
            fixture.Store.SaveUtterances([evidence]);
            await fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId, [selected.Id], Guid.NewGuid(), true, learnVoice: false);
            Assert.Null(fixture.Store.GetUtterances(fixture.RecordingId).Single(row => row.Id == target.Id).PersonId);
        }
    }

    [Fact]
    public async Task InheritedOverlapCannotSupplyAnOtherwiseUsableSliceToVoiceExtraction()
    {
        await using var fixture = new Fixture();
        var chunk = fixture.AddChunk(0, true);
        var anchor = fixture.Line(chunk, 0, 0, 4000) with { MeetingSpeakerKey = SpeakerThree };
        var main = fixture.Line(chunk, 1, 6000, 15000) with { MeetingSpeakerKey = SpeakerThree, IsOverlapping = true };
        var reply = fixture.Line(chunk, 2, 6000, 6500) with { RawSpeakerId = "interruption", IsOverlapping = true };
        var person = Guid.NewGuid();
        fixture.Store.SaveUtterances([anchor, main, reply]);
        Assert.Single(AgentEngine.CleanOverlapSlices(main, [anchor, main, reply], chunk, 400));

        await fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId, [anchor.Id], person, true);
        AssertGroupOverlap(fixture.Store.GetUtterances(fixture.RecordingId).Single(row => row.Id == main.Id), person);
        await fixture.Engine.RematchAsync(fixture.RecordingId);
        Assert.NotEmpty(fixture.Voice.ExtractionRequests);
        Assert.All(fixture.Voice.ExtractionRequests.SelectMany(r => r.Ranges), r => Assert.True(r.EndMs <= 4000));
        Assert.All(fixture.Voice.Enrollments.SelectMany(r => r.Components), part => Assert.Equal(anchor.Id, part.UtteranceId));
    }

    [Fact]
    public void InheritedRemoteNameCannotChangeMicrophoneFilteringOrRestoreAnEcho()
    {
        var rec = new Recording(Guid.NewGuid(), "stereo", null, null, "cfg", RecordingState.Completed);
        var person = Guid.NewGuid();
        var mic = new Chunk(Guid.NewGuid(), rec.Id, 0, "cfg", "", 0, 320000, 16000, "", ChunkState.Completed)
            { Channel = AudioChannel.Microphone, MicrophoneSelfPersonId = Guid.NewGuid() };
        var computer = mic with { Id = Guid.NewGuid(), Channel = AudioChannel.Computer, MicrophoneSelfPersonId = null };
        var remote = new Utterance(Guid.NewGuid(), rec.Id, computer.Id, 0, "remote", null, "3", 0, 6000, 0, 6000);
        var mixed = remote with { Id = Guid.NewGuid(), ChunkId = mic.Id, IsOverlapping = true };
        var echo = mixed with { Id = Guid.NewGuid(), IsVerifiedWeakEcho = true, ConfirmedEchoOfUtteranceId = remote.Id };
        var before = TranscriptSpeechProjection.Build(rec, [mic, computer], [remote, mixed, echo]);
        Utterance Inherit(Utterance line) => line with { GroupInheritedPersonId = person, IdentitySource = IdentitySource.GroupInherited };
        var after = TranscriptSpeechProjection.Build(rec, [mic, computer], [remote, Inherit(mixed), Inherit(echo)]);
        Assert.Equal(before.Visible.Select(row => row.Id), after.Visible.Select(row => row.Id));
        Assert.Equal(MicrophoneReviewState.Hidden, after.MicrophoneReview[echo.Id]);
        Assert.Equal(MicrophoneReviewState.Unconfirmed, after.MicrophoneReview[mixed.Id]);
    }
}
