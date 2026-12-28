using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MeetingAudioAgent.Core.Meetings;

/// <summary>Local spelling hints. Unrelated terms, aliases and uncertain transcript lines stay out of the prompt.</summary>
public static partial class MeetingGlossary
{
    private sealed record Term(string Name, string[] Aliases, string? Project);
    private const int MaxTerms = 60, MaxAliases = 5, MaxLength = 48;

    /// <summary>Returns a user-facing validation message or null. Never echoes glossary content in errors.</summary>
    public static string? Validate(string? text) => Read(text, out _);

    private static string? Read(string? text, out List<Term> terms)
    {
        terms = [];
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.Length > 20_000) return "纪要术语表最多 20,000 个字符。";
        var keys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var row = 0;
        foreach (var raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            row++;
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (terms.Count >= MaxTerms) return $"纪要术语表最多 {MaxTerms} 行有效条目。";
            string? project = null;
            var entry = raw.Trim();
            if (entry[0] is '[' or '［')
            {
                var end = entry.IndexOfAny([']', '］']);
                project = end > 1 ? FoldWidth(entry[1..end].Trim()) : "";
                if (!ValidWord(project))
                    return $"纪要术语表第 {row} 行请在方括号内填写 1–{MaxLength} 字的项目编号或名称。";
                entry = entry[(end + 1)..].TrimStart();
            }
            var pair = entry.Split(['=', '＝'], StringSplitOptions.TrimEntries);
            if (pair.Length > 2) return $"纪要术语表第 {row} 行只能用一个等号分隔规范词与别名。";
            var aliases = pair.Length == 1 ? [] : pair[1].Split([',', '，', '、'], StringSplitOptions.TrimEntries);
            if (aliases.Length > MaxAliases) return $"纪要术语表第 {row} 行最多 {MaxAliases} 个别名。";
            foreach (var spelling in aliases.Prepend(pair[0]))
            {
                var word = project is null ? spelling : FoldWidth(spelling);
                if (!ValidWord(word))
                    return $"纪要术语表第 {row} 行请填写 1–{MaxLength} 字的词语，别名用逗号分隔。";
                var key = project is null ? word : $"[{project}]{word}";
                if (!keys.TryAdd(key, row) && keys[key] != row)
                    return $"纪要术语表第 {row} 行与第 {keys[key]} 行有同名词或别名，请消除歧义。";
            }
            terms.Add(new(pair[0], aliases.Where(alias => !alias.Equals(pair[0], StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), project));
        }
        return null;
    }

