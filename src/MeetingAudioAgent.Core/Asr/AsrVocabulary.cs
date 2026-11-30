using System.Text;
using Microsoft.VisualBasic.FileIO;

namespace MeetingAudioAgent.Core.Asr;

public sealed record HotwordImportIssue(int Line, string Term, string Reason);
public sealed record HotwordImportResult(IReadOnlyList<string> Added, IReadOnlyList<HotwordImportIssue> Duplicates,
    IReadOnlyList<HotwordImportIssue> Failed);

public static class AsrVocabulary
{
    public const int Limit = 2000;

    public static bool Supports(string? model) =>
        string.Equals(model?.Trim(), "qwen-audio-3.1-asr-flash", StringComparison.OrdinalIgnoreCase)
        || string.Equals(model?.Trim(), "qwen-audio-3.0-asr-flash", StringComparison.OrdinalIgnoreCase);

    public static bool TryNormalize(string? value, out string term, out string? error)
    {
        term = "";
        error = "请填写一个人名、型号或术语。";
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        if (trimmed.Length > 4096 || trimmed.Any(char.IsControl))
        {
            error = "词条含有控制字符或异常长的文本。";
            return false;
        }
        try { trimmed = trimmed.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { error = "词条字符无效。"; return false; }
        var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        term = string.Join(' ', parts);
        if (!term.EnumerateRunes().Any(Rune.IsLetterOrDigit)) return false;
        if (term.Any(character => character > 127) ? term.EnumerateRunes().Count() > 15 : parts.Length > 7)
        {
            error = "含非 ASCII 字符的词条最多 15 个字符，纯 ASCII 词条最多 7 个以空格分隔的片段。";
            return false;
        }
        error = null;
        return true;
    }

    public static string[] Clean(IEnumerable<string>? terms)
    {
        if (terms is null) return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in terms)
        {
            if (TryNormalize(value, out var term, out _)) seen.Add(term);
            if (seen.Count >= Limit) break;
        }
        return seen.ToArray();
    }

    public static HotwordImportResult Import(string text, IEnumerable<string>? existing, bool csv = false)
    {
        var seen = new HashSet<string>(Clean(existing), StringComparer.OrdinalIgnoreCase);
        var added = new List<string>();
        var duplicates = new List<HotwordImportIssue>();
        var failed = new List<HotwordImportIssue>();
        void Add(long line, string? value)
        {
            value = value?.Trim() ?? "";
            var number = (int)Math.Min(int.MaxValue, line);
            if (!TryNormalize(value, out var term, out var reason))
                failed.Add(new HotwordImportIssue(number, value, reason!));
            else if (seen.Contains(term))
                duplicates.Add(new HotwordImportIssue(number, value, "词表中已有这一词条。"));
            else if (seen.Count >= Limit)
                failed.Add(new HotwordImportIssue(number, value, "词表已达到 2000 条。"));
            else
            {
                seen.Add(term);
                added.Add(term);
            }
        }

        text = text.TrimStart('\uFEFF');
        if (csv)
        {
            using var reader = new StringReader(text);
            using var parser = new TextFieldParser(reader) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = true };
            parser.SetDelimiters(",");
            while (!parser.EndOfData)
            {
                var line = parser.LineNumber;
                try
                {
                    var fields = parser.ReadFields();
                    var first = fields?.FirstOrDefault();
                    if (line == 1 && (first is "热词" or "词条" || string.Equals(first, "term", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    Add(line, first);
                }
                catch (MalformedLineException) { failed.Add(new HotwordImportIssue(
                    (int)Math.Min(int.MaxValue, parser.ErrorLineNumber), parser.ErrorLine, "CSV 行格式有误。")); }
            }
        }
        else
        {
            using var reader = new StringReader(text);
            for (var line = 1; reader.ReadLine() is { } value; line++)
                if (!string.IsNullOrWhiteSpace(value)) Add(line, value);
        }
        return new HotwordImportResult(added, duplicates, failed);
    }
}
