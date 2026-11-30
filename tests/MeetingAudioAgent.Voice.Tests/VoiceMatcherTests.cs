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
}
