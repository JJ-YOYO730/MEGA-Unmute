using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Tests;

public sealed partial class ConfirmedPersonAssignmentTests
{
    [Fact]
    public async Task Marking_speaker_review_noise_removes_only_the_review_group_without_voice_feedback()
    {
        await using var fixture = new Fixture();
        var first = fixture.AddChunk(0, fingerprinted: true);
        var second = fixture.AddChunk(1, fingerprinted: true);
        var another = fixture.AddOtherMeetingChunk();
        const string key = "meeting:repeated-group";
        var noise = fixture.Line(first, 0, 0, 7000) with { MeetingSpeakerKey = key };
        var continued = fixture.Line(second, 0, 0, 6000) with { MeetingSpeakerKey = key };
        var other = fixture.Line(another, 0, 0, 6000) with { MeetingSpeakerKey = key };
        var unnamed = fixture.Line(first, 1, 12_000, 14_000) with { RawSpeakerId = null };
        fixture.Store.SaveUtterances([noise, continued, other, unnamed]);
        var review = Assert.Single(fixture.Engine.GetSpeakerReviewCards(fixture.RecordingId));
        Assert.Equal(2, review.LineCount);

        var extra = fixture.Line(second, 1, 8500, 9000) with { MeetingSpeakerKey = key };
        fixture.Store.SaveUtterances([extra]);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Engine.MarkSpeakerReviewNoiseAsync(fixture.RecordingId, review.UtteranceId, review.NoiseScopeToken));
        Assert.Null(await fixture.Engine.GetSpeakerExclusionVersionAsync(fixture.RecordingId));

        var updated = Assert.Single(fixture.Engine.GetSpeakerReviewCards(fixture.RecordingId));
        Assert.Equal(review.UtteranceId, updated.UtteranceId);
        Assert.Equal(3, await fixture.Engine.MarkSpeakerReviewNoiseAsync(fixture.RecordingId, updated.UtteranceId, updated.NoiseScopeToken));
        Assert.Empty(fixture.Engine.GetSpeakerReviewCards(fixture.RecordingId));
        Assert.Equal(other.Id, Assert.Single((await fixture.Engine.GetTranscriptAsync(other.RecordingId)).Utterances).Id);
        Assert.Equal(unnamed.Id, Assert.Single((await fixture.Engine.GetTranscriptAsync(fixture.RecordingId)).Utterances).Id);
        Assert.Empty(fixture.Voice.Enrollments);
        Assert.Empty(fixture.Voice.MatchChecks);
        Assert.Empty(fixture.Voice.ExtractionChecks);
        Assert.All(fixture.Store.GetUtterances(fixture.RecordingId), line => Assert.Null(line.PersonId));

