using System.Text;

namespace MeetingAudioAgent.Core.Meetings;

internal static class MinutesProofQuote
{
    internal static bool HasWords(string text) => text.EnumerateRunes().Any(Rune.IsLetterOrDigit);

    internal static string? FromOriginalLine(string line, string? quote)
    {
        if (!HasWords(line)) return null;
        if (string.IsNullOrEmpty(quote)) return line; // A reference without a quote cites this whole line.
        if (!HasWords(quote)) return null;
        var exact = line.IndexOf(quote, StringComparison.Ordinal);
        if (exact >= 0) return line.Substring(exact, quote.Length);

        // Match formatting on a temporary index, and publish only the exact source span.
        // Preserve punctuation positions, lexical word breaks and every letter and digit.
        var offsets = new List<int>(line.Length);
        var indexed = NormalizeFormatting(line, offsets);
        var key = NormalizeFormatting(quote);
        var start = indexed.IndexOf(key, StringComparison.Ordinal);
        if (start < 0 || indexed.IndexOf(key, start + 1, StringComparison.Ordinal) >= 0) return null;
        var first = offsets[start];
        var last = offsets[start + key.Length - 1];
        if (first > 0 && IsAsciiWordCharacter(line[first - 1]) && IsAsciiWordCharacter(line[first])
            || last + 1 < line.Length && IsAsciiWordCharacter(line[last]) && IsAsciiWordCharacter(line[last + 1]))
            return null;
        return line[first..(last + 1)];
    }

    private static string NormalizeFormatting(string text, List<int>? offsets = null)
    {
        var normalized = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var start = index;
            var current = text[index];
            if (char.IsWhiteSpace(current))
            {
                while (index + 1 < text.Length && char.IsWhiteSpace(text[index + 1])) index++;
                if (start == 0 || index + 1 == text.Length) continue;
                var previous = text[start - 1];
                var next = text[index + 1];
                var separatesDigits = IsDot(previous) && BetweenDigits(text, start - 1)
                    || IsDot(next) && BetweenDigits(text, index + 1);
                if (!separatesDigits && (IsHan(previous) || IsHan(next) || char.IsPunctuation(previous) || char.IsPunctuation(next)))
                    continue;
                current = ' ';
            }
            else current = current switch
            {
                '，' => ',', '：' => ':', '；' => ';', '？' => '?', '！' => '!',
                '（' => '(', '）' => ')', '［' => '[', '］' => ']',
                '“' or '”' => '"', '‘' or '’' => '\'',
                '．' => '.',
                '。' when !BetweenDigits(text, index) => '.',
                _ => current
            };
            normalized.Append(current);
            offsets?.Add(start);
        }
        return normalized.ToString();
    }

    private static bool BetweenDigits(string text, int position)
    {
        var left = position - 1;
        var right = position + 1;
        while (left >= 0 && char.IsWhiteSpace(text[left])) left--;
        while (right < text.Length && char.IsWhiteSpace(text[right])) right++;
        return left >= 0 && right < text.Length && char.IsDigit(text[left]) && char.IsDigit(text[right]);
    }

    private static bool IsHan(char value) => value is '\u3007' or >= '\u3400' and <= '\u9fff' or >= '\uf900' and <= '\ufaff';
    private static bool IsDot(char value) => value is '.' or '．' or '。';
    private static bool IsAsciiWordCharacter(char value) => char.IsAsciiLetterOrDigit(value) || value == '_';
}
