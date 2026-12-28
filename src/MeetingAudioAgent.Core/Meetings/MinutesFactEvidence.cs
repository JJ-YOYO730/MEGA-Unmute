using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MeetingAudioAgent.Core.Meetings;

internal sealed class TaskClassificationException(string taskId, string reason)
    : FormatException($"任务 {taskId} 的{reason}");

internal sealed partial class MinutesFactEvidence(MeetingTranscript source, MeetingPersonNames? names = null)
{
    private readonly Dictionary<string, MeetingLine> originals = source.Lines.ToDictionary(line => line.Id, StringComparer.Ordinal);
    private readonly MinutesSpeakerLabels speakers = new(source.Lines, confirmedOnly: true);

    internal bool NormalizeTask(JsonObject task)
    {
        var proofs = Proofs(task);
        foreach (var role in new[] { "owner", "requested_from", "recipient", "condition" })
            task[role] = Optional(task, role)?.Trim() is { Length: > 0 } value ? value : null;

        var repairedDirection = NormalizeClassification(task, proofs);
        if (Optional(task, "assignment") == "assigned")
        {
            var owner = Optional(task, "owner");
            var commitments = proofs.Where(IsDirectCommitment)
                .DistinctBy(proof => proof.Line.SpeakerIdentity ?? proof.Line.Id).ToArray();
            var matched = owner is null ? [] : commitments.Where(proof => MatchesActor(proof.Line, owner)).ToArray();
            var speaker = matched.Length == 1 ? matched[0].Line : commitments.Length == 1 ? commitments[0].Line : null;
            var namedOwner = owner is null ? null : ResolveActorName(owner);
            var witnessedName = namedOwner is not null && (proofs.Any(proof => SupportsOwner(proof.Line.Text, namedOwner))
                || names?.ResolveRole(namedOwner, proofs.Select(proof => proof.Line.Text), NameRole.Owner) is not null);
            // A sentence can contain both "I'll do X" and "Zhou owns Y". Never override
            // a separately evidenced assignment with the only first-person speaker.
            if (witnessedName && matched.Length == 0) speaker = null;
            if (!witnessedName && matched.Length == 0 && speaker is not null
                && proofs.Any(proof => SeparateAssignment().IsMatch(proof.Line.Text)))
                throw new TaskClassificationException(ApprovedMinutesTemplate.S(task, "id"),
                    "执行人（owner）不明确，原话中同时有个人承诺和其他分工。");
            if (repairedDirection && !witnessedName && (speaker is null
                || owner is not null && !MinutesIdentityText.IsUnknownRole(owner) && matched.Length == 0))
                throw new TaskClassificationException(ApprovedMinutesTemplate.S(task, "id"),
                    "归属（direction）与执行人（owner）缺少一致的承接证据。");
            task["owner"] = (speaker is null ? null : Attribution(speaker)) ?? (witnessedName ? namedOwner : null);
            if (task["owner"] is null && commitments.Length == 0)
            {
                task["assignment"] = "requested";
                task["direction"] = "unassigned";
            }

            if (task["condition"] is null && speaker is not null)
            {
                var conditions = proofs.Where(proof => proof.Line.Id == speaker.Id)
                    .Select(proof => IfCommitment().Match(proof.Line.Text))
                    .Where(match => match.Success).Select(match => match.Groups["condition"].Value.Trim())
                    .Distinct(StringComparer.Ordinal).ToArray();
                if (conditions.Length == 1) task["condition"] = conditions[0];
            }
        }
        NormalizeDue(ApprovedMinutesTemplate.O(task, "due"), proofs);
        return ApplyExplicitRevision(task, proofs);
    }

