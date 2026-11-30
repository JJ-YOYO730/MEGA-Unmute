using System.Text;
using System.Text.RegularExpressions;

namespace MeetingAudioAgent.Core;

public sealed record PersonNameMention(Guid PersonId, string KnownName, string SpokenName, bool IsExact, bool IsSelfIntroduction);

public static partial class PersonNameMentions
{
    private const string Han = @"[\u3400-\u9FFF]";
    private const string IntroEnd = @"(?=$|[\s，,。.!！?？；;、：:]|(?:请|说|来|看|负责|跟进|确认|讲|帮))";

    [GeneratedRegex(@"(?<cue>大家好[，, ]*我是|我叫|我是|我的名字是|请问|麻烦|联系|我找|请|让|找|@)\s*(?<name>" + Han + "{2,4})" + IntroEnd,
        RegexOptions.CultureInvariant)]
    private static partial Regex NameAfterCue();

    [GeneratedRegex(@"(?:^|[，,。.!！?？；;、：:\s])(?<name>小" + Han + "|" + Han + "(?:工|老师|总|经理|哥|姐))" + IntroEnd,
        RegexOptions.CultureInvariant)]
    private static partial Regex NicknameAtClauseStart();

    [GeneratedRegex(@"(?:^|[，,。.!！?？；;、：:\s])(?:大家好[，, ]*)?(?:我叫|我是|我的名字是|I am|I'm|my name is)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SelfIntroductionPrefix();

    public static IReadOnlyList<PersonNameMention> Find(string text, IReadOnlyDictionary<Guid, string> people)
    {
        if (people.Count == 0 || string.IsNullOrWhiteSpace(text)) return [];
        var normalized = text.Normalize(NormalizationForm.FormKC);
        var names = people.Select(person => (Id: person.Key, Original: person.Value, Name: person.Value.Trim().Normalize(NormalizationForm.FormKC)))
            .Where(person => person.Name.Length >= 2 && person.Name.Any(char.IsLetter)
                && !person.Name.StartsWith("说话人", StringComparison.Ordinal) && !person.Name.StartsWith("人物", StringComparison.Ordinal))
            .ToArray();
        var matches = new List<(int Index, int Length, PersonNameMention Mention)>();
        foreach (var person in names)
        {
            var position = 0;
            var hanName = person.Name.All(IsHan);
            while (position < normalized.Length)
            {
                var start = normalized.IndexOf(person.Name, position, StringComparison.OrdinalIgnoreCase);
                if (start < 0) break;
                position = start + person.Name.Length;
                if (!hanName && (!Boundary(normalized, start - 1) || !Boundary(normalized, position))) continue;
                var self = SelfIntroductionPrefix().IsMatch(normalized[..start]);
                matches.Add((start, person.Name.Length, new(person.Id, person.Original, normalized[start..position], true, self)));
            }
        }

        // When one roster name is the start of another, prefer the complete spoken name.
        var exactMatches = matches.Where(candidate => !matches.Any(other => other.Length > candidate.Length
            && other.Index <= candidate.Index && other.Index + other.Length >= candidate.Index + candidate.Length)).ToList();
        var detected = NameAfterCue().Matches(normalized).Concat(NicknameAtClauseStart().Matches(normalized));
        foreach (Match spoken in detected)
        {
            var token = spoken.Groups["name"];
            if (exactMatches.Any(exact => exact.Index < token.Index + token.Length && token.Index < exact.Index + exact.Length)) continue;
            var nearby = names.Where(known => known.Name.All(IsHan) && IsNearby(token.Value, known.Name)).ToArray();
            if (nearby.Length != 1) continue;
            var person = nearby[0];
            var self = SelfIntroductionPrefix().IsMatch(normalized[..token.Index]);
            exactMatches.Add((token.Index, token.Length, new(person.Id, person.Original, token.Value, false, self)));
        }
        return exactMatches.OrderBy(candidate => candidate.Index).Select(candidate => candidate.Mention)
            .DistinctBy(candidate => (candidate.PersonId, candidate.SpokenName, candidate.IsSelfIntroduction)).ToArray();
    }

    private static bool IsHan(char value) => value is >= '\u3400' and <= '\u9FFF';

    private static bool Boundary(string text, int index) => index < 0 || index >= text.Length || !char.IsLetterOrDigit(text[index]) || IsHan(text[index]);

    private static bool IsNearby(string spoken, string known)
    {
        if (spoken.Length == 2 && spoken[0] == '小') return spoken[1] == known[0];
        if (spoken[0] != known[0]) return false;
        var suffix = spoken[1..];
        if (suffix is "工" or "老师" or "总" or "经理" or "哥" or "姐") return true;
        return spoken.Length == known.Length && spoken.Zip(known).Count(pair => pair.First != pair.Second) == 1;
    }
}
