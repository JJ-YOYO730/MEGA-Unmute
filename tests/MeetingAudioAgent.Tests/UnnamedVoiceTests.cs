using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Tests;

public sealed class UnnamedVoiceTests
{
    private static readonly Chunk Audio = new(Guid.NewGuid(), Guid.NewGuid(), 0, "fixture", "fixture.wav", 0, 16_000 * 240, 16000,
        "fixture-audio", ChunkState.Completed);

    private static Utterance Line(string speaker, long start, long end) =>
        new(Guid.NewGuid(), Audio.RecordingId, Audio.Id, 0, "fixture", null, speaker, start, end, start, end);

    [Fact]
    public void A_sentence_with_a_brief_interjection_keeps_its_clean_parts()
    {
        var main = Line("1", 10_000, 20_000);
        var nod = Line("2", 14_000, 15_000);
        var pieces = AgentEngine.BriefOverlapPieces(main, [main, nod], Audio);
        Assert.Equal(2, pieces.Count);
        Assert.Equal((10_000L, 13_700L), (pieces[0].LocalStartMs!.Value, pieces[0].LocalEndMs!.Value));
        Assert.Equal((15_300L, 20_000L), (pieces[1].LocalStartMs!.Value, pieces[1].LocalEndMs!.Value));
    }

    [Fact]
    public void A_sentence_mostly_spoken_over_is_not_used()
    {
        var main = Line("1", 10_000, 14_000);
        var other = Line("2", 11_000, 13_500);
        Assert.Empty(AgentEngine.BriefOverlapPieces(main, [main, other], Audio));
    }

    private static AgentEngine.MeetingVoice Voice(Guid meeting, string key, params float[] direction)
    {
        var norm = MathF.Sqrt(direction.Sum(value => value * value));
        var line = Line("1", 0, 60_000);
        return new(meeting, "fixture.wav", key, direction.Select(value => value / norm).ToArray(), [line], 60_000);
    }

    [Fact]
    public void The_same_unnamed_voice_in_two_meetings_is_one_group()
    {
        Guid first = Guid.NewGuid(), second = Guid.NewGuid(), third = Guid.NewGuid();
        var groups = AgentEngine.GroupUnnamedVoices([
            Voice(first, "a", 1, 0.1f, 0),
            Voice(second, "b", 1, 0.3f, 0.2f),
            Voice(third, "c", 0, 1, 0),        // someone else
            Voice(first, "d", 1, 0.2f, -0.2f) // a second speaker in the first meeting cannot be the same person
        ]);
        var group = Assert.Single(groups);
        Assert.Equal(2, group.MeetingCount);
        Assert.Equal(new[] { first, second }.Order(), group.Appearances.Select(item => item.RecordingId).Order());
    }

    [Fact]
    public void Identical_audio_imported_twice_is_not_offered_as_one_person()
    {
        Assert.Empty(AgentEngine.GroupUnnamedVoices([Voice(Guid.NewGuid(), "a", 1, 0, 0), Voice(Guid.NewGuid(), "b", 1, 0, 0)]));
    }
}