    private static bool NormalizeClassification(JsonObject task, (MeetingLine Line, string Quote)[] proofs)
    {
        static string? Code(JsonNode? value) => value is JsonValue node && node.TryGetValue<string>(out var text)
            ? text.Trim().ToLowerInvariant() : null;
        var id = ApprovedMinutesTemplate.S(task, "id");
        var assignment = Code(task["assignment"]);
        var direction = Code(task["direction"]);
        var owner = Optional(task, "owner");
        var hasOwner = owner is not null && !MinutesIdentityText.IsUnknownRole(owner);
        // Some responses put the direction in both fields. Never erase an owner or
        // a spoken commitment to make an unassigned request fit the schema.
        bool PlainRequest() => proofs is [var proof] && !IsDirectCommitment(proof)
            && RequestOnly().IsMatch(proof.Line.Text.Trim());
        if (assignment == "unassigned" && direction == "unassigned" && !hasOwner && PlainRequest())
            assignment = "requested";
        if (assignment is not ("assigned" or "requested"))
            throw new TaskClassificationException(id, "承接状态（assignment）无效，应为 assigned 或 requested。");

        // Strip personal routing, not the promise. Owner attribution still requires source evidence.
        var repairedDirection = assignment == "assigned" && direction is "mine" or "waiting" or "unassigned";
        if (task["direction"] is null || repairedDirection ||
            assignment == "requested" && direction == "waiting" && !hasOwner && PlainRequest())
            direction = assignment == "requested" ? "unassigned" : "team";
        if (direction is not ("team" or "unassigned"))
            throw new TaskClassificationException(id, "归属（direction）无效，应为 team 或 unassigned。");
        if (assignment == "requested")
        {
            if (hasOwner)
                throw new TaskClassificationException(id, "承接状态（assignment）为无人承接，却填写了执行人（owner）。");
            if (direction != "unassigned")
                throw new TaskClassificationException(id, "归属（direction）与无人承接的请求冲突，应为 unassigned。");
            task["owner"] = null;
        }
        task["assignment"] = assignment;
        task["direction"] = direction;
        return repairedDirection;
    }

    [GeneratedRegex(@"^(?:请(?!问|求)|麻烦|劳烦)(?!.*(?:负责|安排|承诺|答应|同意|确定|承接|决定|分工|交给|改由|承担))[^，,。！？!?；;\r\n]+[。！？!?]?$", RegexOptions.CultureInvariant)]
    private static partial Regex RequestOnly();

    [GeneratedRegex(@"(?:^|[，,。！？!?；;\r\n])\s*(?:由|安排|指定|委托)?[^我，,。！？!?；;\r\n]{1,16}(?:负责(?!人)|承担|牵头|承接|主办)", RegexOptions.CultureInvariant)]
    private static partial Regex SeparateAssignment();

    internal MeetingActionEvidence BuildTask(JsonObject task)
    {
        var due = ApprovedMinutesTemplate.O(task, "due");
        var proofs = Proofs(task);
        var owner = Optional(task, "owner");
        var recipient = Optional(task, "recipient");
        var witnessed = names?.ResolveRole(owner, proofs.Select(proof => proof.Line.Text), NameRole.Owner);
        return new MeetingActionEvidence(
            ApprovedMinutesTemplate.S(task, "action"), owner, Optional(task, "requested_from"), recipient,
            Optional(task, "condition"), Optional(due, "raw"), Optional(due, "value"), ApprovedMinutesTemplate.S(due, "strength"),
            ApprovedMinutesTemplate.S(task, "assignment"), proofs.Select(proof => proof.Line.Id).Distinct(StringComparer.Ordinal).ToArray())
        {
            OwnerIdentity = ConfirmedIdentity(owner, proofs, isOwner: true),
            RecipientIdentity = ConfirmedIdentity(recipient, proofs, isOwner: false),
            OwnerSourceSpelling = witnessed is not null && witnessed.Spoken != owner ? witnessed.Spoken : null
        };
    }

