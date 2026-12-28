using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Tests;

public sealed partial class ConfirmedPersonAssignmentTests
{
    [Fact]
    public async Task Group_review_learns_only_checked_clear_lines_and_counts_unusable_ones()
    {
        await using var fixture = new Fixture();
        var person = Guid.NewGuid();
        fixture.Voice.PersonIds.Add(person);
        var chunk = fixture.AddChunk(0);
        var learn = fixture.Line(chunk, 0, 0, 4000);
        var uncheckedLine = fixture.Line(chunk, 1, 4500, 8500);
        var shortLine = fixture.Line(chunk, 2, 9000, 9800);
        var prior = fixture.Line(chunk, 3, 10500, 14000) with
        {
            ManualPersonId = person, IdentitySource = IdentitySource.Manual, IsLocked = true
        };
        fixture.Store.SaveUtterances([learn, uncheckedLine, shortLine, prior]);
        var preview = await fixture.Engine.GetTranscriptAsync(fixture.RecordingId);
        var expected = new HashSet<Guid> { learn.Id, uncheckedLine.Id, shortLine.Id };

        var result = await fixture.Engine.ConfirmTranscriptReviewAsync(fixture.RecordingId, new HashSet<Guid> { learn.Id },
            TranscriptAssignmentScope.MeetingSpeaker, expected, person, true, new HashSet<Guid> { learn.Id, shortLine.Id },
            expectedLines: preview.Utterances);

        Assert.Equal(3, result.AssignedCount);
        Assert.Equal(1, result.SampleCount);
        Assert.Equal(1, result.SkippedLearningCount);
        Assert.Equal(0, result.ReusedCount);
        Assert.NotNull(result.UndoToken);
        var request = Assert.Single(fixture.Voice.Enrollments);
        Assert.Equal(learn.Id, Assert.Single(request.Components).UtteranceId);
        var assigned = fixture.Store.GetUtterances(fixture.RecordingId).ToDictionary(line => line.Id);
        Assert.All(expected, id => Assert.Equal(person, assigned[id].ManualPersonId));
        Assert.True(assigned[uncheckedLine.Id].VoiceEnrollmentSuppressed);
        Assert.False(assigned[learn.Id].VoiceEnrollmentSuppressed);
        Assert.False(assigned[prior.Id].VoiceEnrollmentSuppressed);
    }

