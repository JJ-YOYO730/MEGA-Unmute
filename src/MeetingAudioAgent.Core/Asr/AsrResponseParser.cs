using MeetingAudioAgent.Core.Domain;
using System.Text;
using System.Text.Json;
namespace MeetingAudioAgent.Core.Asr;

public sealed record ParsedAsr(IReadOnlyList<Utterance> Utterances, string? RequestId, string? UsageJson);
public static class AsrResponseParser
{
    public const string Version = "dashscope-v3";

    public static bool IsNoWordsResponse(AsrResponse response) =>
        TryReadNoWordsResponse(response, out _, out _);

    internal static bool TryReadNoWordsResponse(AsrResponse response, out string? requestId, out string? usage)
    {
        const string noWords = "ASR_RESPONSE_HAVE_NO_WORDS";
        requestId = response.RequestId;
        usage = response.UsageJson;
        if (response.StatusCode != 400) return false;
        try
        {
            using var document = JsonDocument.Parse(response.RawJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            bool Matches(string key) => root.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
                && string.Equals(field.GetString(), noWords, StringComparison.OrdinalIgnoreCase);
            if (!Matches("message") && !Matches("code")) return false;
            if (root.TryGetProperty("request_id", out var id) && id.ValueKind == JsonValueKind.String) requestId ??= id.GetString();
            if (root.TryGetProperty("usage", out var value)) usage ??= value.GetRawText();
            return true;
        }
        catch (JsonException) { return false; }
    }

    public static ParsedAsr Parse(string json, Chunk chunk)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var list = new List<Utterance>();
        var output = Find(root, "sentences") ?? Find(root, "sentence");
        if (output is { } sentences)
        {
            if (sentences.ValueKind == JsonValueKind.Array) foreach (var sentence in sentences.EnumerateArray()) Add(sentence);
            else if (sentences.ValueKind == JsonValueKind.Object) Add(sentences);
        }
        if (list.Count == 0 && Find(root, "text") is { ValueKind: JsonValueKind.String } text && !string.IsNullOrWhiteSpace(text.GetString()))
            list.Add(Make(text.GetString()!, null, null, null));
        var mayBeEmpty = chunk.Channel != AudioChannel.Mixed || chunk.NonSpeechRanges?.Any(range =>
            range.StartMs == 0 && range.EndMs >= chunk.DurationMs) == true;
        if (list.Count == 0 && (!mayBeEmpty || !HasExplicitEmptyTranscript(root)))
            throw new InvalidDataException("响应未包含有效转写文本；原始响应已保留");
        for (var i = 0; i < list.Count; i++) for (var j = i + 1; j < list.Count; j++)
        {
            var a = list[i]; var b = list[j];
            if (a.RawSpeakerId is not null && b.RawSpeakerId is not null && a.RawSpeakerId != b.RawSpeakerId && a.LocalStartMs < b.LocalEndMs && b.LocalStartMs < a.LocalEndMs && a.TimingWarning is null && b.TimingWarning is null)
            { list[i] = a with { IsOverlapping = true }; list[j] = b with { IsOverlapping = true }; }
        }
        return new(list, Find(root, "request_id") is { ValueKind: JsonValueKind.String } id ? id.GetString() : null, Find(root, "usage")?.GetRawText());

        void Add(JsonElement sentence)
        {
            if (sentence.ValueKind != JsonValueKind.Object) return;
            var originalSentence = Text(sentence);
            var uncertain = LowConfidence(sentence);
            if (!sentence.TryGetProperty("words", out var words) || words.ValueKind != JsonValueKind.Array || words.GetArrayLength() == 0)
            {
                if (!string.IsNullOrWhiteSpace(originalSentence))
                    list.Add(Make(originalSentence, Speaker(sentence), Time(sentence, "begin_time", "start_time", "start"),
                        Time(sentence, "end_time", "end"), originalSentence, uncertain: uncertain));
                return;
            }
            var wordNodes = words.EnumerateArray().ToArray();
            var rawWords = words.GetRawText();
            var authoritative = originalSentence is { Length: > 0 } ? originalSentence : ReconstructWords(wordNodes);
            if (string.IsNullOrWhiteSpace(authoritative)) return;
            if (!TryAlignWords(authoritative, wordNodes, out var starts))
            {
                // Missing/mismatched words do not justify dropping any sentence text or guessing its speaker.
                list.Add(Make(authoritative, null, Time(sentence, "begin_time", "start_time", "start"), Time(sentence, "end_time", "end"),
                    originalSentence, rawWords, uncertain || wordNodes.Any(LowConfidence)));
                return;
            }
            var speakers = wordNodes.Select(word => word.TryGetProperty("speaker_id", out _) ? Speaker(word) : Speaker(sentence)).ToArray();
            for (var first = 0; first < wordNodes.Length;)
            {
                var last = first;
                if (speakers[first] is not null)
                    while (last + 1 < wordNodes.Length && speakers[last + 1] == speakers[first]) last++;
                var start = first == 0 ? 0 : starts[first];
                var end = last + 1 == wordNodes.Length ? authoritative.Length : starts[last + 1];
                var localStart = Time(wordNodes[first], "begin_time", "start_time", "start");
                var localEnd = Time(wordNodes[last], "end_time", "end");
                var valid = true;
                var wordUncertain = uncertain;
                for (var i = first; i <= last; i++)
                {
                    valid &= Valid(Time(wordNodes[i], "begin_time", "start_time", "start"), Time(wordNodes[i], "end_time", "end"));
                    wordUncertain |= LowConfidence(wordNodes[i]);
                }
                list.Add(Make(authoritative[start..end], speakers[first], valid ? localStart : null, valid ? localEnd : null,
                    originalSentence, rawWords, wordUncertain));
                first = last + 1;
            }
        }
        bool Valid(long? s, long? e) => s >= 0 && e > s && e <= chunk.SampleCount * 1000 / chunk.SampleRate;
        Utterance Make(string text, string? speaker, long? s, long? e, string? originalSentence = null, string? rawWords = null,
            bool uncertain = false)
        {
            var valid = Valid(s, e);
            return new(Guid.NewGuid(), chunk.RecordingId, chunk.Id, list.Count, text, null, speaker, valid ? chunk.StartMs + s : null, valid ? chunk.StartMs + e : null, s, e,
                TimingWarning: valid ? null : "时间戳缺失、倒序或越界", OriginalSentenceText: originalSentence, OriginalWordsJson: rawWords)
            {
                RecognitionWarning = uncertain ? "识别接口返回较低置信度，请回听核对。" : null
            };
        }
    }

