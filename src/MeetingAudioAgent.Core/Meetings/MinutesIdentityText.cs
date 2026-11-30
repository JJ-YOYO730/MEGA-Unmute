using System.Text;
using System.Text.RegularExpressions;

namespace MeetingAudioAgent.Core.Meetings;

/// <summary>Suppresses transcript attribution metadata in automatically generated minutes.</summary>
internal static partial class MinutesIdentityText
{
    private const string Speaker = @"(?:S[0-9]{2,}|(?:片段\s*[0-9]+\s*)?(?:发言人|说话人|讲话者)(?:\s*(?:编号\s*)?S?[0-9]+)?)";
    private const string SpeakerList = Speaker + @"(?:\s*[、，,和及与]\s*" + Speaker + @")*";
    private const string Identity = @"(?:真实姓名|姓名(?:与|和|及)身份|姓名|名字|(?:真实|实际|具体)?身份(?:信息)?|发言归属)";
    private const string Status = @"(?:(?:均|仍|尚|暂|还)?(?:未(?:经|能|被|获)?(?:确认|核对|核实|识别|明确|提供|标注)|(?:待|需)(?:确认|核对|明确|核实)|(?:无法|不能|未能)(?:确认|识别|确定|区分|核对)|未知|不明|不详|未定))";
    private const string Context = @"(?:(?:因|由于|目前|当前|本场|本次|会上|会议中?|原文|转写中?|纪要中?|录音中?|部分|多位|所有|各位?|这些|上述|该|此)\s*)*";
    private const string SpeakingVerb = @"表示|说明|指出|报告|反馈|决定|确认|同意|建议|提议|提出|主张|认为|反对|不同意|回应|回复|承诺|答应|提醒|要求|强调|负责|跟进|补充";
    private const string AnnotatedPerson = @"(?:" + Speaker + @"|[\p{L}·]{1,10}(?:工|老师|先生|女士|经理|总))";

    internal static string Clean(string text)
    {
        if (text.Length == 0) return text;
        var hasIdentityNote = false;
        var parts = new List<(string Text, string Separator, bool IdentityOnly)>();
        var start = 0;
        foreach (Match match in Separators().Matches(text))
        {
            if (!match.Groups["separator"].Success) continue;
            Add(text[start..match.Index], match.Value);
            start = match.Index + match.Length;
        }
        Add(text[start..], "");
        if (!hasIdentityNote) return text;

        var result = new StringBuilder(text.Length);
        foreach (var part in parts)
            if (!part.IdentityOnly)
                result.Append(part.Text).Append(part.Separator);
        var cleaned = result.ToString().Trim(' ', '\t', '\r', '\n', '，', ',', '；', ';', '：', ':', '、');
        return NoticeHeading().IsMatch(cleaned) ? "" : cleaned;

        void Add(string value, string separator)
        {
            var clause = value.Trim();
            var onlyIdentity = IsIdentityOnly(clause);
            var anonymous = UnverifiedNamedActor().Replace(value, match => match.Groups["space"].Value + WithoutReporter(match.Groups["verb"].Value));
            var cleaned = Annotation().Replace(anonymous, match => match.Groups["literal"].Success ? match.Value : "");
            hasIdentityNote |= onlyIdentity || cleaned != value;
            parts.Add((cleaned, separator, onlyIdentity));
        }
    }

    internal static bool IsIdentityOnly(string text)
    {
        var clause = NoticePrefix().Replace(text.Trim().Trim('。', '.', '！', '!', '？', '?', '；', ';', '：', ':', '，', ','), "");
        return StatusClause().IsMatch(clause) || ReviewClause().IsMatch(clause) || FormattingClause().IsMatch(clause)
            || AnnotatedSpeakerOnly().IsMatch(clause) || BareSpeakerMetadata().IsMatch(clause);
    }

    internal static bool IsOwnerOnly(string text) => OwnerOnly().IsMatch(text.Trim().TrimEnd('。', '.', '？', '?', '！', '!'));

    internal static bool IsUnknownRole(string text) =>
        AnonymousRole().IsMatch(text.Trim()) || IdentityRole().IsMatch(text.Trim()) || IsIdentityOnly(text) || IsOwnerOnly(text);

    internal static string OmitUnknownActors(string text, HashSet<string> literalCodes) =>
        AnonymousActor().Replace(text, match =>
        {
            if (match.Groups["literal"].Success) return match.Value;
            var code = match.Groups["code"];
            if (code.Success && !match.Groups["role"].Success && literalCodes.Contains(code.Value)) return match.Value;
            return match.Groups["boundary"].Value + WithoutReporter(match.Groups["verb"].Value);
        });

    private static string WithoutReporter(string verb) => verb is "表示" or "说明" or "指出" or "报告" or "反馈" ? "" : verb;

    [GeneratedRegex(@"“[^”]*”|「[^」]*」|『[^』]*』|""[^""\r\n]*""|（[^）]*）|\([^)]*\)|(?<separator>[，,；;。！？!?\r\n])")]
    private static partial Regex Separators();