    // Keep JSON/markdown instructions and other controls out of the spelling list.
    [GeneratedRegex(@"\A[\p{L}\p{N}\p{M} _./+#&()（）·:：\-–－]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    private static bool ValidWord(string value) =>
        value.Length is > 0 and <= MaxLength && Word().IsMatch(value) && value.Any(char.IsLetterOrDigit);

    // Compare full-width ASCII locally, without changing quotes or folding unrelated
    // compatibility characters (for example, circled numbers) into project codes.
    private static string FoldWidth(string value)
    {
        if (!value.AsSpan().ContainsAnyInRange('！', '～') && !value.Contains('　')) return value;
        return string.Create(value.Length, value, static (buffer, source) =>
        {
            for (var i = 0; i < source.Length; i++)
                buffer[i] = source[i] switch
                {
                    >= '！' and <= '～' => (char)(source[i] - 0xFEE0),
                    '　' => ' ',
                    var c => c
                };
        });
    }

    // Keep a project distinct from sibling model codes such as X6102, 6102-A or 6102.1.
    // Chinese names need a word break or an explicit 项目 suffix.
    private static bool ProjectBoundary(string line, int start, int end)
    {
        static bool Attached(string text, int index, int step)
        {
            var c = text[index];
            var next = index + step;
            return char.IsAsciiLetter(c) || char.IsDigit(c) || c is '_' or '+' ||
                (c is '-' or '‐' or '‑' or '–' or '—' or '.') && (uint)next < text.Length && char.IsAsciiLetterOrDigit(text[next]);
        }
        if (start > 0 && (Attached(line, start - 1, -1) ||
            !char.IsAscii(line[start]) && char.IsLetter(line[start - 1]))) return false;
        if (end < line.Length && (Attached(line, end, 1) ||
            !char.IsAscii(line[end - 1]) && char.IsLetter(line[end]) && !line.AsSpan(end).StartsWith("项目"))) return false;
        return true;
    }

    private static bool Contains(string line, string word, bool project = false)
    {
        static bool Token(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
        for (var start = 0; start <= line.Length - word.Length; )
        {
            var index = line.IndexOf(word, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;
            var end = index + word.Length;
            if (project ? ProjectBoundary(line, index, end)
                : (index == 0 || !Token(word[0]) || !Token(line[index - 1]))
                    && (end == line.Length || !Token(word[^1]) || !Token(line[end]))) return true;
            start = index + 1;
        }
        return false;
    }

    private static List<Term> Matched(List<Term> terms, IReadOnlyList<MeetingLine> lines, bool selectedForMeeting = false)
    {
        var hasProjects = terms.Any(term => term.Project is not null);
        var clear = hasProjects ? lines.Where(line => line.RecognitionWarning is null)
            .Select(line => FoldWidth(line.Text)).ToArray() : [];
        var matches = new List<Term>();
        foreach (var term in terms)
        {
            if (!selectedForMeeting && term.Project is { } project &&
                !clear.Any(line => Contains(line, project, project: true))) continue;
            bool Heard(string word)
            {
                if (term.Project is null)
                    return lines.Any(line => line.RecognitionWarning is null && Contains(line.Text, word));
                var folded = FoldWidth(word);
                return !folded.Equals(term.Project, StringComparison.OrdinalIgnoreCase) &&
                    clear.Any(line => Contains(line, folded));
            }
            var aliases = term.Aliases.Where(Heard).ToArray();
            if (aliases.Length != 0 || Heard(term.Name)) matches.Add(term with { Aliases = aliases });
        }
        if (selectedForMeeting || matches.Count < 2 || matches.All(term => term.Project is null)) return matches;

        // A shared spelling can be valid in separate projects. With both in this meeting,
        // omit the conflicting hints before splitting, even if the two markers are far apart.
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Only scoped terms introduce width-insensitive collisions. Keep existing global
        // terms distinct under their original spelling rules.
        foreach (var term in matches.OrderBy(term => term.Project is null))
        {
            var name = FoldWidth(term.Name);
            foreach (var spelling in term.Aliases.Prepend(term.Name))
            {
                var key = FoldWidth(spelling);
                if (owners.TryGetValue(key, out var other) && !name.Equals(other, StringComparison.OrdinalIgnoreCase))
                {
                    ambiguous.Add(name);
                    ambiguous.Add(other);
                }
                else if (term.Project is not null) owners[key] = name;
            }
        }
        matches.RemoveAll(term => ambiguous.Contains(FoldWidth(term.Name)));
        return matches;
    }

    // Reduce the glossary before saving a queued job, and scope it again to each outgoing block.
    internal static string? ForMeeting(string? text, IReadOnlyList<MeetingLine> lines, out string? error)
    {
        // Do not block library discovery or persist malformed hand-edited settings in a job.
        error = Read(text, out var terms);
        if (error is not null || terms.Count == 0) return null;
        var selected = Matched(terms, lines).Select(term =>
            (term.Project is null ? "" : $"[{term.Project}]") + term.Name +
            (term.Aliases.Length == 0 ? "" : "=" + string.Join(",", term.Aliases)));
        var result = string.Join("\n", selected);
        return result.Length == 0 ? null : result;
    }

    internal static void AddTo(JsonObject input, string? text, IReadOnlyList<MeetingLine> lines)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (Read(text, out var terms) is { } error) throw new GenerationFailureException(error);
        var hints = new JsonArray();
        // Effective already established project evidence across the whole meeting.
        // A later block still needs its own reliable term match. Never attach local project
        // labels or scoped aliases to a request, even if they appeared in the source.
        var matched = Matched(terms, lines, selectedForMeeting: true);
        var emitted = matched.Where(term => term.Project is null).Select(term => FoldWidth(term.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var term in matched)
        {
            if (term.Project is not null && !emitted.Add(FoldWidth(term.Name))) continue;
            var hint = new JsonObject { ["term"] = term.Name };
            if (term.Project is null)
                hint["aliases"] = new JsonArray(term.Aliases.Select(alias => (JsonNode?)JsonValue.Create(alias)).ToArray());
            hints.Add(hint);
        }
        if (hints.Count > 0) input["glossary"] = hints;
    }

    internal static TextProcessing.TextApiConfiguration Effective(TextProcessing.TextApiConfiguration configuration,
        IReadOnlyList<MeetingLine> lines)
    {
        if (configuration.MinutesGlossary is null) return configuration;
        var matched = ForMeeting(configuration.MinutesGlossary, lines, out var error);
        return configuration with { MinutesGlossary = matched, MinutesGlossaryError = error };
    }

    internal static bool Permitted(string? authorized, string? saved)
    {
        if (string.IsNullOrWhiteSpace(saved)) return true;
        return Read(authorized, out var current) is null && Read(saved, out var expected) is null
            && expected.All(term => current.Any(item => item.Name == term.Name
                && string.Equals(item.Project, term.Project, StringComparison.OrdinalIgnoreCase)
                && term.Aliases.All(alias => item.Aliases.Contains(alias, StringComparer.Ordinal))));
    }
}