        HashSet<Guid> selection = [unnamed.Id];
        Assert.Equal(1, await fixture.Engine.MarkMeetingNoiseAsync(fixture.RecordingId, selection, TranscriptAssignmentScope.SelectedLines, selection));
        Assert.Empty((await fixture.Engine.GetTranscriptAsync(fixture.RecordingId)).Utterances);
    }

    [Fact]
    public async Task Two_meeting_groups_are_confirmed_as_one_transcript_speaker_without_voice_matching()
    {
        await using var f = new Fixture();
        var person = Guid.NewGuid();
        f.Voice.PersonIds.Add(person);
        var first = f.AddChunk(0);
        var second = f.AddChunk(1);
        var a = f.Line(first, 0, 0, 1000) with { MeetingSpeakerKey = "meeting-a", RawSpeakerId = null };
        var a2 = f.Line(second, 0, 0, 1000) with { MeetingSpeakerKey = "meeting-a", RawSpeakerId = "other-local-id" };
        var b = f.Line(second, 1, 1000, 2000) with { MeetingSpeakerKey = "meeting-b" };
        var locked = f.Line(second, 2, 2000, 3000) with { MeetingSpeakerKey = "meeting-b", IsLocked = true };
        var hidden = f.Line(second, 3, 3000, 4000) with { MeetingSpeakerKey = "meeting-a", RawSpeakerId = "excluded" };
        var cleared = f.Line(second, 4, 4000, 5000) with { MeetingSpeakerKey = "meeting-a", ExplicitlyClearedIdentity = true };
        var overlap = f.Line(second, 5, 5000, 6000) with { MeetingSpeakerKey = "meeting-a", IsOverlapping = true };
        f.Store.SaveUtterances([a, a2, b, locked, hidden, cleared, overlap]);
        await f.Engine.SetSpeakerExclusionAsync(f.RecordingId, TranscriptSpeechFilter.ChunkSpeakerKey(hidden)!, true);
        var doc = await f.Engine.GetTranscriptAsync(f.RecordingId);
        var seeds = new HashSet<Guid> { a.Id, b.Id };
        var scope = TranscriptAssignmentScope.MeetingSpeaker;
        var plan = TranscriptAssignmentTargets.Resolve(doc.Utterances, seeds, scope, person);
        Assert.Equal(2, plan.GroupCount);
        Assert.Equal([a.Id, a2.Id, b.Id], plan.Ids);
        var result = await f.Engine.ConfirmTranscriptGroupsAsync(f.RecordingId, seeds, scope, plan.Ids.ToHashSet(),
            person, isLocked: true, learnVoice: false, reconcileSources: false);
        Assert.Equal(3, result.AssignedCount);
        var saved = await f.Engine.GetTranscriptAsync(f.RecordingId);
        Assert.All(saved.Utterances.Where(l => plan.Ids.Contains(l.Id)), l => Assert.Equal(person, l.ManualPersonId));
        var sidebarSpeaker = Assert.Single(saved.Speakers, s => s.Key == $"person:{person:N}");
        Assert.Equal(saved.PersonNames[person], sidebarSpeaker.Name);
        Assert.True(sidebarSpeaker.UtteranceCount >= plan.Ids.Length);
        Assert.DoesNotContain(saved.Utterances, l => l.Id == hidden.Id);
        Assert.All(f.Store.GetUtterances(f.RecordingId).Where(l => !plan.Ids.Contains(l.Id)), l => Assert.Null(l.ManualPersonId));
        Assert.Empty(f.Voice.ExtractionChecks);
        Assert.Empty(f.Voice.MatchChecks);
    }

    [Fact]
    public async Task Whole_meeting_scope_falls_back_to_the_chunk_qualified_id_and_preserves_explicit_scopes()
    {
        await using var f = new Fixture();
        var person = Guid.NewGuid();
        var first = f.AddChunk(0);
        var second = f.AddChunk(1);
        var a = f.Line(first, 0, 0, 1000);
        var sameChunk = f.Line(first, 1, 1000, 2000);
        var otherChunk = f.Line(second, 0, 0, 1000);
        Utterance[] lines = [a, sameChunk, otherChunk];
        var seed = new HashSet<Guid> { a.Id };
        Assert.Equal(TranscriptAssignmentScope.MeetingSpeaker, TranscriptAssignmentTargets.DefaultScope(a, true, false));
        Assert.Equal(TranscriptAssignmentScope.SelectedLines, TranscriptAssignmentTargets.DefaultScope(a with { IsLocked = true }, true, false));
        Assert.Equal([a.Id, sameChunk.Id], TranscriptAssignmentTargets.Resolve(lines, seed, TranscriptAssignmentScope.MeetingSpeaker, person).Ids);
        lines = lines.Select(l => l with { MeetingSpeakerKey = "shared" }).ToArray();
        Assert.Equal([a.Id, sameChunk.Id], TranscriptAssignmentTargets.Resolve(lines, seed, TranscriptAssignmentScope.ChunkSpeaker, person).Ids);
        Assert.Equal([a.Id], TranscriptAssignmentTargets.Resolve(lines, seed, TranscriptAssignmentScope.SelectedLines, person).Ids);
        Assert.Equal(3, TranscriptAssignmentTargets.Resolve(lines, seed, TranscriptAssignmentScope.MeetingSpeaker, person).Ids.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lock_or_exclusion_after_the_confirmation_preview_rejects_the_entire_group(bool exclude)
    {
        await using var f = new Fixture();
        var person = Guid.NewGuid();
        f.Voice.PersonIds.Add(person);
        var chunk = f.AddChunk(0);
        var a = f.Line(chunk, 0, 0, 1000) with { MeetingSpeakerKey = "shared", RawSpeakerId = "one" };
        var b = f.Line(chunk, 1, 1000, 2000) with { MeetingSpeakerKey = "shared", RawSpeakerId = "two" };
        f.Store.SaveUtterances([a, b]);
        var seeds = new HashSet<Guid> { a.Id };
        var visible = (await f.Engine.GetTranscriptAsync(f.RecordingId)).Utterances;
        var plan = TranscriptAssignmentTargets.Resolve(visible, seeds, TranscriptAssignmentScope.MeetingSpeaker, person);
        if (exclude) await f.Engine.SetSpeakerExclusionAsync(f.RecordingId, TranscriptSpeechFilter.ChunkSpeakerKey(b)!, true);
        else f.Store.SaveUtterances([b with { IsLocked = true }]);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Engine.ConfirmTranscriptGroupsAsync(
            f.RecordingId, seeds, TranscriptAssignmentScope.MeetingSpeaker, plan.Ids.ToHashSet(), person, true, false, false));
        Assert.True(AgentEngine.IsPersonAssignmentValidationError(failure));
        Assert.All(f.Store.GetUtterances(f.RecordingId), l => Assert.Null(l.ManualPersonId));
    }
}
