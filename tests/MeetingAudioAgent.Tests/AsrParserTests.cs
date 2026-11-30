using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Domain;
namespace MeetingAudioAgent.Tests;
public sealed class AsrParserTests
{
    private static Chunk Chunk => new(Guid.NewGuid(),Guid.NewGuid(),1,"test","unused",3840000,160000,16000,"hash");
    [Fact] public void Words_are_grouped_by_speaker_with_global_offsets()
    {
        var parsed=AsrResponseParser.Parse("""{"output":{"sentences":[{"text":"甲乙丙","words":[{"text":"甲","speaker_id":0,"begin_time":100,"end_time":200},{"text":"乙","speaker_id":0,"begin_time":220,"end_time":300},{"text":"丙","speaker_id":1,"begin_time":310,"end_time":400}]}]},"request_id":"fake-request","usage":{"seconds":1}}""",Chunk);
        Assert.Equal(2,parsed.Utterances.Count); Assert.Equal("甲乙",parsed.Utterances[0].OriginalText);
        Assert.Equal(240100L,parsed.Utterances[0].StartMs); Assert.Equal("1",parsed.Utterances[1].RawSpeakerId);
        Assert.Equal("fake-request",parsed.RequestId);
    }
    [Theory][InlineData("{\"output\":{\"sentence\":{\"text\":\"fixture\",\"speaker_id\":null}}}")][InlineData("{\"data\":{\"output\":{\"sentences\":[{\"text\":\"fixture\",\"speaker_id\":\"\",\"begin_time\":500,\"end_time\":400}]}}}")]
    public void Unknown_speaker_and_invalid_times_remain_unknown(string json)
    {
        var u=Assert.Single(AsrResponseParser.Parse(json,Chunk).Utterances);
        Assert.Equal("fixture",u.OriginalText); Assert.Null(u.RawSpeakerId); Assert.Null(u.StartMs); Assert.Null(u.EndMs);
    }
    [Fact] public void Text_without_sentence_alignment_is_retained() { var u=Assert.Single(AsrResponseParser.Parse("""{"output":{"text":"fixture text"}}""",Chunk).Utterances); Assert.Equal("fixture text",u.OriginalText); Assert.Null(u.StartMs); }
    [Theory]
    [InlineData("hello world!","hello","world","hello world!")]
    [InlineData("请确认 API response。","请确认","API","请确认 API response。")]
    public void Sentence_text_is_authoritative_and_spaces_or_uncovered_words_are_never_lost(string sentence,string first,string second,string expected)
    {
        var json=System.Text.Json.JsonSerializer.Serialize(new{output=new{sentences=new[]{new{text=sentence,speaker_id=0,words=new[]{new{text=first,speaker_id=0,begin_time=0,end_time=100},new{text=second,speaker_id=0,begin_time=100,end_time=200}}}}}});
        var parsed=AsrResponseParser.Parse(json,Chunk);Assert.Equal(expected,string.Concat(parsed.Utterances.Select(u=>u.OriginalText)));
    }
    [Fact] public void Missing_word_text_keeps_the_entire_sentence_as_unknown()
    {
        var parsed=AsrResponseParser.Parse("""{"output":{"sentences":[{"text":"hello missing world!","speaker_id":0,"words":[{"text":"hello","speaker_id":0},{"speaker_id":1},{"text":"world","speaker_id":1}]}]}}""",Chunk);
        var u=Assert.Single(parsed.Utterances);Assert.Equal("hello missing world!",u.OriginalText);Assert.Null(u.RawSpeakerId);
    }
    [Fact] public void Speaker_switch_slices_original_sentence_without_losing_spaces_or_punctuation()
    {
        var parsed=AsrResponseParser.Parse("""{"output":{"sentences":[{"text":"hello, world!","words":[{"text":"hello","speaker_id":0,"begin_time":0,"end_time":100},{"text":"world","speaker_id":1,"begin_time":150,"end_time":250}]}]}}""",Chunk);
        Assert.Equal(2,parsed.Utterances.Count);Assert.Equal("hello, world!",string.Concat(parsed.Utterances.Select(u=>u.OriginalText)));Assert.Equal("0",parsed.Utterances[0].RawSpeakerId);Assert.Equal("1",parsed.Utterances[1].RawSpeakerId);
    }
    [Fact] public void Original_sentence_and_unmodified_word_information_remain_available()
    {
        var u=Assert.Single(AsrResponseParser.Parse("""{"output":{"sentence":{"text":"hello world!","words":[{"text":"hello","speaker_id":0,"confidence":0.8},{"text":"world","speaker_id":0,"punctuation":"!"}]}}}""",Chunk).Utterances);
        Assert.Equal("hello world!",u.OriginalSentenceText);Assert.NotNull(u.OriginalWordsJson);using var words=System.Text.Json.JsonDocument.Parse(u.OriginalWordsJson!);Assert.Equal(0.8,words.RootElement[0].GetProperty("confidence").GetDouble());Assert.Equal("!",words.RootElement[1].GetProperty("punctuation").GetString());
    }
    [Fact] public void Missing_word_speaker_inherits_known_sentence_speaker_and_punctuation_is_preserved()
    {
        var u=Assert.Single(AsrResponseParser.Parse("""{"output":{"sentences":[{"text":"fixture。","speaker_id":1,"words":[{"text":"fixture","punctuation":"。","begin_time":100,"end_time":600}]}]}}""",Chunk).Utterances);Assert.Equal("fixture。",u.OriginalText);Assert.Equal("1",u.RawSpeakerId);
    }
    [Fact] public void Overlapping_distinct_speakers_are_flagged_for_voice_exclusion()
    {
        var parsed=AsrResponseParser.Parse("""{"output":{"sentences":[{"text":"alpha","speaker_id":0,"begin_time":100,"end_time":600},{"text":"beta","speaker_id":1,"begin_time":500,"end_time":700}]}}""",Chunk);Assert.All(parsed.Utterances,u=>Assert.True(u.IsOverlapping));
    }
    [Fact] public void Non_numeric_or_extreme_times_are_invalid_without_losing_text()
    {
        var parsed=AsrResponseParser.Parse("""{"output":{"sentences":[{"text":"fixture","begin_time":"unknown","end_time":9223372036854775807}]}}""",Chunk);var u=Assert.Single(parsed.Utterances);Assert.Null(u.StartMs);Assert.Equal("fixture",u.OriginalText);
    }
    [Fact] public void Explicitly_empty_channel_succeeds_but_missing_output_preserves_parse_error()
    {
        var channel = Chunk with { Channel = AudioChannel.Computer };
        Assert.Empty(AsrResponseParser.Parse("""{"output":{"sentences":[]}}""", channel).Utterances);
        Assert.Empty(AsrResponseParser.Parse("""{"output":{"text":""}}""", channel).Utterances);
        Assert.Throws<InvalidDataException>(() => AsrResponseParser.Parse("""{"output":{}}""", channel));
        Assert.Throws<InvalidDataException>(() => AsrResponseParser.Parse("""{"output":{"sentences":[]}}""", Chunk));
    }
    [Fact] public void Explicit_word_confidence_marks_only_the_affected_turn_and_keeps_the_text()
    {
        var parsed = AsrResponseParser.Parse(
            """{"output":{"sentences":[{"text":"保留原话","words":[{"text":"保留","speaker_id":0,"begin_time":0,"end_time":200},{"text":"原话","speaker_id":1,"begin_time":300,"end_time":550,"confidence":0.4}]}]}}""", Chunk);
        Assert.Equal("保留原话", string.Concat(parsed.Utterances.Select(turn => turn.DisplayText)));
        Assert.Null(parsed.Utterances[0].RecognitionWarning);
        Assert.NotNull(parsed.Utterances[1].RecognitionWarning);
    }
}
