using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MeetingAudioAgent.Core.Meetings;

internal sealed partial class MinutesFactEvidence
{
    // Evidence may be returned in arbitrary order. Use the actual source order and the entire
    // original utterance, since a short quotation can omit a negation immediately before it.
    private IEnumerable<MeetingLine> NewestSources((MeetingLine Line, string Quote)[] proofs)
    {
        if (proofs.Length == 1) { yield return proofs[0].Line; yield break; }
        var selected = proofs.Select(proof => proof.Line.Id).ToHashSet(StringComparer.Ordinal);
        for (var i = source.Lines.Count - 1; i >= 0 && selected.Count > 0; i--)
            if (selected.Remove(source.Lines[i].Id)) yield return source.Lines[i];
    }

    internal bool RestoreDiscussionStatus(JsonObject item)
    {
        var kind = Optional(item, "kind");
        if (kind is not ("open" or "decision")) return false;
        var proofs = Proofs(item);
        var last = NewestSources(proofs).First();
        var text = last.Text.Trim();
        var original = MinutesIdentityText.Clean(text);
        if (string.IsNullOrWhiteSpace(original)) return false;
        if (kind == "open")
        {
            if (!ResolvedIssue().IsMatch(text)) return false;
            item["kind"] = "report";
        }
        else
        {
            var veto = NotSettled().Matches(text).LastOrDefault();
            if (veto is null && !OnlySuggested().IsMatch(text)) return false;
            // "We hadn't decided, but now we agree..." is not a rejection.
            var question = text.EndsWith('？') || text.EndsWith('?');
            if (!question && Approval().Matches(text).Any(hit => hit.Index >= (veto?.Index ?? 0))
                || veto is null && proofs.Any(proof => proof.Line != last && Approval().IsMatch(proof.Line.Text))) return false;
            item["kind"] = veto is null ? "proposal" : IsRaisedOpenIssue(item) ? "open" : "report";
        }
        item["text"] = original;
        foreach (var evidence in ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(item, "evidence")))
            if (Optional(evidence, "ref") == last.Id) evidence["quote"] = last.Text;
        return true;
    }

    internal string? ClosedTaskStatement(JsonObject task)
    {
        // A model may cite two tasks in one evidence list. An explicit status for a
        // different deliverable cannot close this task or serve as its evidence.
        var evidence = ApprovedMinutesTemplate.A(task, "evidence");
        var action = Optional(task, "action") ?? "";
        foreach (var proof in ApprovedMinutesTemplate.Objects(evidence).ToArray())
        {
            var line = originals[ApprovedMinutesTemplate.S(proof, "ref")].Text.Trim();
            if (ClosureSubject(line) is { } subject && !NamesTask(subject, action)) evidence.Remove(proof);
        }
        if (evidence.Count == 0) throw new FormatException("任务仅引用了另一项任务的状态，请核对原句。");
        var last = NewestSources(Proofs(task)).First().Text.Trim();
        return IsTaskClosure(last) ? last : null;
    }

    internal static string? ClosureSubject(string line)
    {
        if (ClosedStatement().IsMatch(line) || !UnconditionalUpdate(line)) return null;
        var named = NamedTaskClosure().Match(line);
        return named.Success ? named.Groups["subject"].Value.Trim().TrimEnd('的') : null;
    }

    internal static bool NamesTask(string subject, string action)
    {
        var name = action.Trim().TrimEnd('。', '！', '.', '!');
        return subject.Length >= 2 && name.Length >= 2 &&
            (name.Contains(subject, StringComparison.OrdinalIgnoreCase)
                || subject.Contains(name, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsTaskClosure(string line) => ClosedStatement().IsMatch(line)
        || UnconditionalUpdate(line) && NamedTaskClosure().IsMatch(line);

    internal static bool IsTaskRevision(string line) => IsTaskClosure(line)
        || UnconditionalUpdate(line) && (Reassigned().IsMatch(line) || Rescheduled().IsMatch(line));

    internal static (string? Owner, string? Due) ExplicitTaskChange(string line)
    {
        if (!UnconditionalUpdate(line)) return default;
        var owner = Reassigned().Match(line);
        var due = Rescheduled().Match(line);
        return (owner.Success && !owner.NextMatch().Success ? owner.Groups["owner"].Value : null,
            due.Success && !due.NextMatch().Success ? due.Groups["date"].Value : null);
    }

    private static bool UnconditionalUpdate(string line) => !ConditionalUpdate().IsMatch(line);

    private bool ApplyExplicitRevision(JsonObject task, (MeetingLine Line, string Quote)[] proofs)
    {
        var ownerSeen = false;
        var dueSeen = false;
        var changed = false;
        foreach (var line in NewestSources(proofs))
        {
            var text = line.Text.Trim();
            if (!UnconditionalUpdate(text)) continue;
            // Only a direct, unambiguous re-assignment can override an earlier commitment.
            if (!ownerSeen && Reassigned().Match(text) is { Success: true } change)
            {
                ownerSeen = true;
                var owner = change.Groups["owner"].Value;
                if (!change.NextMatch().Success && !MinutesIdentityText.IsUnknownRole(owner)
                    && owner is not ("我们" or "你们" or "他们" or "其他人" or "自己") && ResolveActorName(owner) is not null
                    && SupportsOwner(text, owner))
                {
                    var name = names?.ResolveRole(owner, [text], NameRole.Owner)?.Person.Name ?? owner;
                    changed |= Optional(task, "owner") != name;
                    task["assignment"] = "assigned";
                    task["direction"] = "team";
                    task["owner"] = name;
                }
            }
            if (!dueSeen && Rescheduled().Match(text) is { Success: true } revised)
            {
                dueSeen = true;
                var due = ApprovedMinutesTemplate.O(task, "due");
                var replacement = revised.Groups["date"].Value;
                if (!revised.NextMatch().Success && Optional(due, "raw") != replacement)
                {
                    changed = true;
                    due["raw"] = replacement;
                    // A changed target does not inherit the earlier deadline's certainty or day.
                    due["strength"] = "unspecified";
                    NormalizeDue(due, [(line, text)]);
                }
            }
            if (ownerSeen && dueSeen) break;
        }
        return changed;
    }

    [GeneratedRegex(@"(?:还没(?:有)?|并没(?:有)?|尚未|并未|没有|没能|无法|暂不|不作|未)(?:做出|作出)?(?:决定|批准|拍板|同意|确认采用|达成一致|定下来|定案)|(?:决定|结论)(?:现在|已经|已)?(?:撤回|撤销|作废)|只是(?:个|一个)?(?:建议|提议|想法)|尚待(?:批准|确认|决策)|(?:还|仍)?要等.{0,12}(?:拍板|批准|决定)|(?:仍然|还|尚)?待(?:定|确认|批准)[。！!，,；;]?$", RegexOptions.CultureInvariant)]
    private static partial Regex NotSettled();

    [GeneratedRegex(@"^(?:我(?:们)?|个人|目前|大家|客户)?(?:先|暂时)?(?:建议|提议|倾向|考虑|能否|是否)|[？?]$", RegexOptions.CultureInvariant)]
    private static partial Regex OnlySuggested();

    [GeneratedRegex(@"^(?:该问题|这个问题|这项问题|这项|此事|这件事|这个|疑问)?(?:已经|刚刚|现在已|已|当场)(?:解决|确认|澄清|明确|关闭|定下来)(?:了)?[。！!.]?$", RegexOptions.CultureInvariant)]
    private static partial Regex ResolvedIssue();

    [GeneratedRegex(@"(?:^|[，,。；;])\s*(?:大家|我们|会议|双方|最终)?(?:一致)?(?:决定|拍板|同意|确认采用|定下来|就按|就用)", RegexOptions.CultureInvariant)]
    private static partial Regex Approval();

    [GeneratedRegex(@"^(?:(?:这项|这个|该|本项|刚才的|原先的|上述)?(?:任务|安排|待办|行动项|工作))(?:已经|已|刚刚|当场|现在|正式|就地)?(?:撤销|取消|作废|完成|办完|撤回)(?:了|掉)?[。！!.]?$|^(?:已经|已|刚刚|当场)(?:完成|办完|提交|发出|发送)(?:了)?[。！!.]?$|^(?:这项|这个|现在)?(?:不用再|无需再|不需要再)(?:提交|发送|跟进|处理|做|执行)(?:了)?[。！!.]?$", RegexOptions.CultureInvariant)]
    private static partial Regex ClosedStatement();

    [GeneratedRegex(@"^(?<subject>.{2,48})(?:任务|待办|行动项)(?:已经|已|正式)(?:撤销|取消|作废|完成|办完|撤回)(?:了|掉)?[。！!.]?$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex NamedTaskClosure();

    [GeneratedRegex(@"[？?]|暂未|还没|没有|不再|不能|不同意|不确定|不建议|否决|考虑|建议|希望|可能|计划|如果|假设|是否|能否|待确认|再商量|他说|她说|比如|例如|[“”「」]|或者|还是", RegexOptions.CultureInvariant)]
    private static partial Regex ConditionalUpdate();

    [GeneratedRegex(@"(?:^|[，,。；;])\s*(?:最终|现在|确认|决定|这项任务)?(?:改由|改成由|调整为由|变更为由)\s*(?<owner>[\p{L}·]{2,8}?)\s*(?:负责(?!人)|牵头|承担|执行|承接)", RegexOptions.CultureInvariant)]
    private static partial Regex Reassigned();

    [GeneratedRegex(@"(?:^|[，,。；;])\s*(?:时间|交期|截止时间|交付时间|提交时间|期限|日期|安排)?(?:改到|延期到|改为|推迟到|延至|调整到|调整为)\s*(?<date>(?:尽量|争取|预计|力争)?(?:[本这下]?(?:周|星期)[一二三四五六日天]|明天|后天|今天|20[0-9]{2}-[0-9]{1,2}-[0-9]{1,2})(?:上午|下午|晚上)?(?:\s*\d{1,2}[:：]\d{2})?(?:之前|前)?)(?:[。！!.，,；;]|$|提交|交付|发出|发送|完成)", RegexOptions.CultureInvariant)]
    private static partial Regex Rescheduled();
}