    [Fact]
    public async Task Review_rejects_out_of_scope_learning_stale_preview_and_missing_lines_before_writing()
    {
        await using var fixture = new Fixture();
        var person = Guid.NewGuid();
        fixture.Voice.PersonIds.Add(person);
        var chunk = fixture.AddChunk(0);
        var first = fixture.Line(chunk, 0, 0, 3500);
        var second = fixture.Line(chunk, 1, 4000, 7500);
        fixture.Store.SaveUtterances([first, second]);
        var preview = await fixture.Engine.GetTranscriptAsync(fixture.RecordingId);
        var one = new HashSet<Guid> { first.Id };
        var two = new HashSet<Guid> { second.Id };
        var all = new HashSet<Guid> { first.Id, second.Id };
        var missing = new HashSet<Guid> { Guid.NewGuid() };

        Task Save(HashSet<Guid> ids, HashSet<Guid> learn) =>
            fixture.Engine.ConfirmTranscriptReviewAsync(fixture.RecordingId, ids, TranscriptAssignmentScope.SelectedLines,
                ids, person, true, learn, expectedLines: preview.Utterances);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save(one, two));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save(missing, missing));
        fixture.Store.AssignUtterancePerson(one, person, true, learnVoice: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save(one, one));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save(all, all));
        Assert.Null(fixture.Store.GetUtterances(fixture.RecordingId).Single(line => line.Id == second.Id).PersonId);
        Assert.Empty(fixture.Voice.Enrollments);
    }

    [Fact]
    public async Task Undo_keeps_text_edits_and_existing_samples_and_pauses_only_new_voice_samples()
    {
        await using var fixture = new Fixture(isVoiceWorkIdle: () => false);
        var person = Guid.NewGuid();
        var chunk = fixture.AddChunk(0, fingerprinted: true);
        var first = fixture.Line(chunk, 0, 0, 3500);
        var second = fixture.Line(chunk, 1, 4000, 7500);
        fixture.Store.SaveUtterances([first, second]);
        var old = new VoiceSampleInfo(Guid.NewGuid(), person, fixture.RecordingId, chunk.WavPath,
            [new(9000, 13000)], "fixture", "fixture", DateTimeOffset.UtcNow) { ChunkId = chunk.Id, FromAssignment = true };
        fixture.Voice.Samples.Add(old);
        fixture.Voice.PersistRegistrations = true;
        var ids = new HashSet<Guid> { first.Id, second.Id };
        var saved = await fixture.Engine.ConfirmTranscriptReviewAsync(fixture.RecordingId, ids,
            TranscriptAssignmentScope.SelectedLines, ids, person, true, new HashSet<Guid> { second.Id });
        Assert.Equal(1, saved.SampleCount);
        fixture.Store.UpdateUtteranceText(first.Id, "保留修订");

        Assert.Null(await fixture.Engine.UndoTranscriptReviewAsync(fixture.RecordingId, saved.UndoToken!.Value));

        var lines = fixture.Store.GetUtterances(fixture.RecordingId);
        Assert.Equal("保留修订", lines.Single(line => line.Id == first.Id).EditedText);
        Assert.All(lines, line =>
        {
            Assert.Null(line.ManualPersonId);
            Assert.False(line.IsLocked);
            Assert.False(line.VoiceEnrollmentSuppressed);
        });
        Assert.Contains(old, fixture.Voice.Samples);
        var paused = Assert.Single(fixture.Voice.Samples, sample => sample.Id != old.Id);
        Assert.True(paused.IsPaused);
        Assert.Equal(VoiceSampleInfo.AssignmentUndoneReason, paused.ReviewReason);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Engine.UndoTranscriptReviewAsync(fixture.RecordingId, saved.UndoToken.Value));
    }

    [Fact]
    public async Task Later_assignment_even_to_same_person_prevents_the_entire_batch_from_being_undone()
    {
        await using var fixture = new Fixture();
        var person = Guid.NewGuid();
        fixture.Voice.PersonIds.Add(person);
        var chunk = fixture.AddChunk(0);
        var first = fixture.Line(chunk, 0, 0, 3500);
        var second = fixture.Line(chunk, 1, 4000, 7500);
        fixture.Store.SaveUtterances([first, second]);
        var ids = new HashSet<Guid> { first.Id, second.Id };
        var saved = await fixture.Engine.ConfirmTranscriptReviewAsync(fixture.RecordingId, ids,
            TranscriptAssignmentScope.SelectedLines, ids, person, true, new HashSet<Guid>());
        fixture.Store.AssignUtterancePerson([second.Id], person, true, learnVoice: false);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Engine.UndoTranscriptReviewAsync(fixture.RecordingId, saved.UndoToken!.Value));
        Assert.All(fixture.Store.GetUtterances(fixture.RecordingId), line => Assert.Equal(person, line.ManualPersonId));
    }

    [Fact]
    public async Task Unchecked_lines_stay_excluded_from_historical_learning_after_restart()
    {
        await using var fixture = new Fixture(backfill: true);
        var person = Guid.NewGuid();
        fixture.Voice.PersonIds.Add(person);
        var line = fixture.Line(fixture.AddChunk(0, fingerprinted: true), 0, 0, 4000);
        fixture.Store.SaveUtterances([line]);
        var ids = new HashSet<Guid> { line.Id };
        var saved = await fixture.Engine.ConfirmTranscriptReviewAsync(fixture.RecordingId, ids,
            TranscriptAssignmentScope.SelectedLines, ids, person, true, new HashSet<Guid>());

        await fixture.RestartAsync();

        Assert.Empty(fixture.Voice.Enrollments);
        Assert.True(Assert.Single(fixture.Store.GetUtterances(fixture.RecordingId)).VoiceEnrollmentSuppressed);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Engine.UndoTranscriptReviewAsync(fixture.RecordingId, saved.UndoToken!.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undo_only_retracts_correction_evidence_created_by_this_review(bool priorEvidence)
    {
        await using var fixture = new Fixture(isVoiceWorkIdle: () => false);
        var original = Guid.NewGuid();
        var corrected = Guid.NewGuid();
        var reference = Guid.NewGuid();
        fixture.Voice.PersonIds.UnionWith([original, corrected]);
        var recording = fixture.Store.GetRecording(fixture.RecordingId);
        fixture.Store.SaveRecording(recording with { ContentHash = new string('a', 64) });
        var chunk = fixture.AddChunk(0);
        var suggested = fixture.Line(chunk, 0, 0, 3500) with
        {
            SuggestedPersonId = original, IdentitySource = IdentitySource.Suggested,
            VoiceEvidence = new("revision", "model", "pcm", original, .85f, corrected, .6f,
                .65f, .1f, new(reference, .9f), .6f)
        };
        fixture.Store.SaveUtterances([suggested]);
        var ids = new HashSet<Guid> { suggested.Id };
        if (priorEvidence)
        {
            fixture.Store.AssignUtterancePerson(ids, corrected, true, learnVoice: false);
            fixture.Store.SaveUtterances([suggested]);
        }
        var saved = await fixture.Engine.ConfirmTranscriptReviewAsync(fixture.RecordingId, ids,
            TranscriptAssignmentScope.SelectedLines, ids, corrected, true, new HashSet<Guid>());
        Assert.Equal(1, fixture.Store.VoiceReviewSourceCounts(original)[reference]);

        Assert.Null(await fixture.Engine.UndoTranscriptReviewAsync(fixture.RecordingId, saved.UndoToken!.Value));

        Assert.Equal(priorEvidence ? 1 : 0, fixture.Store.VoiceReviewSourceCounts(original).GetValueOrDefault(reference));
        var restored = Assert.Single(fixture.Store.GetUtterances(fixture.RecordingId));
        Assert.Equal(original, restored.SuggestedPersonId);
        Assert.Equal(IdentitySource.Suggested, restored.IdentitySource);
        Assert.False(restored.IsLocked);
    }

    [Fact]
    public async Task Correcting_a_locked_identity_and_undoing_it_keeps_old_samples_paused_with_a_warning()
    {
        await using var fixture = new Fixture(isVoiceWorkIdle: () => false);
        var original = Guid.NewGuid();
        var corrected = Guid.NewGuid();
        fixture.Voice.PersonIds.UnionWith([original, corrected]);
        var chunk = fixture.AddChunk(0);
        var line = fixture.Line(chunk, 0, 0, 3500) with
        {
            ManualPersonId = original, IdentitySource = IdentitySource.Manual, IsLocked = true
        };
        fixture.Store.SaveUtterances([line]);
        fixture.Voice.Samples.Add(new(Guid.NewGuid(), original, fixture.RecordingId, chunk.WavPath,
            [new(0, 3500)], "fixture", "fixture", DateTimeOffset.UtcNow) { ChunkId = chunk.Id, FromAssignment = true });
        var ids = new HashSet<Guid> { line.Id };
        var saved = await fixture.Engine.ConfirmTranscriptReviewAsync(fixture.RecordingId, ids,
            TranscriptAssignmentScope.SelectedLines, ids, corrected, false, new HashSet<Guid>());
        Assert.Equal(corrected, Assert.Single(fixture.Store.GetUtterances(fixture.RecordingId)).ManualPersonId);
        Assert.Empty(fixture.Voice.Enrollments);

        var warning = await fixture.Engine.UndoTranscriptReviewAsync(fixture.RecordingId, saved.UndoToken!.Value);

        Assert.Contains("未自动重新启用", warning);
        Assert.True(Assert.Single(fixture.Voice.Samples).IsPaused);
        var restored = Assert.Single(fixture.Store.GetUtterances(fixture.RecordingId));
        Assert.Equal(original, restored.ManualPersonId);
        Assert.True(restored.IsLocked);
    }
}
