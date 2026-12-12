using System.Text;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Contracts;

namespace MeetingAudioAgent.Core.Meetings;

internal enum NameRole { Owner, Recipient, RequestedFrom }

/// <summary>Links names only in recognized person positions or explicitly typed person fields.</summary>
internal sealed partial class MeetingPersonNames
{
    private sealed record Spelling(MeetingPersonName Person, string Text, string Toned, string Loose);
    private sealed record Mention(int Start, string Spoken, MeetingPersonName Person);
    internal sealed record EvidencedName(MeetingPersonName Person, string Spoken);
    internal readonly record struct Presentation(string Text, IReadOnlyList<PersonNameLink> Links);

    private readonly ILookup<string, Spelling> exact;
    private readonly ILookup<string, Spelling> phonetic;
    private readonly IReadOnlyDictionary<Guid, MeetingPersonName> roster;

    internal MeetingPersonNames(IReadOnlyList<MeetingPersonName> people)
    {
        roster = people.ToDictionary(person => person.PersonId);
        var spellings = people.SelectMany(person => new[] { person.Name }.Concat(person.Aliases)
            .Select(Normalize).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(value =>
            {
                var (toned, loose) = WindowsPinyin.Pronounce(value);
                return new Spelling(person, value, toned, loose);
            })).ToArray();
        exact = spellings.ToLookup(spelling => spelling.Text, StringComparer.OrdinalIgnoreCase);
        phonetic = spellings.Where(spelling => spelling.Loose.Length > 0)
            .ToLookup(spelling => spelling.Loose, StringComparer.Ordinal);
    }

    internal static IReadOnlyList<MeetingPersonName> Roster(IReadOnlyList<PersonProfile> people, Guid? selfPersonId) => people
        .Where(person => !string.IsNullOrWhiteSpace(person.Name) && !MinutesIdentityText.IsUnknownRole(person.Name))
        .OrderBy(person => person.Name, StringComparer.Ordinal).ThenBy(person => person.Id)
        .Select(person => new MeetingPersonName(person.Id, person.Name.Trim(), PersonAliases.ForProfile(person, selfPersonId))).ToArray();

    // Select locally before persisting a job and again before transport (including old jobs).
    // Never attach the rest of a profile's aliases just because a speaker is known.
    internal static IReadOnlyList<MeetingPersonName>? ForRequest(MeetingTranscript source, IReadOnlyList<MeetingPersonName>? profiles)
    {
        if (profiles is not { Count: > 0 }) return profiles;
        var visible = new HashSet<Guid>();
        var evidence = new Dictionary<Guid, HashSet<string>>();
        var resolver = new MeetingPersonNames(profiles);
        foreach (var line in source.Lines.Where(line => line.RecognitionWarning is null && !string.IsNullOrWhiteSpace(line.Text)))
        {
            if (MinutesSpeakerLabels.IsConfirmed(line) && line.SpeakerIdentity is { } identity && TryPersonId(identity, out var id)
                && resolver.roster.TryGetValue(id, out var speaker) && string.Equals(line.Speaker, speaker.Name, StringComparison.Ordinal))
                visible.Add(id);
            // With exclusions a name in the remaining text could refer to the excluded speaker.
            // Do not supplement those meetings from the local directory.
            if (source.SpeakerExclusionVersion is not null) continue;
            foreach (var mention in resolver.Mentions(line.Text))
            {
                var key = mention.Person.PersonId;
                visible.Add(key);
                if (!evidence.TryGetValue(key, out var forms))
                    evidence.Add(key, forms = new(StringComparer.OrdinalIgnoreCase));
                forms.Add(Normalize(mention.Spoken));
            }
        }
        return profiles.Where(person => visible.Contains(person.PersonId))
            .Select(person => person with { Aliases = evidence.TryGetValue(person.PersonId, out var forms)
                ? person.Aliases.Where(alias => forms.Contains(Normalize(alias)) && alias != person.Name).ToArray()
                : [] }).ToArray();
    }

    internal Presentation PresentText(string text) => Present(text, Mentions(text));