    internal bool PreserveScopedStatement(JsonObject item, Dictionary<string, string> available)
    {
        if (Optional(item, "kind") != "decision") return false;
        var proofs = Proofs(item);
        if (proofs.Any(proof => DecisionCue().IsMatch(proof.Quote))) return false;
        var scoped = proofs.FirstOrDefault(proof => VagueScope().IsMatch(proof.Quote)
            && ScopeExclusion().IsMatch(proof.Quote));
        if (scoped.Line is null) return false;

        var position = source.Lines.TakeWhile(line => line.Id != scoped.Line.Id).Count();
        var context = source.Lines.Skip(Math.Max(0, position - 5)).Take(Math.Min(Math.Max(position, 0), 5)).Reverse()
            .FirstOrDefault(line => line.ChunkIndex == scoped.Line.ChunkIndex
                && line.SpeakerIdentity is not null && line.SpeakerIdentity == scoped.Line.SpeakerIdentity
                && available.TryGetValue(line.Id, out var text) && text.Length <= 120 && ScopeContext().IsMatch(text));
        var qualifier = context is null ? "" : $"讨论对象原话：“{available[context.Id].Trim()}” ";
        item["kind"] = "report";
        item["text"] = qualifier + $"{Attribution(scoped.Line) ?? ""}就这个场景说明：“{scoped.Quote.Trim()}”";
        if (context is not null && proofs.All(proof => proof.Line.Id != context.Id))
            ApprovedMinutesTemplate.A(item, "evidence").Add(new JsonObject { ["ref"] = context.Id, ["quote"] = available[context.Id] });
        return true;
    }

    internal void AttributeDiscussion(JsonObject item)
    {
        var kind = Optional(item, "kind");
        var verb = kind switch
        {
            "proposal" => "建议", "report" => "说明", "objection" => "提出异议", "commitment" => "承诺", "risk" => "提醒", _ => null
        };
        if (verb is null) return;
        var proofs = Proofs(item);
        var lines = (kind == "commitment" ? proofs.Where(IsDirectCommitment) : proofs)
            .Select(proof => proof.Line).DistinctBy(line => line.SpeakerIdentity ?? line.Id).ToArray();
        if (lines is not [var line]) return;
        var text = Optional(item, "text")!.Trim();
        if (text.Length == 0) return;
        var label = Attribution(line);
        var actor = LeadingActor().Match(text);
        if (actor.Success)
        {
            var lead = actor.Groups["actor"];
            var mentioned = lead.Value.Trim();
            if (MatchesActor(line, mentioned))
            {
                var clause = text[(lead.Index + lead.Length)..].TrimStart();
                if (label is null && actor.Groups["verb"].Value is "表示" or "说明" or "指出" or "报告" or "反馈")
                    clause = text[(actor.Index + actor.Length)..].TrimStart(' ', '\t', '，', ',', '：', ':');
                item["text"] = label + clause;
            }
            else
            {
                var quoted = proofs.First(proof => proof.Line.Id == line.Id).Quote.Trim();
                item["text"] = label is null ? quoted : $"{label}表示：“{quoted}”";
            }
        }
        else if (label is not null)
            item["text"] = text.StartsWith(verb, StringComparison.Ordinal) ? label + text : label + verb + "，" + text;
    }

    internal bool IsRaisedOpenIssue(JsonObject item) => Proofs(item).Any(proof =>
        OpenIssue().IsMatch(proof.Line.Text) || OwnerQuestion().IsMatch(proof.Line.Text));

    internal bool HasExplicitOwnerQuestion(JsonObject item) => Proofs(item).Any(proof => OwnerQuestion().IsMatch(proof.Line.Text));