    private static bool HasExplicitEmptyTranscript(JsonElement root)
    {
        if (Find(root, "output") is not { ValueKind: JsonValueKind.Object } output) return false;
        return output.TryGetProperty("sentences", out var sentences)
                && sentences.ValueKind == JsonValueKind.Array && sentences.GetArrayLength() == 0
            || output.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                && string.IsNullOrWhiteSpace(text.GetString());
    }

    private static bool LowConfidence(JsonElement element) => element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty("confidence", out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out var score) && score is >= 0 and < 0.6;

    private static bool TryAlignWords(string sentence, IReadOnlyList<JsonElement> words, out int[] starts)
    {
        starts = new int[words.Count];
        var cursor = 0;
        for (var i = 0; i < words.Count; i++)
        {
            var token = Text(words[i])?.Trim();
            if (string.IsNullOrEmpty(token)) return false;
            var start = sentence.IndexOf(token, cursor, StringComparison.Ordinal);
            if (start < 0 || !IsSeparator(sentence.AsSpan(cursor, start - cursor))) return false;
            starts[i] = start;
            cursor = start + token.Length;
        }
        return IsSeparator(sentence.AsSpan(cursor));
    }
    private static bool IsSeparator(ReadOnlySpan<char> text)
    {
        foreach (var c in text) if (!char.IsWhiteSpace(c) && !char.IsPunctuation(c) && !char.IsSymbol(c)) return false;
        return true;
    }
    private static string ReconstructWords(IReadOnlyList<JsonElement> words)
    {
        var result = new StringBuilder();
        foreach (var word in words)
        {
            var token = Text(word); if (string.IsNullOrEmpty(token)) continue;
            if (result.Length > 0 && char.IsAsciiLetterOrDigit(result[^1]) && char.IsAsciiLetterOrDigit(token[0])) result.Append(' ');
            result.Append(token);
            if (word.TryGetProperty("punctuation", out var punctuation) && punctuation.ValueKind == JsonValueKind.String && punctuation.GetString() is { Length: > 0 } p && !token.EndsWith(p, StringComparison.Ordinal)) result.Append(p);
        }
        return result.ToString();
    }
    private static JsonElement? Find(JsonElement node, string name, int depth = 0)
    {
        if (depth > 8 || node.ValueKind != JsonValueKind.Object) return null;
        if (node.TryGetProperty(name, out var found)) return found;
        foreach (var property in node.EnumerateObject()) if (property.Value.ValueKind == JsonValueKind.Object && Find(property.Value, name, depth + 1) is { } nested) return nested;
        return null;
    }
    private static string? Speaker(JsonElement e)
    {
        if (!e.TryGetProperty("speaker_id", out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        var s = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null;
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }
    private static string? Text(JsonElement e) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
    private static long? Time(JsonElement e, params string[] keys)
    {
        foreach (var key in keys) if (e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt64(out var integer)) return integer;
            if (value.TryGetDouble(out var number) && double.IsFinite(number) && number >= long.MinValue && number < long.MaxValue) return (long)Math.Round(number);
        }
        return null;
    }
}