    internal Presentation PresentRole(string text, string? identity = null, string? evidenceSpelling = null)
    {
        var label = MinutesFactEvidence.ActorName(text);
        if (label.Length == 0) return new(text, []);
        var id = Guid.Empty;
        var hasConfirmedIdentity = identity is not null && TryPersonId(identity, out id);
        var matched = Match(label, out _, out var literal);
        var person = hasConfirmedIdentity ? roster.GetValueOrDefault(id) : matched;
        if (person is null) return new(text, []);
        var start = text.IndexOf(label, StringComparison.Ordinal);
        if (label == person.Name)
            return evidenceSpelling is { Length: > 0 } spoken && spoken != label
                ? new(text, [new(start, label.Length, spoken, person.Name, person.PersonId)]) : new(text, []);
        if (matched?.PersonId != person.PersonId || !literal && !hasConfirmedIdentity && string.IsNullOrEmpty(evidenceSpelling))
            return new(text, []);
        return Present(text, [new(start, label, person)]);
    }

    internal EvidencedName? ResolveRole(string? label, IEnumerable<string> evidence, NameRole role)
    {
        if (string.IsNullOrWhiteSpace(label) || Match(MinutesFactEvidence.ActorName(label)) is not { } person) return null;
        var names = evidence.SelectMany(line => Mentions(line)
                .Where(mention => mention.Person.PersonId == person.PersonId && Supports(line, mention.Spoken, role)))
            .Select(mention => mention.Spoken).Distinct(StringComparer.Ordinal).ToArray();
        if (names.Length == 1) return new(person, names[0]);
        var written = MinutesFactEvidence.ActorName(label);
        return names.Contains(written, StringComparer.Ordinal) ? new(person, written) : null;
    }

    internal bool AmbiguousRole(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;
        _ = Match(MinutesFactEvidence.ActorName(label), out var ambiguous, out _);
        return ambiguous;
    }

    internal static bool TryPersonId(string identity, out Guid id)
    {
        id = default;
        return identity.StartsWith("person:", StringComparison.Ordinal) && Guid.TryParse(identity.AsSpan("person:".Length), out id);
    }

    private static bool Supports(string text, string name, NameRole role) => role switch
    {
        NameRole.Owner => MinutesFactEvidence.SupportsOwner(text, name),
        NameRole.Recipient => MinutesFactEvidence.SupportsRecipient(text, name),
        NameRole.RequestedFrom => RequestedName().Matches(text).Any(match => match.Groups["name"].Value == name),
        _ => false
    };

    private MeetingPersonName? Match(string written) => Match(written, out _, out _);

    private MeetingPersonName? Match(string written, out bool ambiguous, out bool literal)
    {
        var token = Normalize(written);
        var spelled = exact[token].DistinctBy(spelling => spelling.Person.PersonId).Take(2).ToArray();
        ambiguous = spelled.Length > 1;
        literal = spelled.Length == 1;
        if (ambiguous) return null;
        if (spelled is [var formal] && Normalize(formal.Person.Name).Equals(token, StringComparison.OrdinalIgnoreCase))
            return formal.Person;
        if (phonetic.Count == 0) return spelled.SingleOrDefault()?.Person;

        var (toned, loose) = WindowsPinyin.Pronounce(token);
        var candidates = spelled.Concat(phonetic[loose].Where(spelling =>
        {
            // Require matching tones; explicit aliases are included above.
            var distance = EditDistance(token, spelling.Text);
            return distance <= 1 && toned == spelling.Toned || distance == 2 && token.Length >= 3 && token[0] == spelling.Text[0] && toned == spelling.Toned;
        })).DistinctBy(spelling => spelling.Person.PersonId).Take(2).ToArray();
        ambiguous = candidates.Length > 1;
        return candidates is [var unique] ? unique.Person : null;
    }

    private IEnumerable<Mention> Mentions(string text)
    {
        if (roster.Count == 0 || string.IsNullOrWhiteSpace(text)) yield break;
        var candidates = ClauseSubject().Matches(text).Concat(AssignedName().Matches(text))
            .Concat(AddressedName().Matches(text)).Concat(RequestedName().Matches(text))
            .Select(match => (Name: match.Groups["name"], PersonContext: match.Groups["person"].Success))
            .OrderBy(candidate => candidate.Name.Index).ThenByDescending(candidate => candidate.Name.Length)
            .ThenByDescending(candidate => candidate.PersonContext).DistinctBy(candidate => (candidate.Name.Index, candidate.Name.Length)).ToArray();
        if (candidates.Length == 0) yield break;
        var quotes = QuotedText().Matches(text);
        var end = 0;
        foreach (var (match, personContext) in candidates)
        {
            if (match.Index < end || quotes.Any(quote => quote.Index < match.Index + match.Length && match.Index < quote.Index + quote.Length)
                || Match(match.Value, out _, out var literal) is not { } person || !literal && !personContext) continue;
            end = match.Index + match.Length;
            yield return new(match.Index, match.Value, person);
        }
    }

