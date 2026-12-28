using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Tests;

public sealed partial class ConfirmedPersonAssignmentTests
{
    [Fact]
    public async Task Manual_confirmation_propagates_in_this_meeting_before_other_meetings_can_run()
    {
        await using var fixture = new Fixture(isVoiceWorkIdle: () => false);
        var person = Guid.NewGuid();
        var anchor = fixture.Line(fixture.AddChunk(0, fingerprinted: true), 0, 0, 3000);
        var strong = fixture.Line(fixture.AddChunk(1, fingerprinted: true), 0, 0, 3000);
        var medium = fixture.Line(fixture.AddChunk(2, fingerprinted: true), 0, 0, 3000);
        var otherMeeting = fixture.Line(fixture.AddOtherMeetingChunk(), 0, 0, 3000);
        fixture.Store.SaveUtterances([anchor, strong, medium, otherMeeting]);
        var changed = new List<Guid?>();
        fixture.Engine.VoiceAdvisoriesChanged += (_, args) => changed.Add(args.RecordingId);
        IReadOnlyList<VoiceScopeEmbedding>? inputs = null;
        fixture.Voice.MeetingMatch = scopes =>
        {
            inputs = scopes;
            var confirmed = scopes.SingleOrDefault(scope => scope.IsConfirmedMeetingAnchor)?.ConfirmedPersonId;
            return scopes.Select(scope =>
            {
                var match = scope.ChunkId == strong.ChunkId ? new VoiceMatchResult(confirmed, .72f, .42f, "fixture")
                    : new VoiceMatchResult(null, .59f, .42f, "fixture")
                        { AdvisoryPersonId = scope.ChunkId == medium.ChunkId ? confirmed : null };
                return new VoiceClusterMatch(scope.SpeakerScopeKey, scope.SpeakerScopeKey, match);
            }).ToArray();
        };

        await fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId, [anchor.Id], person, true, learnVoice: false);