    [GeneratedRegex(@"(?<literal>“[^”]*”|「[^」]*」|『[^』]*』|""[^""\r\n]*"")|[（(]\s*(?:(?:片段\s*[0-9]+\s*说话人\s*[0-9]+|[^，,（）()]{2,12})\s*[，,]\s*)?(?:姓名(?:及身份)?|身份|说话人身份|发言人身份)\s*"
        + Status + @"\s*[）)]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Annotation();

    [GeneratedRegex(@"^" + Context + @"(?:(?:" + SpeakerList + @"\s*(?:的\s*)?)?" + Identity + @"\s*" + Status
        + @"|" + SpeakerList + @"\s*" + Status + @"|" + Status + @"\s*" + SpeakerList + @"(?:\s*(?:的\s*)?" + Identity
        + @")?|" + Status + @"\s*" + Identity + @"|" + SpeakerList + @"\s*(?:是谁|尚无姓名|未具名))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StatusClause();

    [GeneratedRegex(@"^(?:(?:会后|后续|待|需(?:要)?|请|建议|有待|应|先|再)\s*)*(?:核对|确认|核实|核验|补录|补充|补齐|标注|识别|明确|对齐|查明)\s*"
        + Context + @"(?:" + SpeakerList + @"\s*(?:的\s*)?(?:" + Identity + @"|是谁)|发言归属|发言人编号与姓名的对应关系)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReviewClause();

    [GeneratedRegex(@"^(?:(?:任务|行动项|具体)?(?:责任人|执行人|负责人)?\s*(?:仍|只能|仅能|只能暂时|暂时|可|仅|需)?\s*(?:以|按|用)\s*(?:发言身份键|发言人编号|说话人编号|片段编号)\s*(?:标注|标记|记录|表示|区分)"
        + @"|" + SpeakerList + @"\s*(?:仅|由系统|仅由系统|系统|暂|可能)*(?:推测|识别|标注)为[\p{L}·]{2,12}"
        + @"|(?:原始)?转写(?:中)?(?:只|仅)(?:提供|显示|记录|给出)(?:(?:发言人|说话人)编号|声纹候选|建议身份)(?:和(?:声纹候选|建议身份))?"
        + @"|已人工确认发言人[：:][\p{L}·、，,\s]{2,120})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FormattingClause();

    [GeneratedRegex(@"^(?:风险|问题|待确认事项|待确认|待核对事项|待核对|待办|说明|当前|本场|后续|注意|因此|所以|目前)$")]
    private static partial Regex NoticeHeading();

    [GeneratedRegex(@"^(?:备注|风险|问题|待确认事项|待确认|待核对事项|待核对|注意事项|待办|说明|待落实|未决|后续行动)\s*[：:·]\s*")]
    private static partial Regex NoticePrefix();

    [GeneratedRegex(@"^(?:(?:片段\s*[0-9]+\s*)?(?:(?:未识别|未命名|未具名|匿名|未知)(?:的)?)?(?:原句)?(?:发言人|说话人|讲话者)(?:\s*(?:编号\s*)?S?[0-9]+)?|未知身份)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BareSpeakerMetadata();

    [GeneratedRegex(@"^(?:" + Speaker + @"|原句发言人|(?:未识别|未命名|未具名|匿名|未知)(?:的)?(?:发言人|说话人|讲话者)?|无法确认(?:发言人|说话人)?|未确认|待确认|未知身份|不明)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnonymousRole();

    [GeneratedRegex(@"^[^（）()]{1,40}[（(][^（）()]*?(?:身份|姓名)" + Status + @"[）)]$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IdentityRole();

    [GeneratedRegex(@"^" + AnnotatedPerson + @"\s*[（(][^（）()]*?(?:身份|姓名)" + Status + @"[）)]$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnnotatedSpeakerOnly();

    [GeneratedRegex(@"^(?<space>\s*)(?:由\s*)?" + AnnotatedPerson + @"\s*[（(](?:[\p{L}·]{2,12}\s*[，,]\s*)?(?:姓名|身份)" + Status
        + @"[）)]\s*(?<verb>" + SpeakingVerb + @")", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnverifiedNamedActor();

    [GeneratedRegex(@"^(?:(?:(?:任务|事项|具体|实际)\s*)*(?:执行人|负责人|责任人|承诺人|责任归属)\s*" + Status
        + @"|(?:(?:后续|会后|待|需(?:要)?|请|建议)\s*)*(?:确认|核对|核实|明确)\s*(?:谁(?:来)?负责|执行人|负责人|责任人|承诺人|责任归属))$",
        RegexOptions.CultureInvariant)]
    private static partial Regex OwnerOnly();

    [GeneratedRegex(@"(?<literal>“[^”]*”|「[^」]*」|『[^』]*』|""[^""\r\n]*"")|(?<boundary>^|[，,。！？；!?;]\s*)(?:由\s*)?"
        + @"(?:(?<role>(?:发言人|说话人|讲话者))\s*(?<code>S[0-9]{2,})|(?<code>S[0-9]{2,})|(?:片段\s*[0-9]+\s*说话人\s*[0-9]+)|(?:未识别|未命名|未具名|未知)(?:的)?(?:发言人|说话人)|原句发言人)"
        + @"\s*(?<verb>" + SpeakingVerb + @")",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnonymousActor();
}