    private static Presentation Present(string text, IEnumerable<Mention> mentions)
    {
        var links = new List<PersonNameLink>();
        var delta = 0;
        foreach (var mention in mentions)
        {
            if (mention.Person.Name == mention.Spoken) continue;
            links.Add(new(mention.Start + delta, mention.Person.Name.Length, mention.Spoken, mention.Person.Name, mention.Person.PersonId));
            delta += mention.Person.Name.Length - mention.Spoken.Length;
        }
        return new(PersonNameLink.Display(text, links), links);
    }

    private static string Normalize(string value) => value.Trim().Normalize(NormalizationForm.FormKC);

    private static int EditDistance(string left, string right)
    {
        Span<int> row = stackalloc int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++) row[j] = j;
        for (var i = 1; i <= left.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= right.Length; j++)
            {
                var previous = row[j];
                row[j] = Math.Min(Math.Min(row[j - 1], previous) + 1, diagonal + (left[i - 1] == right[j - 1] ? 0 : 1));
                diagonal = previous;
            }
        }
        return row[^1];
    }

    private const string Clause = @"(?:^|[，,。！？!?；;、：:\r\n])\s*";
    private const string End = @"(?:$|[，,。！？!?；;、\r\n])";
    private const string Name = @"(?<name>[\u3400-\u9FFF]{2,6}?|[A-Za-z][A-Za-z0-9 .'’·-]{0,30}?)";
    internal const string Time = @"(?:今天|今日|明天|明日|后天|今晚|明早|(?:本|下|这|次)(?:周|星期)[一二三四五六日天]?|(?:周|星期)[一二三四五六日天]|[0-9]{1,2}[日号])(?:上午|下午|晚上|之前|前)?";
    internal const string TaskVerb = @"(?:负责(?!人)|牵头|承担|承接|执行|跟进|对接|主办|完成|提交|补交|交付|发出|发给|发送|发放|同步|提供|核对|复测|确认|补充|整理|上传|更新|回复|处理|汇报|反馈)";
    private const string PersonVerb = @"(?<person>负责(?!人)|牵头|主办|出席|参会|建议|表示|说[：:]|提到|指出|说明|提出|答应|承诺|同意|回应|反对|提醒|要求|强调|认为)";
    private const string Action = @"(?:(?:来|会|将|先|再|去)?(?:" + PersonVerb + "|" + TaskVerb
        + @"|把[^，,。！？；;]{1,28}?" + TaskVerb + "))";
    private const string Predicate = @"(?=\s*(?:[，,]\s*)?(?:" + Time + @"\s*(?:前|之前)?\s*)?" + Action + ")";

    [GeneratedRegex(Clause + @"(?:(?:因此|另外|随后|接下来|后续|会上|本次|" + Time + @")\s*)?" + Name + Predicate,
        RegexOptions.CultureInvariant)]
    private static partial Regex ClauseSubject();

    [GeneratedRegex(@"(?:改由|交由|分配给|安排|指定|决定由|确定由|由|(?<person>委托|(?:负责人|执行人|责任人)\s*[：:]|@))\s*" + Name
        + @"(?:" + Predicate + @"|(?=\s*" + End + @"))", RegexOptions.CultureInvariant)]
    private static partial Regex AssignedName();

    [GeneratedRegex(@"(?:提交给|交付给|发给|转交给|交给|同步给|转给|联系|对接|通知|给|询问|(?<person>抄送给?|请教|(?:接收方|收件人)\s*[：:]))\s*" + Name
        + @"(?=\s*(?:" + End + @"|过目|查阅|审阅|确认|评审|处理))", RegexOptions.CultureInvariant)]
    private static partial Regex AddressedName();

    [GeneratedRegex(@"(?:(?<person>请|麻烦|委托)|安排|让)\s*" + Name + Predicate, RegexOptions.CultureInvariant)]
    private static partial Regex RequestedName();

    [GeneratedRegex("“[^”]*”|「[^」]*」|『[^』]*』|‘[^’]*’|\"[^\"\\r\\n]*\"", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedText();
}
