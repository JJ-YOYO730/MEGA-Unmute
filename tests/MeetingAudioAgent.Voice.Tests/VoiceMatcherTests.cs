using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Voice;
using Xunit;

namespace MeetingAudioAgent.Voice.Tests;

public class VoiceMatcherTests
{
    [Theory]
    [InlineData(.70f, false)]
    [InlineData(.74f, true)]
    public void Single_profile_requires_extra_confidence(float score, bool automatic)
    {
        var id = Guid.NewGuid();
        var result = VoiceMatcher.Match([score, MathF.Sqrt(1 - score * score)], "m", "p",
            [new(id, "m", "p", [1, 0])], VoiceMatcher.AutomaticThreshold, VoiceMatcher.AutomaticMargin);
        Assert.Equal(automatic ? id : (Guid?)null, result.PersonId);
        Assert.Equal(automatic ? null : (Guid?)id, result.AdvisoryPersonId);
    }
    [Fact] public void NormalizeRejectsZeroAndNonFinite()
    {
        Assert.Throws<ArgumentException>(() => VoiceMatcher.Normalize([0, 0]));
        Assert.Throws<ArgumentException>(() => VoiceMatcher.Normalize([float.NaN, 1]));
        Assert.Equal(new float[] { .6f, .8f }, VoiceMatcher.Normalize([3, 4]));
    }
    [Fact] public void CenterNormalizesEverySampleAndThenMean()
    {
        var center = VoiceMatcher.Centroid([[10, 0], [0, 2]]);
        Assert.InRange(center[0], .70710f, .70711f);
        Assert.InRange(center[1], .70710f, .70711f);
        Assert.Throws<ArgumentException>(() => VoiceMatcher.Centroid([[1, 0], [-1, 0]]));
    }
    [Fact] public void AbsoluteThresholdRejectsLowSimilarity()
    {
        var id = Guid.NewGuid();
        var result = VoiceMatcher.Match([1, 0], "m", "p", [new(id, "m", "p", [0, 1])], .6f, .1f);
        Assert.Null(result.PersonId);
        Assert.Contains("阈值", result.Reason);
    }
    [Fact]
    public void Microphone_scope_reports_actual_self_score_when_other_profiles_rank_higher()
    {
        var self = Guid.NewGuid();
        var other = Guid.NewGuid();
        var scope = new VoiceScopeEmbedding("mic", Guid.NewGuid(), [1, 0]) { MicrophoneSelfPersonId = self };
        VoiceVector[] samples = [new(self, "m", "p", [0, 1]), new(other, "m", "p", [1, 0]), new(Guid.NewGuid(), "m", "p", [.6f, .8f])];
        var local = Assert.Single(VoiceMatcher.MatchMeeting([scope], samples, "m", "p")).MicrophoneScopeMatch!;
        Assert.Equal(other, local.PersonId);
        Assert.Equal(.6f, local.SecondScore);
        Assert.Equal(0f, local.MicrophoneSelfScore);
    }
    [Fact] public void MarginRejectsAmbiguousCandidateButSinglePersonRequiresOnlyThreshold()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        var candidates = new VoiceVector[] { new(a, "m", "p", [1, 0]), new(b, "m", "p", [.99f, .01f]) };
        var ambiguous = VoiceMatcher.Match([1, 0], "m", "p", candidates, .6f, .1f);
        Assert.Null(ambiguous.PersonId);
        Assert.NotNull(ambiguous.SecondScore);
        Assert.Contains("分差", ambiguous.Reason);
        Assert.Equal(a, VoiceMatcher.Match([1, 0], "m", "p", [candidates[0]], .6f, .1f).PersonId);
    }
    [Fact] public void ModelAndPreprocessingVersionsCannotBeMixed()
    {
        VoiceVector[] entries = [new(Guid.NewGuid(), "old", "p", [1, 0]), new(Guid.NewGuid(), "m", "old", [1, 0])];
        var result = VoiceMatcher.Match([1, 0], "m", "p", entries, .6f, .1f);
        Assert.Null(result.PersonId);
        Assert.Null(result.BestScore);
    }

    [Fact] public void EvidenceDistinguishesTheWinningCenterFromItsClosestReference()
    {
        var person = Guid.NewGuid();
        var near = new VoiceVector(person, "m", "p", [1, 0]) { SampleId = Guid.NewGuid() };
        var far = new VoiceVector(person, "m", "p", [0, 1]) { SampleId = Guid.NewGuid() };
        var other = new VoiceVector(Guid.NewGuid(), "m", "p", [-1, 0]) { SampleId = Guid.NewGuid() };
        var evidence = VoiceMatcher.Match([1, 0], "m", "p", [near, far, other], .65f, .1f).Evidence!;
        Assert.Equal(near.SampleId, evidence.BestReference!.SampleId);
        Assert.Equal(1f, evidence.BestReference.Score);
        Assert.Equal(other.PersonId, evidence.RunnerUpId);
        Assert.InRange(evidence.BestScore, .70f, .71f);
        Assert.Equal(0f, evidence.ScoreWithoutBestReference);
        var suspended = VoiceMatcher.Match([1, 0], "m", "p", [far, other], .65f, .1f).Evidence!;
        Assert.NotEqual(evidence.ProfileRevision, suspended.ProfileRevision);
    }
    [Fact] public void MultiSamplePersonIsRankedOnceAndDimensionMismatchIsRejected()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        VoiceVector[] entries = [new(a,"m","p",[1,0]),new(a,"m","p",[1,0]),new(b,"m","p",[0,1])];
        var result = VoiceMatcher.Match([1,0],"m","p",entries,.6f,.1f);
        Assert.Equal(a,result.PersonId);
        Assert.Equal(0f,result.SecondScore);
        Assert.Throws<ArgumentException>(() => VoiceMatcher.Centroid([[1, 0], [1, 0, 0]]));
    }

    [Theory]
    [InlineData(.66f, .55f, true, false)]
    [InlineData(.65f, .55f, true, false)]
    [InlineData(.55f, .50f, false, true)]
    [InlineData(.69f, .61f, false, true)]
    [InlineData(.60f, .53f, false, true)]
    [InlineData(.64f, .61f, false, false)]
    [InlineData(.54f, .20f, false, false)]
    public void MeetingConfidenceUsesAbsoluteThresholdAndRunnerUpGap(float score, float runnerUp, bool automatic, bool advisory)
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var result = Assert.Single(VoiceMatcher.MatchMeeting([new("speaker", Guid.NewGuid(), [1, 0])],
            [new(a, "m", "p", AtCosine(score)), new(b, "m", "p", AtCosine(runnerUp))], "m", "p")).Match;
        Assert.Equal(automatic ? a : (Guid?)null, result.PersonId);
        Assert.Equal(advisory ? a : (Guid?)null, result.AdvisoryPersonId);
    }

    [Fact]
    public void CompleteLinkMatchesCentersWithoutMergingTwoSpeakersFromOneChunkOrChainingDissimilarVoices()
    {
        var firstChunk = Guid.NewGuid();
        VoiceScopeEmbedding[] scopes = [new("5", firstChunk, [.8f, -.6f]), new("17", Guid.NewGuid(), [1, 0]),
            new("32", Guid.NewGuid(), [.8f, .6f]), new("33", firstChunk, [.8f, -.6f])];
        var firstPerson = Guid.NewGuid();
        var results = VoiceMatcher.MatchMeeting(scopes, [new(firstPerson, "m", "p", [.95f, -.3f])], "m", "p");
        Assert.Equal(results[0].ClusterKey, results[1].ClusterKey);
        Assert.NotEqual(results[0].ClusterKey, results[2].ClusterKey);
        Assert.NotEqual(results[0].ClusterKey, results[3].ClusterKey);
        Assert.Equal(firstPerson, results[0].Match.PersonId);
    }

    private static float[] AtCosine(float score) => [score, MathF.Sqrt(1 - score * score)];

    private static VoiceScopeEmbedding Turn(string key, double degrees) =>
        new(key, Guid.NewGuid(), [(float)Math.Cos(degrees * Math.PI / 180), (float)Math.Sin(degrees * Math.PI / 180)]);

    [Theory]
    [InlineData(-29, 0, 24)] // The far pair is below the old complete-link threshold.
    [InlineData(-8, 8, 51)] // The singleton only clears the frozen seed's centroid threshold.
    public void Consistent_drift_groups_deterministically_across_orderings(int a, int b, int c)
    {
        var scopes = new[] { Turn("a", a), Turn("b", b), Turn("c", c) };
        foreach (var order in new[] { scopes, [scopes[2], scopes[0], scopes[1]], scopes.Reverse().ToArray() })
        {
            var matches = VoiceMatcher.MatchMeeting(order, [], "m", "p");
            Assert.Equal(order.Select(scope => scope.SpeakerScopeKey), matches.Select(match => match.SpeakerScopeKey));
            Assert.Single(matches.Select(match => match.ClusterKey).Distinct());
            Assert.All(matches, match => Assert.Equal("a", match.ClusterKey));
        }
    }

    [Fact]
    public void Two_full_scopes_still_group_at_the_previous_meeting_threshold()
    {
        var first = Turn("a", 0);
        var second = Turn("b", 0) with { Embedding = AtCosine(.68f) };
        var results = VoiceMatcher.MatchMeeting([first, second], [], "m", "p");
        Assert.Equal(results[0].ClusterKey, results[1].ClusterKey);
        Assert.Equal("b", VoiceMatcher.MatchMeeting([first, second with { Embedding = AtCosine(.64f) }],
            [], "m", "p")[1].ClusterKey);
    }

    [Fact]
    public void Singleton_between_two_strong_groups_stays_separate_and_cannot_bridge_them()
    {
        var scopes = new[] { Turn("a", -45), Turn("b", -45), Turn("c", 45), Turn("d", 45), Turn("z", 0) };
        var result = VoiceMatcher.MatchMeeting(scopes, [], "m", "p");
        Assert.Equal(new[] { "a", "a", "c", "c", "z" }, result.Select(match => match.ClusterKey));
    }

    [Theory]
    [InlineData(46, false)]
    [InlineData(34, true)]
    public void Independently_verified_anchors_for_one_person_do_not_make_an_attachment_ambiguous(int angle, bool shortTurn)
    {
        var person = Guid.NewGuid();
        var first = Turn("a", -angle) with { ConfirmedPersonId = person, IsConfirmedMeetingAnchor = true };
        var second = Turn("b", angle) with { ConfirmedPersonId = person, IsConfirmedMeetingAnchor = true };
        var companion = Turn("c", angle);
        var target = Turn("z", 0) with { ClusteringOnly = shortTurn };

        var matches = VoiceMatcher.MatchMeeting([first, second, companion, target], [], "m", "p");

        Assert.NotEqual(matches[0].ClusterKey, matches[1].ClusterKey);
        Assert.Equal(matches[0].ClusterKey, matches[3].ClusterKey);
        Assert.Equal(person, matches[3].Match.PersonId);
        Assert.Equal("z", VoiceMatcher.MatchMeeting([first, second with { ConfirmedPersonId = Guid.NewGuid() }, companion, target],
            [], "m", "p")[3].ClusterKey);
        Assert.Equal("z", VoiceMatcher.MatchMeeting([first, second with { IsConfirmedMeetingAnchor = false }, companion, target],
            [], "m", "p")[3].ClusterKey);
        Assert.Equal("z", VoiceMatcher.MatchMeeting([first, second, companion, target with { ConfirmedPersonId = Guid.NewGuid() }],
            [], "m", "p")[3].ClusterKey);
    }

    [Fact]
    public void Confirmed_conflicts_and_blocked_scopes_stay_separate_through_multiway_merges()
    {
        var same = Guid.NewGuid();
        VoiceScopeEmbedding[] scopes = [Turn("a", 0) with { ChunkId = same, ConfirmedPersonId = Guid.NewGuid() },
            Turn("b", 0), Turn("c", 0) with { ChunkId = same }, Turn("d", 0) with { ConfirmedPersonId = Guid.NewGuid() },
            Turn("e", 0) with { CanCluster = false }];
        var result = VoiceMatcher.MatchMeeting(scopes, [], "m", "p");
        Assert.NotEqual(result[0].ClusterKey, result[2].ClusterKey);
        Assert.NotEqual(result[0].ClusterKey, result[3].ClusterKey);
        Assert.Equal("e", result[4].ClusterKey);
    }

    [Fact]
    public void Short_turns_only_follow_strong_seeds_without_changing_full_profile_scores()
    {
        var person = Guid.NewGuid();
        var full = new[] { Turn("a", 0), Turn("b", 10) };
        VoiceVector[] references = [new(person, "m", "p", Turn("sample", 35).Embedding!)];
        var strict = VoiceMatcher.MatchMeeting(full, references, "m", "p");
        var shortTurn = Turn("z", -15) with { ClusteringOnly = true, MicrophoneSelfPersonId = person };
        var matches = VoiceMatcher.MatchMeeting([..full, shortTurn], references, "m", "p");
        Assert.Equal(matches[0].ClusterKey, matches[2].ClusterKey);
        Assert.Equal(strict[0].Match.BestScore, matches[0].Match.BestScore);
        Assert.Null(matches[2].MicrophoneScopeMatch);
        var standalone = VoiceMatcher.MatchMeeting([full[0], shortTurn], references, "m", "p")[1];
        Assert.Equal("z", standalone.ClusterKey);
        Assert.Null(standalone.Match.PersonId);
        Assert.Null(standalone.Match.AdvisoryPersonId);
        Assert.Equal("z", VoiceMatcher.MatchMeeting([..full, shortTurn with { Embedding = AtCosine(.66f) }],
            references, "m", "p")[2].ClusterKey);
    }

    [Theory]
    [InlineData(.76f, true, false)]
    [InlineData(.60f, false, true)]
    [InlineData(.52f, false, false)]
    public void Genuine_meeting_anchor_can_name_or_suggest_without_an_enrolled_profile(float cosine, bool automatic, bool advisory)
    {
        var person = Guid.NewGuid();
        var anchor = Turn("a", 0) with { IsConfirmedMeetingAnchor = true, ConfirmedPersonId = person };
        var target = Turn("b", 0) with { Embedding = AtCosine(cosine) };
        var match = VoiceMatcher.MatchMeeting([anchor, target], [], "m", "p")[1].Match;
        Assert.Equal(automatic ? person : (Guid?)null, match.PersonId);
        Assert.Equal(advisory ? person : (Guid?)null, match.AdvisoryPersonId);
        Assert.Null(match.Evidence);
        var unconfirmed = VoiceMatcher.MatchMeeting([anchor with { IsConfirmedMeetingAnchor = false }, target], [], "m", "p")[1].Match;
        Assert.Null(unconfirmed.PersonId);
        Assert.Null(unconfirmed.AdvisoryPersonId);
    }

    [Fact]
    public void Ambiguous_meeting_anchor_and_enrolled_scores_cannot_override_each_other()
    {
        var anchor = Turn("a", 45) with { IsConfirmedMeetingAnchor = true, ConfirmedPersonId = Guid.NewGuid() };
        var other = Turn("b", -45) with { IsConfirmedMeetingAnchor = true, ConfirmedPersonId = Guid.NewGuid() };
        var target = Turn("t", 0);
        var ambiguous = VoiceMatcher.MatchMeeting([anchor, other, target], [], "m", "p")[2].Match;
        Assert.Null(ambiguous.PersonId);
        Assert.Null(ambiguous.AdvisoryPersonId);
        var versusProfile = VoiceMatcher.MatchMeeting([anchor, target], [new(other.ConfirmedPersonId!.Value, "m", "p", other.Embedding!)], "m", "p")[1].Match;
        Assert.Null(versusProfile.PersonId);
        Assert.Null(versusProfile.AdvisoryPersonId);
        var sameChunk = VoiceMatcher.MatchMeeting([anchor, target with { ChunkId = anchor.ChunkId }], [], "m", "p")[1].Match;
        Assert.Null(sameChunk.PersonId);
        Assert.Null(sameChunk.AdvisoryPersonId);
    }

    [Fact]
    public void Winning_profile_keeps_its_library_evidence_when_the_meeting_adds_a_closer_competitor()
    {
        var person = Guid.NewGuid();
        var otherProfile = Guid.NewGuid();
        var anchor = Turn("a", 0) with { Embedding = AtCosine(.60f), IsConfirmedMeetingAnchor = true, ConfirmedPersonId = Guid.NewGuid() };
        var target = Turn("t", 0);
        VoiceVector[] profiles = [new(person, "m", "p", AtCosine(.90f)), new(otherProfile, "m", "p", AtCosine(.15f))];
        var match = VoiceMatcher.MatchMeeting([anchor, target], profiles, "m", "p")[1].Match;
        Assert.Equal(person, match.PersonId);
        Assert.Equal(.60f, match.SecondScore!.Value, 5);
        Assert.Equal(otherProfile, match.Evidence!.RunnerUpId);
        Assert.Equal(.15f, match.Evidence.RunnerUpScore!.Value, 5);
    }

    [Fact]
    public void A_short_turn_needs_an_unambiguous_full_anchor_and_cannot_anchor_another_short_turn()
    {
        var person = Guid.NewGuid();
        var anchor = Turn("a", -20) with { IsConfirmedMeetingAnchor = true, ConfirmedPersonId = person };
        var other = Turn("b", 20) with { IsConfirmedMeetingAnchor = true, ConfirmedPersonId = Guid.NewGuid() };
        var shortTurn = Turn("s", 0) with { ClusteringOnly = true };
        var accepted = VoiceMatcher.MatchMeeting([anchor, shortTurn], [], "m", "p")[1];
        Assert.Equal("a", accepted.ClusterKey);
        Assert.Equal(person, accepted.Match.PersonId);
        Assert.Null(accepted.Match.Evidence);
        Assert.Null(accepted.Match.BestScore);
        var ambiguous = VoiceMatcher.MatchMeeting([anchor, other, shortTurn], [], "m", "p")[2];
        Assert.Equal("s", ambiguous.ClusterKey);
        Assert.Null(ambiguous.Match.PersonId);
        Assert.Null(ambiguous.Match.AdvisoryPersonId);
        var shortAnchor = VoiceMatcher.MatchMeeting([anchor with { ClusteringOnly = true }, shortTurn], [], "m", "p")[1];
        Assert.Equal("s", shortAnchor.ClusterKey);
        Assert.Null(shortAnchor.Match.PersonId);
        var tooWeak = VoiceMatcher.MatchMeeting([anchor, shortTurn with { Embedding = Turn("query", 20).Embedding }], [], "m", "p")[1];
        Assert.Equal("s", tooWeak.ClusterKey);
        Assert.Null(tooWeak.Match.PersonId);
    }

    [Theory]
    [InlineData(.90f, .10f, .90f, .10f, false)]
    [InlineData(.68f, .30f, .68f, .30f, false)]
    [InlineData(.10f, .01f, .65f, .10f, true)]
    public void Meeting_threshold_and_margin_are_the_same_in_decision_and_evidence(
        float threshold, float margin, float expectedThreshold, float expectedMargin, bool accepts)
    {
        var first = Guid.NewGuid();
        var result = Assert.Single(VoiceMatcher.MatchMeeting([new("speaker", Guid.NewGuid(), [1, 0])],
            [new(first, "m", "p", [.75f, MathF.Sqrt(1 - .75f * .75f)]),
             new(Guid.NewGuid(), "m", "p", [.50f, MathF.Sqrt(.75f)])],
            "m", "p", threshold: threshold, margin: margin)).Match;
        Assert.Equal(accepts ? first : (Guid?)null, result.PersonId);
        Assert.Equal(expectedThreshold, result.Evidence!.AutomaticThreshold);
        Assert.Equal(expectedMargin, result.Evidence.RequiredMargin);
    }
}