    private string? ConfirmedIdentity(string? label, (MeetingLine Line, string Quote)[] proofs, bool isOwner)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        if (isOwner)
        {
            var direct = proofs.Where(proof => MatchesActor(proof.Line, label) && IsDirectCommitment(proof))
                .Select(proof => proof.Line).DistinctBy(line => line.SpeakerIdentity ?? line.Id).ToArray();
            if (direct.Length == 1) return ConfirmedPerson(direct[0]);
        }
        var name = ResolveActorName(label);
        if (name is null || !proofs.Any(proof => isOwner ? SupportsOwner(proof.Line.Text, name) : SupportsRecipient(proof.Line.Text, name))) return null;
        var matches = source.Lines.Where(line => line.Speaker == name && line.SpeakerIdentity is not null).ToArray();
        if (matches.Select(line => line.SpeakerIdentity).Distinct(StringComparer.Ordinal).Count() != 1) return null;
        return matches.Select(ConfirmedPerson).FirstOrDefault(identity => identity is not null);
    }

    private static string? ConfirmedPerson(MeetingLine line) =>
        line.Identity == "Manual" && line.SpeakerIdentity is { } identity && identity.StartsWith("person:", StringComparison.Ordinal)
            && Guid.TryParse(identity.AsSpan("person:".Length), out _) ? identity : null;

    private string? Attribution(MeetingLine line)
    {
        if (!MinutesSpeakerLabels.IsConfirmed(line) || string.IsNullOrWhiteSpace(line.Speaker) || MinutesIdentityText.IsUnknownRole(line.Speaker))
            return null;
        var label = speakers.Display(line);
        return MinutesIdentityText.IsUnknownRole(label) ? line.Speaker : label;
    }

    private bool MatchesActor(MeetingLine line, string label)
    {
        var code = CodeLabel().Match(label);
        if (code.Success)
            return string.Equals(speakers.Code(line), code.Value, StringComparison.OrdinalIgnoreCase);
        var name = ActorName(label);
        return name.Length > 0 && (speakers.Matches(line, name)
            || name == line.Id + " 发言人");
    }

    internal static string ActorName(string label)
    {
        var annotation = label.IndexOfAny(['(', '（']);
        return (annotation < 0 ? label : label[..annotation]).Trim();
    }

    private string? ResolveActorName(string label)
    {
        var code = CodeLabel().Match(label);
        var name = code.Success ? source.Lines.FirstOrDefault(line => MinutesSpeakerLabels.IsConfirmed(line)
            && speakers.Code(line) == code.Value.ToUpperInvariant())?.Speaker : ActorName(label);
        return name is { Length: > 0 and <= 80 } && name is not ("我" or "你" or "他" or "她" or "对方" or "相关方")
            && !MinutesIdentityText.IsUnknownRole(name) ? name : null;
    }

    internal static bool SupportsOwner(string line, string name)
    {
        if (!line.Contains(name, StringComparison.Ordinal)) return false;
        var quotedName = Regex.Escape(name);
        var verb = MeetingPersonNames.TaskVerb;
        var assignment = $@"(?:明确|确定|安排|委托|决定|指定|分配|调整为|改成|改由)[^，。！？；]{{0,8}}(?:由|给)?\s*{quotedName}|(?:^|[，。！？；、\s])(?:就)?由\s*{quotedName}|{quotedName}\s*(?:同意|答应|确认)?(?:来)?(?:负责(?!人)|承担|执行|对接|主办|牵头|承接)|{quotedName}\s*(?:[，,]\s*)?{MeetingPersonNames.Time}\s*(?:将|会|先|再)?\s*(?:{verb}|把[^，,。！？；;]{{1,28}}?{verb})";
        return Regex.Matches(line, assignment, RegexOptions.CultureInvariant).Any(match =>
        {
            var nameStart = match.Index + match.Value.IndexOf(name, StringComparison.Ordinal);
            var context = line[Math.Max(0, match.Index - 10)..nameStart];
            if (UnassignedCue().IsMatch(context)) return false;
            var rest = line.AsSpan(match.Index + match.Length);
            var boundary = rest.IndexOfAny("，,。！？?；;\r\n");
            return boundary < 0 || rest[boundary] is not ('？' or '?');
        });
    }

    internal static bool SupportsRecipient(string line, string name) => line.Contains(name, StringComparison.Ordinal)
        && Regex.IsMatch(line, $@"(?:给|至|发往|转交给?|提交给?|交付给?|抄送给?|收件人[：:]?|接收方[：:]?)\s*{Regex.Escape(name)}", RegexOptions.CultureInvariant);

    [GeneratedRegex(@"暂未|没有|还未|还没|不由|不要|不用|不应|不能|并非|不是|不确定|是否|考虑|建议|希望|请", RegexOptions.CultureInvariant)]
    private static partial Regex UnassignedCue();

    private static bool IsDirectCommitment((MeetingLine Line, string Quote) proof)
    {
        var start = proof.Line.Text.IndexOf(proof.Quote, StringComparison.Ordinal);
        if (start < 0) return false;
        foreach (Match hit in Commitment().Matches(proof.Quote))
        {
            // A retrospective explanation does not accept another speaker's request.
            // Check the full clause even for a shortened quote. Keep looking for a later
            // promise in this same turn, e.g. “我跟你解释过了，我来复核”。
            var offset = start + hit.Index;
            if (hit.Value is "我跟" or "我和" && CompletedExplanation().IsMatch(proof.Line.Text.AsSpan(offset)))
                continue;
            var lead = proof.Line.Text[..offset];
            if (lead.LastIndexOf('“') > lead.LastIndexOf('”') || lead.LastIndexOf('「') > lead.LastIndexOf('」')
                || lead.LastIndexOf('‘') > lead.LastIndexOf('’')
                || lead.Count(character => character == '"') % 2 != 0) continue;
            var boundary = lead.LastIndexOfAny(['。', '！', '？', '；', ';']);
            if (!ReportedCommitment().IsMatch(lead[(boundary + 1)..])) return true;
        }
        return false;
    }

    internal static bool SupportsOwnerEvidence(MeetingActionEvidence action, MeetingLine original, MeetingLine current,
        MeetingTranscript originalTranscript, MinutesSpeakerLabels labels)
    {
        if (action.Assignment != "assigned" || string.IsNullOrWhiteSpace(action.Owner)) return false;
        var name = ActorName(action.Owner);
        var code = CodeLabel().Match(action.Owner);
        var sameSpeaker = action.OwnerIdentity is { } ownerIdentity
            ? current.SpeakerIdentity == ownerIdentity
            : code.Success
                ? string.Equals(labels.Code(original), code.Value, StringComparison.OrdinalIgnoreCase)
                : current.SpeakerIdentity is not null && current.Speaker == name
                    && !originalTranscript.Lines.Any(line => line.Speaker == name
                        && line.SpeakerIdentity != original.SpeakerIdentity);
        return sameSpeaker && IsDirectCommitment((current, current.Text))
            || !code.Success && name.Length > 0 && !MinutesIdentityText.IsUnknownRole(name)
                && (SupportsOwner(current.Text, name) || action.OwnerSourceSpelling is { Length: > 0 } spoken && SupportsOwner(current.Text, spoken));
    }

    [GeneratedRegex("""(?:他说|她说|[你您]说|对方说|有人说|说(?:过|到)?[：:]|告诉我|转述|[说讲](?:的|了)?[，,]?\s*[“「"]|(?:假设|比如|譬如|没有说|没说|并非|不用)\s*$)""", RegexOptions.CultureInvariant)]
    private static partial Regex ReportedCommitment();

    private (MeetingLine Line, string Quote)[] Proofs(JsonObject item) =>
        ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(item, "evidence"))
            .Select(value => (originals[ApprovedMinutesTemplate.S(value, "ref")], ApprovedMinutesTemplate.S(value, "quote"))).ToArray();

    [GeneratedRegex(@"[？?]|待(?:定|确认|核对|明确|评估|核实|讨论|补充|验证|落实|复核|研究)|未(?:决|定|明确|确认|收敛|解决|达成一致|对齐)|悬而未决|有待|不确定|不知道|没(?:有)?(?:定|达成一致|决定|确认|解决|结论)|需要.{0,12}(?:确认|核对|评估|核实|讨论|明确|验证|复核)|回头.{0,8}(?:再|看看)|还得.{0,8}(?:查|确认|看|讨论)|\b(?:TBD|unresolved|open issue|follow up|undecided)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OpenIssue();

    [GeneratedRegex(@"(?:谁(?:来|去|负责|牵头|跟进|执行|主办)|(?:由|给)谁|(?:还|暂时)?(?:无人|没人)(?:负责|牵头|承接|跟进)|(?:责任人|负责人|执行人|牵头人|分工)[^，,。！？；;]{0,8}(?:待定|待明确|待确认|未定|未明确|还没定)|(?:待|还要|需要|请)(?:再)?(?:明确|确定|确认)(?:责任人|负责人|执行人|牵头人|谁负责))", RegexOptions.CultureInvariant)]
    private static partial Regex OwnerQuestion();

    [GeneratedRegex(@"^(?<actor>(?:发言人\s*|说话人\s*)?[Ss][0-9]{2,4}|[\p{L}·]{2,12}?(?:[（(][Ss][0-9]{2,4}[）)])?)\s*(?<verb>表示|指出|确认|同意|建议|提议|提出|反对|不同意|回应|承诺|答应|提醒|说明|报告|认为|质疑|要求|强调|反馈)", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingActor();

    private void NormalizeDue(JsonObject due, (MeetingLine Line, string Quote)[] proofs)
    {
        var raw = Optional(due, "raw")?.Trim() ?? "";
        var supporting = raw.Length == 0 ? [] : proofs.Select(proof => proof.Line)
            .Where(line => line.Text.Contains(raw, StringComparison.Ordinal)).ToArray();
        if (supporting.Length == 0)
        {
            due["raw"] = null;
            due["value"] = null;
            due["strength"] = "unspecified";
            return;
        }
        var original = supporting[0].Text;
        var position = original.IndexOf(raw, StringComparison.Ordinal);
        var prefix = TargetPrefix().Match(original[..position]);
        if (prefix.Success) raw = original[prefix.Index..(position + raw.Length)];
        due["raw"] = raw;
        if (prefix.Success || TargetStart().IsMatch(raw)) due["strength"] = "target";

        due["value"] = AbsoluteDate(raw) ?? RelativeDate(raw, supporting);
    }

    private static string? AbsoluteDate(string raw)
    {
        if (raw.Contains('或') || raw.Contains('到') || raw.Contains('至')) return null;
        var timestamp = AbsoluteTimestamp().Match(raw);
        if (timestamp.Success && DateTimeOffset.TryParse(timestamp.Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return time.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
        var date = CalendarDate().Match(raw);
        return date.Success && DateOnly.TryParseExact(date.Value, ["yyyy-M-d", "yyyy年M月d日"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? FormatDate(day) : null;
    }

    private string? RelativeDate(string raw, IReadOnlyList<MeetingLine> supporting)
    {
        if (source.StartUtc is not { } start || raw.Contains('或') || raw.Contains('到') || raw.Contains('至')) return null;
        var match = RelativeDay().Match(raw);
        if (!match.Success) return null;
        var startDay = MeetingTime.GetDay(start, source.TimeZoneId);
        var end = source.EndUtc ?? MeetingTime.AtOffset(start, source.DurationMs, source.TimeZoneId);
        var sameDay = end is not null && MeetingTime.GetDay(end, source.TimeZoneId) == startDay;
        var days = supporting.Select(line => line.ReliableTiming
            ? MeetingTime.GetDay(MeetingTime.AtOffset(start, line.StartMs, source.TimeZoneId), source.TimeZoneId)
            : sameDay ? startDay : null).Distinct().ToArray();
        if (days.Length != 1 || days[0] is not { } day) return null;

        var offset = match.Value switch
        {
            "今天" or "当天" => 0, "明天" or "次日" => 1, "后天" => 2,
            _ => (match.Value.StartsWith('下') ? 7 : 0) - ((int)day.DayOfWeek + 6) % 7
                + "一二三四五六日天".IndexOf(match.Value[^1]) % 7
        };
        if (day.DayNumber + offset is < 0 || day.DayNumber + offset > DateOnly.MaxValue.DayNumber) return null;
        var due = day.AddDays(offset);
        var clock = LocalClock().Match(raw, match.Index + match.Length);
        if (!clock.Success) return FormatDate(due);
        if (!TimeOnly.TryParseExact(clock.Value.Replace('：', ':'), "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return FormatDate(due);
        var local = due.ToDateTime(time);
        var zone = MeetingTime.GetTimeZone(source.TimeZoneId);
        return zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local) ? null
            : new DateTimeOffset(local, zone.GetUtcOffset(local)).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
    }

    private static string FormatDate(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string? Optional(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue<string>(out var result) ? result : null;

    [GeneratedRegex(@"(?<![A-Za-z0-9_])S[0-9]{2,}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeLabel();
    [GeneratedRegex(@"(?:我(?:会|来|先|就|负责|去|再|直接|把|发|跟|和|拉|问|确认|接|补|答应|保证|提交|整理|核实|复测|提供)|由我)", RegexOptions.CultureInvariant)]
    private static partial Regex Commitment();

    [GeneratedRegex(@"^我[跟和]\s*(?:你|您|他|她)们?\s*(?:已经|之前|刚才|刚刚|早就|都|也)?\s*(?:讲|说|解释|说明)(?:清楚|明白|完)?(?:过了?|了)[啊呀嘛哈呢吧啦哦]?\s*(?:[，,。！？!?；;：:…\r\n]|$)", RegexOptions.CultureInvariant)]
    private static partial Regex CompletedExplanation();
    [GeneratedRegex(@"(?:如果|若|一旦)(?<condition>[^，,。！？；;]{2,80})[，,]\s*我(?:会|先|就|来|负责|去)", RegexOptions.CultureInvariant)]
    private static partial Regex IfCommitment();
    [GeneratedRegex(@"(?:针对|就|仅限|只限)(?:这|该|此)(?:个|一项|一类)?(?:功能|场景|开关|弹窗|情况)", RegexOptions.CultureInvariant)]
    private static partial Regex VagueScope();
    [GeneratedRegex(@"不(?:再|需要)?(?:做|纳入|覆盖|涉及).{0,4}(?:功能安全|安全范围)|按正常功能", RegexOptions.CultureInvariant)]
    private static partial Regex ScopeExclusion();
    [GeneratedRegex(@"(?:^|[，,。])\s*(?:就)?(?:针对|仅限|只说|只做)\s*[^这该此，,。！？]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex ScopeContext();
    [GeneratedRegex(@"(?:^|[，,。！？])\s*(?:嗯[，,]?)?(?:(?:行|对|同意)(?=$|[。！!，,]|按|采用|执行)|就按|就用|(?:明确|会议)?决定|定下来|确认采用)", RegexOptions.CultureInvariant)]
    private static partial Regex DecisionCue();
    private const string TargetQualifier = @"(?:尽量|争取|预计|力争|尽可能|目标|计划|希望)";
    [GeneratedRegex(TargetQualifier + @"(?:在)?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex TargetPrefix();
    [GeneratedRegex("^" + TargetQualifier, RegexOptions.CultureInvariant)]
    private static partial Regex TargetStart();
    [GeneratedRegex(@"(?<![0-9])20[0-9]{2}(?:-[0-9]{1,2}-[0-9]{1,2}|年[0-9]{1,2}月[0-9]{1,2}日)(?![0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex CalendarDate();
    [GeneratedRegex(@"(?<![0-9])20[0-9]{2}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}(?::[0-9]{2})?(?:Z|[+-][0-9]{2}:[0-9]{2})(?![0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex AbsoluteTimestamp();
    [GeneratedRegex(@"(?:今天|当天|明天|次日|后天|[本这下](?:周|星期)[一二三四五六日天])", RegexOptions.CultureInvariant)]
    private static partial Regex RelativeDay();
    [GeneratedRegex(@"\G\s*(?<clock>[0-9]{1,2}[:：][0-9]{2})(?![0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex LocalClock();
}