        Assert.NotNull(inputs);
        Assert.Equal(person, Assert.Single(inputs, scope => scope.IsConfirmedMeetingAnchor).ConfirmedPersonId);
        var assigned = fixture.Store.GetUtterances(fixture.RecordingId).ToDictionary(line => line.Id);
        Assert.Equal(person, assigned[anchor.Id].ManualPersonId);
        Assert.Equal(person, assigned[strong.Id].SuggestedPersonId);
        Assert.Equal(person, assigned[medium.Id].AdvisoryPersonId);
        Assert.Null(assigned[medium.Id].PersonId);
        Assert.Null(Assert.Single(fixture.Store.GetUtterances(otherMeeting.RecordingId)).PersonId);
        Assert.Contains(fixture.RecordingId, changed);
        Assert.Empty(fixture.Voice.Enrollments);
    }

    [Fact]
    public async Task Explicitly_cleared_audio_in_the_same_provider_scope_cannot_anchor_a_person()
    {
        await using var fixture = new Fixture(isVoiceWorkIdle: () => false);
        var chunk = fixture.AddChunk(0, fingerprinted: true);
        var confirmed = fixture.Line(chunk, 0, 0, 3000);
        var cleared = fixture.Line(chunk, 1, 4000, 7000) with
        {
            IdentitySource = IdentitySource.Manual, ExplicitlyClearedIdentity = true
        };
        fixture.Store.SaveUtterances([confirmed, cleared]);
        IReadOnlyList<VoiceScopeEmbedding>? inputs = null;
        fixture.Voice.MeetingMatch = scopes =>
        {
            inputs = scopes;
            return scopes.Select(scope => new VoiceClusterMatch(scope.SpeakerScopeKey, scope.SpeakerScopeKey,
                new(null, null, null, "fixture"))).ToArray();
        };

        await fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId, [confirmed.Id], Guid.NewGuid(), true, learnVoice: false);

        var vector = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<VoiceScopeEmbedding>>(inputs));
        Assert.NotNull(vector.Embedding);
        Assert.False(vector.IsConfirmedMeetingAnchor);
    }

    [Fact]
    public async Task Short_voice_is_a_clustering_input_and_still_cannot_enroll_or_anchor()
    {
        await using var fixture = new Fixture(isVoiceWorkIdle: () => false);
        var person = Guid.NewGuid();
        var shortLine = fixture.Line(fixture.AddChunk(0, fingerprinted: true), 0, 0, 1200);
        var tooShort = fixture.Line(fixture.AddChunk(1, fingerprinted: true), 0, 0, 1199);
        fixture.Store.SaveUtterances([shortLine, tooShort]);
        IReadOnlyList<VoiceScopeEmbedding>? inputs = null;
        fixture.Voice.MeetingMatch = scopes =>
        {
            inputs = scopes;
            return scopes.Select(scope => new VoiceClusterMatch(scope.SpeakerScopeKey, scope.SpeakerScopeKey,
                new(null, null, null, "fixture"))).ToArray();
        };

        var result = await fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId, [shortLine.Id], person, true);

        Assert.Equal(0, result.SampleCount);
        Assert.Empty(fixture.Voice.Enrollments);
        var request = Assert.Single(fixture.Voice.ExtractionRequests);
        Assert.Equal(shortLine.ChunkId, request.ChunkId);
        Assert.True(request.ClusteringOnly);
        Assert.NotNull(inputs);
        var usable = Assert.Single(inputs, scope => scope.Embedding is not null);
        Assert.True(usable.ClusteringOnly);
        Assert.False(usable.IsConfirmedMeetingAnchor);
        Assert.Equal(person, fixture.Store.GetUtterances(fixture.RecordingId).Single(line => line.Id == shortLine.Id).ManualPersonId);
    }

    [Fact]
    public async Task AStaleIdentityRecommendationCannotOverwriteAConfirmationOrAnExplicitClear()
    {
        await using var fixture = new Fixture();
        var proposed = Guid.NewGuid();
        var corrected = Guid.NewGuid();
        fixture.Voice.PersonIds.Add(proposed);
        fixture.Voice.PersonIds.Add(corrected);
        var chunk = fixture.AddChunk(0);
        var target = fixture.Line(chunk, 0, 0, 2000);
        var cleared = fixture.Line(chunk, 1, 3000, 5000);
        fixture.Store.SaveUtterances([target, cleared]);

        await fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId, [target.Id], corrected,
            isLocked: false, learnVoice: false);
        await fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId, [cleared.Id], null,
            isLocked: false, learnVoice: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId,
            [target.Id], proposed, isLocked: true, learnVoice: false, onlyUnidentified: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId,
            [cleared.Id], proposed, isLocked: true, learnVoice: false, onlyUnidentified: true));
        Assert.Equal(corrected, fixture.Store.GetUtterances(fixture.RecordingId).Single(line => line.Id == target.Id).ManualPersonId);
        var unknown = fixture.Store.GetUtterances(fixture.RecordingId).Single(line => line.Id == cleared.Id);
        Assert.Null(unknown.ManualPersonId);
        Assert.True(unknown.ExplicitlyClearedIdentity);
    }

    [Fact]
    public async Task EnrollmentUsesOnlyConfirmedReliableAudioInTheSelectedChunk()
    {
        await using var fixture = new Fixture();
        var person = Guid.NewGuid();
        var first = fixture.AddChunk(0);
        var second = fixture.AddChunk(1);
        var prior = fixture.Line(first, 0, 0, 1800) with { ManualPersonId = person, IdentitySource = IdentitySource.Manual };
        var selected = fixture.Line(first, 1, 2000, 4500);
        var overlapping = fixture.Line(first, 2, 4600, 9400) with { IsOverlapping = true };
        var suggested = fixture.Line(first, 3, 10000, 14000) with { SuggestedPersonId = person, IdentitySource = IdentitySource.Suggested };
        var differentChunk = fixture.Line(second, 0, 0, 5000) with { ManualPersonId = person, IdentitySource = IdentitySource.Manual };
        fixture.Store.SaveUtterances([prior, selected, overlapping, suggested, differentChunk]);

        var result = await fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId, [selected.Id, overlapping.Id], person, true);

        Assert.Equal(new(2, 1, null), result);
        var enrollment = Assert.Single(fixture.Voice.Enrollments);
        Assert.True(enrollment.UserConfirmed);
        Assert.True(enrollment.FromAssignment);
        Assert.Equal(first.Id, enrollment.ChunkId);
        Assert.Equal(first.Sha256, enrollment.ExpectedSourceSha256);
        Assert.Equal(new TimeRange[] { new(2000, 4500) }, enrollment.Ranges);
        var saved = fixture.Store.GetUtterances(fixture.RecordingId);
        Assert.All(saved.Where(line => line.Id == selected.Id || line.Id == overlapping.Id), line =>
        {
            Assert.Equal(person, line.ManualPersonId);
            Assert.True(line.IsLocked);
        });
        Assert.Equal(IdentitySource.Suggested, saved.Single(line => line.Id == suggested.Id).IdentitySource);
    }

    [Fact]
    public async Task AttributionOnlySurvivesStartupBackfill()
    {
        await using var fixture = new Fixture(backfill: true);
        var person = Guid.NewGuid();
        fixture.Voice.PersonIds.Add(person);
        var chunk = fixture.AddChunk(0, fingerprinted: true);
        var line = fixture.Line(chunk, 0, 0, 6000);
        fixture.Store.SaveUtterances([line]);
        var saved = await fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId, [line.Id], person, true, learnVoice: false);
        Assert.Equal(0, saved.SampleCount);
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.HistoricalVoiceWork.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(fixture.Voice.Enrollments);
        var current = Assert.Single(fixture.Store.GetUtterances(fixture.RecordingId));
        Assert.True(current.VoiceEnrollmentSuppressed);
        Assert.Equal(person, current.ManualPersonId);
    }

    [Fact]
    public async Task InsufficientVoiceKeepsTheConfirmationAndReturnsAWarning()
    {
        await using var fixture = new Fixture();
        var person = Guid.NewGuid();
        var chunk = fixture.AddChunk(0);
        var shortLine = fixture.Line(chunk, 0, 0, 1200);
        var untimed = fixture.Line(chunk, 1, 2000, 6000) with { TimingWarning = "时间无效" };
        fixture.Store.SaveUtterances([shortLine, untimed]);

        var result = await fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId, [shortLine.Id, untimed.Id], person, true);

        Assert.Equal(2, result.AssignedCount);
        Assert.Equal(0, result.SampleCount);
        Assert.Contains("至少 2.5 秒", result.VoiceWarning);
        Assert.Empty(fixture.Voice.Enrollments);
        Assert.All(fixture.Store.GetUtterances(fixture.RecordingId), line => Assert.Equal(person, line.ManualPersonId));
    }

    [Fact]
    public async Task ReassignmentOnlyRetractsOverlappingSamplesLearnedFromAttribution()
    {
        await using var fixture = new Fixture();
        var previousPerson = Guid.NewGuid();
        var newPerson = Guid.NewGuid();
        var chunk = fixture.AddChunk(0);
        var other = fixture.AddChunk(1);
        var confirmed = fixture.Line(chunk, 0, 1000, 5000) with { ManualPersonId = previousPerson, IdentitySource = IdentitySource.Manual };
        var uncertain = fixture.Line(chunk, 1, 6500, 10000) with
        {
            ManualPersonId = previousPerson, IdentitySource = IdentitySource.Manual, TimingWarning = "时间无效"
        };
        fixture.Store.SaveUtterances([confirmed, uncertain]);
        var overlapping = Sample(chunk, new(1100, 4700), fromAssignment: true);
        var manual = Sample(chunk, new(1000, 4500), fromAssignment: false);
        var uncertainOverlap = Sample(chunk, new(6500, 10000), fromAssignment: true);
        var otherChunk = Sample(other, new(1000, 5000), fromAssignment: true);
        var otherRecording = Sample(chunk, new(1000, 5000), fromAssignment: true) with { RecordingId = Guid.NewGuid() };
        fixture.Voice.Samples.AddRange([overlapping, manual, uncertainOverlap, otherChunk, otherRecording]);

        var result = await fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId, [confirmed.Id, uncertain.Id], newPerson, true);

        Assert.Null(result.VoiceWarning);
        Assert.Contains(fixture.Voice.Samples, sample => sample.Id == overlapping.Id && sample.IsPaused);
        Assert.Contains(manual, fixture.Voice.Samples);
        Assert.Contains(uncertainOverlap, fixture.Voice.Samples);
        Assert.Contains(otherChunk, fixture.Voice.Samples);
        Assert.Contains(otherRecording, fixture.Voice.Samples);
        Assert.Equal(newPerson, Assert.Single(fixture.Voice.Enrollments).PersonId);

        VoiceSampleInfo Sample(Chunk source, TimeRange range, bool fromAssignment) =>
            new(Guid.NewGuid(), previousPerson, fixture.RecordingId, "fixture.wav", [range], "fixture", "fixture", DateTimeOffset.UtcNow)
            {
                ChunkId = source.Id,
                FromAssignment = fromAssignment
            };
    }

    [Fact]
    public async Task CorrectionOfDisjointClipLeavesExistingReferenceEnabled()
    {
        await using var fixture = new Fixture();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var chunk = fixture.AddChunk(0, fingerprinted: true);
        var line = fixture.Line(chunk, 0, 0, 14000) with { IdentitySource = IdentitySource.Manual, ManualPersonId = a };
        fixture.Store.SaveUtterances([line]);
        fixture.Voice.Samples.Add(new(Guid.NewGuid(), a, chunk.RecordingId, "reference", [new(0, 5000)], "fixture", "fixture",
            DateTimeOffset.UtcNow) { FromAssignment = true, ChunkId = chunk.Id, Components = [
                new(line.Id, chunk.RecordingId, "Mixed", 0, 0, 14000, 0, 5000, "manual-clip", false)] });
        var result = await fixture.Engine.ConfirmPersonAssignmentAsync(chunk.RecordingId, [line.Id], b, true,
            confirmedClip: new(6000, 12000));
        Assert.Null(result.VoiceWarning);
        Assert.False(Assert.Single(fixture.Voice.Samples).IsPaused);
        Assert.Equal(new TimeRange(6000, 12000), Assert.Single(Assert.Single(fixture.Voice.Enrollments).Ranges));
    }

    [Fact]
    public async Task CorrectingOneComponentRetainsAudioAndRebuildsTheRemainingConfirmedRanges()
    {
        await using var fixture = new Fixture();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var chunk = fixture.AddChunk(0, fingerprinted: true);
        var first = fixture.Line(chunk, 0, 0, 4000) with { ManualPersonId = a, IdentitySource = IdentitySource.Manual };
        var second = fixture.Line(chunk, 1, 5000, 9000) with { ManualPersonId = a, IdentitySource = IdentitySource.Manual, RawSpeakerId = "other" };
        fixture.Store.SaveUtterances([first, second]);
        var sample = new VoiceSampleInfo(Guid.NewGuid(), a, chunk.RecordingId, "retained.wav", [new(0, 4000), new(5000, 9000)],
            "fixture", "fixture", DateTimeOffset.UtcNow) { ChunkId = chunk.Id, FromAssignment = true,
            Components = [Part(first), Part(second)] };
        fixture.Voice.Samples.Add(sample);
        var status = await fixture.Engine.ConfirmPersonAssignmentAsync(chunk.RecordingId, [first.Id], b, true);
        Assert.Null(status.VoiceWarning);
        Assert.True(Assert.Single(fixture.Voice.Samples).IsPaused);
        var retained = Assert.Single(fixture.Voice.Enrollments, request => request.PersonId == a);
        Assert.Equal(second.Id, Assert.Single(retained.Components).UtteranceId);
        Assert.Equal(new TimeRange(5000, 9000), Assert.Single(retained.Ranges));
        VoiceSampleComponent Part(Utterance line) => new(line.Id, chunk.RecordingId, "Mixed", 0, line.LocalStartMs!.Value,
            line.LocalEndMs!.Value, line.LocalStartMs.Value, line.LocalEndMs.Value, "manual-lines", false);
    }

    [Fact]
    public async Task LaterCorrectionRebuildsFromTheSuccessorWithoutResurrectingPreviouslyCorrectedParts()
    {
        await using var fixture = new Fixture();
        fixture.Voice.PersistRegistrations = true;
        var a = Guid.NewGuid();
        var chunk = fixture.AddChunk(0, fingerprinted: true);
        var lines = Enumerable.Range(0, 3).Select(i => fixture.Line(chunk, i, 5000 * i, 5000 * i + 4000)
            with { IdentitySource = IdentitySource.Manual, ManualPersonId = a }).ToArray();
        fixture.Store.SaveUtterances(lines);
        var parts = lines.Select(line => new VoiceSampleComponent(line.Id, chunk.RecordingId, "Mixed", 0,
            line.LocalStartMs!.Value, line.LocalEndMs!.Value, line.LocalStartMs.Value, line.LocalEndMs.Value,
            "manual-lines", false)).ToArray();
        fixture.Voice.Samples.Add(new(Guid.NewGuid(), a, chunk.RecordingId, "retained.wav",
            parts.Select(part => new TimeRange(part.StartMs, part.EndMs)).ToArray(), "fixture", "fixture", DateTimeOffset.UtcNow)
            { ChunkId = chunk.Id, FromAssignment = true, Components = parts });
        foreach (var line in lines.Take(2))
        {
            var result = await fixture.Engine.ConfirmPersonAssignmentAsync(chunk.RecordingId, [line.Id], Guid.NewGuid(), true,
                learnVoice: false, reconcileSources: true);
            Assert.Null(result.VoiceWarning);
        }
        var current = Assert.Single(fixture.Voice.Samples, sample => sample.PersonId == a && !sample.IsPaused);
        Assert.Equal(lines[2].Id, Assert.Single(current.Components).UtteranceId);
    }

    [Fact]
    public async Task ReconfirmationRetriesCleanupAfterTheNewAttributionHasAlreadyBeenSaved()
    {
        await using var fixture = new Fixture();
        var previousPerson = Guid.NewGuid();
        var newPerson = Guid.NewGuid();
        var chunk = fixture.AddChunk(0);
        var line = fixture.Line(chunk, 0, 1000, 5000) with { ManualPersonId = previousPerson, IdentitySource = IdentitySource.Manual };
        fixture.Store.SaveUtterances([line]);
        var stale = new VoiceSampleInfo(Guid.NewGuid(), previousPerson, fixture.RecordingId, "fixture.wav",
            [new(1100, 4700)], "fixture", "fixture", DateTimeOffset.UtcNow) { ChunkId = chunk.Id, FromAssignment = true };
        fixture.Voice.Samples.Add(stale);
        fixture.Voice.FailRemovalOnce = stale.Id;

        var first = await fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId, [line.Id], newPerson, true);

        Assert.Contains("再次确认", first.VoiceWarning);
        Assert.Equal(newPerson, Assert.Single(fixture.Store.GetUtterances(fixture.RecordingId)).ManualPersonId);
        Assert.Contains(stale, fixture.Voice.Samples);
        Assert.Empty(fixture.Voice.Enrollments);

        var retried = await fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId, [line.Id], newPerson, true);

        Assert.Equal(new(1, 1, null), retried);
        Assert.True(Assert.Single(fixture.Voice.Samples).IsPaused);
        Assert.Equal(newPerson, Assert.Single(fixture.Voice.Enrollments).PersonId);
    }

    [Fact]
    public async Task PostMeetingSpeakerCardCapsPreviewsConfirmsTheGroupAndBackfillsHistory()
    {
        await using var fixture = new Fixture();
        var person = Guid.NewGuid();
        fixture.Voice.PersonIds.Add(person);
        fixture.Voice.PersistRegistrations = true;
        var first = fixture.AddChunk(0, fingerprinted: true);
        var lines = Enumerable.Range(0, 6).Select(index =>
            fixture.Line(fixture.AddChunk(index + 1, fingerprinted: true), 0, 1000, 8500)).ToArray();
        var representative = fixture.Line(first, 0, 0, 7400) with { MeetingSpeakerKey = "meeting:fixture-group" };
        var continued = lines[^1] with { MeetingSpeakerKey = "meeting:fixture-group" };
        var manuallyCleared = fixture.Line(first, 1, 8000, 14000) with { RawSpeakerId = "cleared", ExplicitlyClearedIdentity = true };
        var history = fixture.Line(fixture.AddOtherMeetingChunk(), 0, 1000, 6500);
        fixture.SeedCachedEmbedding(fixture.Store.GetChunks(history.RecordingId).Single(), history);
        fixture.Store.SaveUtterances([representative, continued, manuallyCleared, history, .. lines[..^1]]);
        fixture.Voice.MeetingMatch = scopes => scopes.Select(scope =>
        {
            var group = scope.ChunkId == continued.ChunkId || scope.ChunkId == first.Id && scope.SpeakerScopeKey.EndsWith(":0")
                ? "fixture-group" : scope.SpeakerScopeKey;
            return new VoiceClusterMatch(scope.SpeakerScopeKey, group,
                new(scope.ChunkId == history.ChunkId ? person : null, .95f, .45f, "fixture"));
        }).ToArray();

        var cards = fixture.Engine.GetSpeakerReviewCards(fixture.RecordingId);
        Assert.Equal(5, cards.Count);
        var allCards = fixture.Engine.GetSpeakerReviewCards(fixture.RecordingId, includeAll: true);
        Assert.Equal(6, allCards.Count);
        Assert.Equal(2, allCards.Single(card => card.UtteranceId == representative.Id).LineCount);
        Assert.All(cards, card => Assert.Equal(5000, card.EndMs - card.StartMs));
        Assert.Equal(representative.Id, cards[0].UtteranceId);
        var result = await fixture.Engine.ConfirmSpeakerReviewAsync(fixture.RecordingId, representative.Id, person);
        Assert.Equal(new(2, 1, null), result);
        Assert.Equal(new TimeRange[] { new(0, 5000) }, Assert.Single(fixture.Voice.Enrollments).Ranges);
        Assert.True(fixture.Store.GetUtterances(fixture.RecordingId).Single(line => line.Id == continued.Id).VoiceEnrollmentSuppressed);
        await fixture.Engine.HistoricalVoiceWork.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(person, Assert.Single(fixture.Store.GetUtterances(history.RecordingId)).SuggestedPersonId);
        Assert.All(fixture.Store.GetUtterances(fixture.RecordingId).Where(line => line.MeetingSpeakerKey == "meeting:fixture-group"),
            line => { Assert.Equal(person, line.ManualPersonId); Assert.True(line.IsLocked); });
        Assert.Null(fixture.Store.GetUtterances(fixture.RecordingId).Single(line => line.Id == manuallyCleared.Id).PersonId);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Engine.ConfirmSpeakerReviewAsync(fixture.RecordingId, representative.Id, person));
        var extra = allCards.Single(card => cards.All(shortlisted => shortlisted.UtteranceId != card.UtteranceId));
        Assert.Equal(1, (await fixture.Engine.ConfirmSpeakerReviewAsync(fixture.RecordingId, extra.UtteranceId, person)).AssignedCount);
    }

    [Fact]
    public async Task StartupSeedsOnlyHistoricalManualAssignmentsAndMatchesAnUnidentifiedSecondMeeting()
    {
        await using var fixture = new Fixture(backfill: true);
        var person = Guid.NewGuid();
        fixture.Voice.PersonIds.Add(person);
        var known = fixture.AddChunk(0, fingerprinted: true);
        var unknown = fixture.AddOtherMeetingChunk();
        var first = fixture.Line(known, 0, 0, 1800) with { ManualPersonId = person, IdentitySource = IdentitySource.Manual, IsLocked = true };
        var second = fixture.Line(known, 1, 2000, 4500) with { ManualPersonId = person, IdentitySource = IdentitySource.Manual, IsLocked = true };
        var excluded = fixture.Line(known, 2, 4600, 9000) with { ManualPersonId = person, IdentitySource = IdentitySource.Manual, IsOverlapping = true };
        var other = fixture.Line(unknown, 0, 500, 5000);
        var lockedUnknown = fixture.Line(unknown, 1, 5100, 9000) with { IsLocked = true };
        fixture.Store.SaveUtterances([first, second, excluded, other, lockedUnknown]);

        await fixture.Engine.InitializeAsync();
        await fixture.Engine.HistoricalVoiceWork.WaitAsync(TimeSpan.FromSeconds(10));

        var enrollment = Assert.Single(fixture.Voice.Enrollments);
        Assert.Equal(known.Id, enrollment.ChunkId);
        Assert.Equal(known.Sha256, enrollment.ExpectedSourceSha256);
        Assert.Equal(new TimeRange[] { new(2000, 4500) }, enrollment.Ranges);
        Assert.True(enrollment.FromAssignment && enrollment.UserConfirmed);
        var lines = fixture.Store.GetUtterances(unknown.RecordingId);
        Assert.Equal(person, lines.Single(line => line.Id == other.Id).SuggestedPersonId);
        Assert.Equal(IdentitySource.Suggested, lines.Single(line => line.Id == other.Id).IdentitySource);
        Assert.Null(lines.Single(line => line.Id == other.Id).ManualPersonId);
        Assert.Null(lines.Single(line => line.Id == lockedUnknown.Id).PersonId);
        Assert.All(fixture.Store.GetUtterances(known.RecordingId), line => Assert.Equal(person, line.ManualPersonId));
        Assert.Empty(fixture.Store.GetAttempts());
    }

    [Fact]
    public async Task RestartRetriesMissingAndTemporarilyUnavailableChunksWithoutRepeatingACompletedMatch()
    {
        await using var fixture = new Fixture(backfill: true);
        var person = Guid.NewGuid();
        fixture.Voice.PersonIds.Add(person);
        var seed = fixture.AddChunk(0, fingerprinted: true);
        var unmatched = fixture.AddOtherMeetingChunk();
        var missing = fixture.AddOtherMeetingChunk();
        var unavailable = fixture.AddOtherMeetingChunk();
        File.Delete(missing.WavPath);
        fixture.Voice.MatchWithoutSuggestion.Add(unmatched.Id);
        fixture.Voice.FailFirstMatch.Add(unavailable.Id);
        fixture.Store.SaveUtterances([
            fixture.Line(seed, 0, 0, 3500) with { ManualPersonId = person, IdentitySource = IdentitySource.Manual, IsLocked = true },
            fixture.Line(unmatched, 0, 0, 3500), fixture.Line(missing, 0, 0, 3500), fixture.Line(unavailable, 0, 0, 3500)]);
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.HistoricalVoiceWork.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.DoesNotContain(missing.Id, fixture.Voice.MatchChecks);
        Assert.Null(Assert.Single(fixture.Store.GetUtterances(unavailable.RecordingId)).PersonId);

        File.WriteAllBytes(missing.WavPath, []);
        await fixture.RestartAsync();

        Assert.Single(fixture.Voice.MatchChecks, id => id == unmatched.Id);
        Assert.Equal(2, fixture.Voice.ExtractionChecks.Count(id => id == unavailable.Id));
        Assert.Equal(person, Assert.Single(fixture.Store.GetUtterances(unavailable.RecordingId)).SuggestedPersonId);
        Assert.Equal(person, Assert.Single(fixture.Store.GetUtterances(missing.RecordingId)).SuggestedPersonId);
        Assert.Single(fixture.Voice.Enrollments);
        Assert.Empty(fixture.Store.GetAttempts());
    }

    [Fact]
    public async Task MarkingAnIdentityAutomaticallyMatchesOtherMeetingsFromCacheDuringIdleTime()
    {
        var idle = 0;
        await using var fixture = new Fixture(isVoiceWorkIdle: () => Volatile.Read(ref idle) == 1);
        fixture.Voice.PersistRegistrations = true;
        var person = Guid.NewGuid();
        var known = fixture.AddChunk(0, fingerprinted: true);
        var targetChunk = fixture.AddOtherMeetingChunk();
        File.Delete(targetChunk.WavPath);
        var confirmed = fixture.Line(known, 0, 0, 2500);
        var masked = fixture.Line(known, 1, 3000, 7000);
        var differentVoice = fixture.Line(known, 2, 6000, 8000) with { RawSpeakerId = "other" };
        var target = fixture.Line(targetChunk, 0, 0, 4000);
        fixture.Store.SaveUtterances([confirmed, masked, differentVoice, target]);
        fixture.SeedCachedEmbedding(targetChunk, target);

        var result = await fixture.Engine.ConfirmPersonAssignmentAsync(fixture.RecordingId, [confirmed.Id, masked.Id], person, true);

        Assert.Equal(new(2, 1, null), result);
        Assert.Equal(new TimeRange[] { new(0, 2500) }, Assert.Single(fixture.Voice.Enrollments).Ranges);
        Assert.Null(Assert.Single(fixture.Store.GetUtterances(targetChunk.RecordingId)).PersonId);
        Volatile.Write(ref idle, 1);
        await fixture.Engine.HistoricalVoiceWork.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(person, Assert.Single(fixture.Store.GetUtterances(targetChunk.RecordingId)).PersonId);
        Assert.Equal(known.Id, Assert.Single(fixture.Voice.ExtractionChecks));
        Assert.Empty(fixture.Store.GetAttempts());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InlineCandidateActionAffectsOneTurnWithoutTraining(bool accept)
    {
        await using var fixture = new Fixture();
        var person = Guid.NewGuid();
        fixture.Voice.PersonIds.Add(person);
        var a = fixture.AddChunk(0, fingerprinted: true);
        var b = fixture.AddChunk(1, fingerprinted: true);
        var first = fixture.Line(a, 0, 0, 4000);
        var second = fixture.Line(b, 0, 0, 4500) with { RawSpeakerId = "17" };
        fixture.Store.SaveUtterances([first, second]);
        fixture.SeedCachedEmbedding(a, first);
        fixture.SeedCachedEmbedding(b, second);
        fixture.Voice.Advisory = person;
        await fixture.Engine.RematchAsync(fixture.RecordingId);
        Assert.Single(fixture.Store.GetUtterances(fixture.RecordingId).Select(l => l.MeetingSpeakerNumber).Distinct());
        Assert.False(await fixture.Engine.ResolveSingleAdvisoryAsync(fixture.RecordingId, first.Id, Guid.NewGuid(), accept));
        Assert.True(await fixture.Engine.ResolveSingleAdvisoryAsync(fixture.RecordingId, first.Id, person, accept));
        Assert.False(await fixture.Engine.ResolveSingleAdvisoryAsync(fixture.RecordingId, first.Id, person, !accept));
        var after = fixture.Store.GetUtterances(fixture.RecordingId).ToDictionary(l => l.Id);
        Assert.Equal(accept ? person : (Guid?)null, after[first.Id].ManualPersonId);
        Assert.Null(after[first.Id].AdvisoryPersonId);
        Assert.Equal(person, after[second.Id].AdvisoryPersonId);
        Assert.Null(after[second.Id].PersonId);
        Assert.Empty(fixture.Voice.Enrollments);
    }

    [Fact]
    public async Task DenialSurvivesCachedRematchingAndAcceptanceLearnsTheCluster()
    {
        await using var fixture = new Fixture();
        var person = Guid.NewGuid();
        fixture.Voice.PersonIds.Add(person);
        var a = fixture.AddChunk(0, fingerprinted: true);
        var b = fixture.AddChunk(1, fingerprinted: true);
        var c = fixture.AddOtherMeetingChunk();
        var first = fixture.Line(a, 0, 0, 4000);
        var second = fixture.Line(b, 0, 0, 4500) with { RawSpeakerId = "17" };
        var different = fixture.Line(c, 0, 0, 5000);
        fixture.Store.SaveUtterances([first, second, different]);
        fixture.SeedCachedEmbedding(a, first);
        fixture.SeedCachedEmbedding(b, second);
        fixture.SeedCachedEmbedding(c, different);
        fixture.Voice.Advisory = person;

        await fixture.Engine.RematchAsync(fixture.RecordingId);
        await fixture.Engine.RematchAsync(c.RecordingId);
        var pending = await fixture.Engine.GetRecentVoiceAdvisoriesAsync(DateTimeOffset.UnixEpoch);
        Assert.Equal(2, pending.Count);
        var lines = fixture.Store.GetUtterances(fixture.RecordingId);
        Assert.All(lines, line => { Assert.Null(line.PersonId); Assert.Equal(person, line.AdvisoryPersonId); });
        Assert.Single(lines.Select(line => line.MeetingSpeakerNumber).Distinct());

        Assert.True(await fixture.Engine.ResolveVoiceAdvisoryAsync(c.RecordingId, different.Id, person, accept: false));
        Assert.False(await fixture.Engine.ResolveVoiceAdvisoryAsync(c.RecordingId, different.Id, person, accept: true));
        await fixture.Engine.RematchAsync(c.RecordingId);
        Assert.Null(Assert.Single(fixture.Store.GetUtterances(c.RecordingId)).AdvisoryPersonId);
        Assert.True(await fixture.Engine.ResolveVoiceAdvisoryAsync(fixture.RecordingId, first.Id, person, accept: true));
        await fixture.Engine.HistoricalVoiceWork.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(fixture.Store.GetUtterances(fixture.RecordingId), line =>
        {
            Assert.Equal(person, line.ManualPersonId);
            Assert.Null(line.AdvisoryPersonId);
            Assert.True(line.IsLocked);
        });
        Assert.Single(fixture.Voice.Enrollments);
        Assert.Empty(await fixture.Engine.GetRecentVoiceAdvisoriesAsync(DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public async Task BriefInterjectionKeepsItsOwnTurnAndOnlyTheMainTurnCanReceiveTheMatchedName()
    {
        await using var fixture = new Fixture();
        var chunk = fixture.AddChunk(0, fingerprinted: true);
        var reference = fixture.AddOtherMeetingChunk();
        var person = Guid.NewGuid();
        fixture.Voice.Samples.Add(new(Guid.NewGuid(), person, reference.RecordingId, "sample", [], "fixture", "fixture", DateTimeOffset.UtcNow));
        var main = fixture.Line(chunk, 0, 0, 10_000) with { IsOverlapping = true };
        var interruption = fixture.Line(chunk, 1, 0, 500) with { IsOverlapping = true, RawSpeakerId = "1" };
        fixture.Store.SaveUtterances([main, interruption]);
        var slice = Assert.Single(AgentEngine.CleanOverlapSlices(main, [main, interruption], chunk, 400));
        Assert.Equal(new TimeRange(900, 10_000), slice.Range);
        Assert.Equal(500, slice.OverlapMs);
        Assert.Empty(AgentEngine.CleanOverlapSlices(interruption, [main, interruption], chunk, 400));
        fixture.Store.SaveSpeakerEmbeddings([new(chunk.Id, slice.CacheKey, slice.Version(fixture.Voice, chunk), [1, 0])]);
        await fixture.Engine.RematchAsync(chunk.RecordingId);
        var rows = fixture.Store.GetUtterances(chunk.RecordingId);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.True(row.IsOverlapping));
        var named = rows.Single(row => row.Id == main.Id);
        Assert.Equal(person, named.SuggestedPersonId);
        Assert.Equal(slice.Range, Assert.Single(named.PrincipalSpeakerRanges!));
        Assert.Null(rows.Single(row => row.Id == interruption.Id).PersonId);
        Assert.Empty(fixture.Voice.Enrollments);
    }

    [Fact]
    public async Task AutomaticEnrollmentCandidatesRequireManualActionAndExcludeDuplicateAndRepresentedSources()
    {
        await using var fixture = new Fixture();
        var person = Guid.NewGuid();
        var source = fixture.AddChunk(0, fingerprinted: true);
        AddTurns(source);
        AddTurns(fixture.AddOtherMeetingChunk());
        var fresh = fixture.AddOtherMeetingChunk() with { Sha256 = new string('B', 64) };
        fixture.Store.SaveChunk(fresh);
        var expected = AddTurns(fresh);
        VoiceSampleInfo reference = new(Guid.NewGuid(), person, source.RecordingId, "reference", [], "fixture", "fixture", DateTimeOffset.UtcNow);
        var choice = Assert.Single(fixture.Engine.GetEnrollmentCandidates(person, [reference]));
        Assert.Equal(expected.Id, choice.UtteranceId);
        Assert.Empty(fixture.Voice.Enrollments);
        Utterance AddTurns(Chunk chunk)
        {
            var longest = fixture.Line(chunk, 1, 7000, 16000) with { SuggestedPersonId = person, IdentitySource = IdentitySource.Suggested };
            fixture.Store.SaveUtterances([fixture.Line(chunk, 0, 0, 5000) with { SuggestedPersonId = person, IdentitySource = IdentitySource.Suggested }, longest]);
            return longest;
        }
    }

    [Fact]
    public async Task MissingInputDefersAnOldNameButAReviewedLibraryCanWithdrawIt()
    {
        await using var fixture = new Fixture();
        var chunk = fixture.AddChunk(0, fingerprinted: true);
        var old = Guid.NewGuid();
        var line = fixture.Line(chunk, 0, 0, 4000) with { SuggestedPersonId = old, IdentitySource = IdentitySource.Suggested };
        fixture.Store.SaveUtterances([line]);
        File.Delete(chunk.WavPath);
        await fixture.Engine.RematchAsync(chunk.RecordingId);
        var deferred = Assert.Single(fixture.Store.GetUtterances(chunk.RecordingId));
        Assert.Equal(old, deferred.SuggestedPersonId);
        Assert.True(deferred.VoiceRecheckPending);
        var missing = new MeetingVoiceDecision("scope", 1, null, null, null) { MissingInput = true };
        var otherPerson = Guid.NewGuid();
        var unrelated = fixture.Line(chunk, 1, 4000, 7000) with { SuggestedPersonId = otherPerson, IdentitySource = IdentitySource.Suggested };
        var ungrouped = fixture.Line(chunk, 2, 7000, 9000) with { AdvisoryPersonId = otherPerson };
        fixture.Store.SaveUtterances([unrelated, ungrouped]);
        Assert.True(fixture.Store.ApplyMeetingVoiceDecisions(chunk.RecordingId,
            new Dictionary<Guid, MeetingVoiceDecision> { [line.Id] = missing, [unrelated.Id] = missing }, false,
            DateTimeOffset.UtcNow, new HashSet<Guid> { old }));
        var results = fixture.Store.GetUtterances(chunk.RecordingId).ToDictionary(x => x.Id);
        Assert.Null(results[line.Id].PersonId);
        Assert.Equal(otherPerson, results[unrelated.Id].SuggestedPersonId);
        Assert.True(results[unrelated.Id].VoiceRecheckPending);
        Assert.Equal(otherPerson, results[ungrouped.Id].AdvisoryPersonId);
        Assert.True(results[ungrouped.Id].VoiceRecheckPending);
    }

    [Fact]
    public async Task AMatchedSpeakerIsNamedBeyondTheSixtySecondsUsedForTheVector()
    {
        await using var fixture = new Fixture();
        // A three-minute chunk in which one speaker talks for two minutes without interruption.
        var path = Path.Combine(Path.GetTempPath(), "MeetingAudioAgent-AssignmentTests", Guid.NewGuid().ToString("N") + ".wav");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        var chunk = new Chunk(Guid.NewGuid(), fixture.RecordingId, 0, "fixture", path, 0, 16000 * 180, 16000, new string('A', 64), ChunkState.Completed);
        fixture.Store.SaveChunk(chunk);
        var lines = Enumerable.Range(0, 4).Select(i => fixture.Line(chunk, i, i * 30_000, i * 30_000 + 29_000)).ToArray();
        fixture.Store.SaveUtterances(lines);
        var person = Guid.NewGuid();
        fixture.Voice.IndependentMatches[$"chunk:{chunk.Id:N}:0"] = person;
        try
        {
            await fixture.Engine.RematchAsync(chunk.RecordingId);
            // The vector request stays capped at 60 s of speech; the name covers every clean line of the scope.
            Assert.Equal(60_000, fixture.Voice.ExtractionRequests.Single().Ranges.Sum(range => range.EndMs!.Value - range.StartMs!.Value));
            Assert.All(fixture.Store.GetUtterances(chunk.RecordingId), line => Assert.Equal(person, line.PersonId));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ClearPiecesOnOppositeSidesOfAnInterruptionCannotVoteForDifferentPeople()
    {
        await using var fixture = new Fixture();
        var chunk = fixture.AddChunk(0, fingerprinted: true);
        var main = fixture.Line(chunk, 0, 0, 12_000) with { IsOverlapping = true };
        var interruption = fixture.Line(chunk, 1, 5200, 5700) with { IsOverlapping = true, RawSpeakerId = "1" };
        fixture.Store.SaveUtterances([main, interruption]);
        var pieces = AgentEngine.CleanOverlapSlices(main, [main, interruption], chunk, 400);
        Assert.Equal(2, pieces.Count);
        foreach (var piece in pieces)
        {
            fixture.Voice.IndependentMatches[piece.CacheKey] = Guid.NewGuid();
            fixture.Store.SaveSpeakerEmbeddings([new(chunk.Id, piece.CacheKey, piece.Version(fixture.Voice, chunk), [1, 0])]);
        }
        await fixture.Engine.RematchAsync(chunk.RecordingId);
        Assert.All(fixture.Store.GetUtterances(chunk.RecordingId), row =>
        {
            Assert.Null(row.PersonId);
            Assert.Null(row.AdvisoryPersonId);
            Assert.Null(row.PrincipalSpeakerRanges);
        });
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "MeetingAudioAgent-AssignmentTests", Guid.NewGuid().ToString("N"));
        public Guid RecordingId { get; } = Guid.NewGuid();
        public SqliteRepository Store { get; }
        public TestVoice Voice { get; } = new();
        public AgentEngine Engine { get; private set; }
        private readonly AppPaths paths;
        private readonly AppSettings settings;
        private readonly bool backfill;
        private readonly Func<bool>? isVoiceWorkIdle;

        public Fixture(bool backfill = false, Func<bool>? isVoiceWorkIdle = null)
        {
            this.backfill = backfill;
            this.isVoiceWorkIdle = isVoiceWorkIdle;
            paths = AppPaths.CreateDefault(root);
            settings = new AppSettings { OutputDirectory = Path.Combine(root, "exports") };
            Store = new(paths);
            Store.Initialize();
            Store.SaveRecording(new(RecordingId, "fixture.wav", "fixture-hash", null, "fixture", RecordingState.Completed));
            Engine = CreateEngine();
        }

        private AgentEngine CreateEngine() => new(paths, settings, Store, new AudioService(paths, settings), new NoRequests(), Voice,
            enableHistoricalVoiceBackfill: backfill, isVoiceWorkIdle: isVoiceWorkIdle);

        public async Task RestartAsync()
        {
            await Engine.DisposeAsync();
            Engine = CreateEngine();
            await Engine.InitializeAsync();
            await Engine.HistoricalVoiceWork.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public Chunk AddChunk(int index, bool fingerprinted = false, Guid? recordingId = null)
        {
            var path = fingerprinted ? Path.Combine(root, (recordingId ?? RecordingId).ToString("N") + ".wav") : "fixture.wav";
            if (fingerprinted) File.WriteAllBytes(path, []);
            var chunk = new Chunk(Guid.NewGuid(), recordingId ?? RecordingId, index, "fixture", path,
                320000 * index, 320000, 16000, fingerprinted ? new string('A', 64) : $"fixture-audio-{index}", ChunkState.Completed);
            Store.SaveChunk(chunk);
            return chunk;
        }

        public Chunk AddOtherMeetingChunk()
        {
            var id = Guid.NewGuid();
            Store.SaveRecording(new(id, "second-fixture.wav", id.ToString("N"), null, "fixture", RecordingState.Completed));
            return AddChunk(0, fingerprinted: true, recordingId: id);
        }

        public Utterance Line(Chunk chunk, int index, long start, long end) =>
            new(Guid.NewGuid(), chunk.RecordingId, chunk.Id, index, $"fixture {index}", null, "0",
                chunk.StartMs + start, chunk.StartMs + end, start, end);

        public void SeedCachedEmbedding(Chunk chunk, Utterance line) => Store.SaveSpeakerEmbeddings([
            new(chunk.Id, line.RawSpeakerId!, VoiceMatchRequest.EmbeddingInputVersion(Voice.EmbeddingVersion, chunk.Sha256,
                [new(line.LocalStartMs, line.LocalEndMs)]), [1, 0])]);

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class NoRequests : IAsrClient
    {
        public Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default) =>
            throw new InvalidOperationException("This test must not call ASR.");
    }

    private sealed class TestVoice : IVoiceService, IMeetingVoiceService
    {
        public List<VoiceEnrollmentRequest> Enrollments { get; } = [];
        public List<VoiceSampleInfo> Samples { get; } = [];
        public HashSet<Guid> PersonIds { get; } = [];
        public List<Guid> MatchChecks { get; } = [];
        public List<Guid> ExtractionChecks { get; } = [];
        public List<VoiceMatchRequest> ExtractionRequests { get; } = [];
        public HashSet<Guid> MatchWithoutSuggestion { get; } = [];
        public HashSet<Guid> FailFirstMatch { get; } = [];
        public Guid? FailRemovalOnce { get; set; }
        public bool PersistRegistrations { get; set; }
        public Guid? Advisory { get; set; }
        public Func<IReadOnlyList<VoiceScopeEmbedding>, IReadOnlyList<VoiceClusterMatch>>? MeetingMatch { get; set; }
        public Dictionary<string, Guid> IndependentMatches { get; } = [];
        public string EmbeddingVersion => "fixture";

        public Task<VoiceSampleInfo> RegisterSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default)
        {
            Enrollments.Add(request);
            var sample = new VoiceSampleInfo(Guid.NewGuid(), request.PersonId, request.RecordingId, request.WavPath,
                request.Ranges, "fixture", "fixture", DateTimeOffset.UtcNow) { ChunkId = request.ChunkId, FromAssignment = request.FromAssignment, Components = request.Components };
            if (PersistRegistrations) Samples.Add(sample);
            return Task.FromResult(sample);
        }
        public Task<IReadOnlyList<VoiceSampleInfo>> GetSamplesAsync(Guid personId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<VoiceSampleInfo>>(Samples.Where(sample => sample.PersonId == personId).ToArray());
        public Task ReviewSampleAsync(VoiceSampleInfo sample, Guid personId, bool paused, string reason, CancellationToken ct = default)
        {
            if (sample.Id == FailRemovalOnce)
            {
                FailRemovalOnce = null;
                throw new IOException("暂时无法暂停");
            }
            Samples[Samples.FindIndex(item => item.Id == sample.Id)] = sample with { IsPaused = paused, ReviewReason = reason };
            return Task.CompletedTask;
        }
        public Task RemoveSampleAsync(Guid sampleId, CancellationToken ct = default)
        {
            if (sampleId == FailRemovalOnce)
            {
                FailRemovalOnce = null;
                throw new IOException("临时文件占用");
            }
            Samples.RemoveAll(sample => sample.Id == sampleId);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PersonProfile>>(PersonIds.Concat(Samples.Select(sample => sample.PersonId)).Distinct()
                .Select(id => new PersonProfile(id, id.ToString(), Samples.Count(sample => sample.PersonId == id), "fixture")).ToArray());
        public async Task<bool> BackfillConfirmedSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default)
        {
            if (Samples.Any(sample => sample.ChunkId == request.ChunkId && sample.PersonId == request.PersonId)) return false;
            Samples.Add(await RegisterSampleAsync(request, ct));
            return true;
        }
        public Task<VoiceStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(new VoiceStatus(true, "fixture", "fixture"));
        public Task<VoiceMatchResult> MatchAsync(VoiceMatchRequest request, CancellationToken ct = default) =>
            throw new InvalidOperationException("Automatic matching must only use cached vectors.");
        public Task<IReadOnlyList<VoiceScopeEmbedding>> ExtractChunkEmbeddingsAsync(IReadOnlyList<VoiceMatchRequest> requests, CancellationToken ct = default)
        {
            var chunk = requests[0].ChunkId;
            ExtractionChecks.Add(chunk);
            ExtractionRequests.AddRange(requests);
            if (FailFirstMatch.Remove(chunk) || !File.Exists(requests[0].WavPath))
                return Task.FromResult<IReadOnlyList<VoiceScopeEmbedding>>([]);
            return Task.FromResult<IReadOnlyList<VoiceScopeEmbedding>>(requests.Select(request =>
                new VoiceScopeEmbedding(request.SpeakerScopeKey, request.ChunkId, [1, 0])).ToArray());
        }
        public Task<IReadOnlyList<VoiceClusterMatch>> MatchCachedMeetingAsync(IReadOnlyList<VoiceScopeEmbedding> scopes, CancellationToken ct = default)
        {
            if (MeetingMatch is { } matchMeeting) return Task.FromResult(matchMeeting(scopes));
            return Task.FromResult<IReadOnlyList<VoiceClusterMatch>>(scopes.Select(scope =>
            {
                var anchor = scopes[0].SpeakerScopeKey;
                if (scope.Embedding is null) return new VoiceClusterMatch(scope.SpeakerScopeKey, scope.SpeakerScopeKey, new(null, null, null, "fixture"));
                MatchChecks.Add(scope.ChunkId);
                var person = MatchWithoutSuggestion.Contains(scope.ChunkId) ? null :
                    Samples.FirstOrDefault(sample => sample.ChunkId != scope.ChunkId)?.PersonId;
                if (IndependentMatches.TryGetValue(scope.SpeakerScopeKey, out var known)) person = known;
                var match = Advisory is { } possible
                    ? new VoiceMatchResult(null, .60f, .50f, "fixture") { AdvisoryPersonId = possible }
                    : new VoiceMatchResult(person, .95f, .50f, "fixture");
                return new VoiceClusterMatch(scope.SpeakerScopeKey, anchor, match);
            }).ToArray());
        }
        public Task<PersonProfile> CreatePersonAsync(string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenamePersonAsync(Guid personId, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task MergePersonsAsync(Guid sourcePersonId, Guid targetPersonId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeletePersonAsync(Guid personId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task BackupAsync(string destinationPath, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
