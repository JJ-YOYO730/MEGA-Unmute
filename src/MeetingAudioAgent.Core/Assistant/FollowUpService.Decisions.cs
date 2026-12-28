using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

public sealed partial class FollowUpService
{
    [GeneratedRegex(@"(?:结论|决定|决策|方案|意见)(?:有何|有过|有没有|发生了什么|怎么|的|有)?(?:变化|变更|演变|调整|修改|沿革)|(?:后来|再后来|之后|有没有|有没|是否|又|怎么|有过|的)(?:修改|调整|变更)|(?:后来|再后来|之后|有没有|有没|是否|有过)(?:再|又|已经)?(?:改变过|改过|改了吗|修改过|变更过|推翻|撤销|撤回|取消|改动|变化)|(?:最终|最后|现在)(?:的?结论|怎么定|如何定|确定|定的)|决策时间线|查变化", RegexOptions.CultureInvariant)]
    private static partial Regex TimelineIntent();

    [GeneratedRegex(@"再后来|后来|之后|有没有|是否|有没|有何|发生了什么|过吗|有过|最终|最后|现在|决策时间线|怎么定的?|如何定|查变化|有变化|有调整|有修改|有变更|调整过|修改过|有改动|改变过|改过|改了吗|变更过|决策|演变|沿革|推翻|撤销|撤回|取消|改动|变化|变更|修改|调整|方案$|呢$|吗$", RegexOptions.CultureInvariant)]
    private static partial Regex TimelinePrompt();

    [GeneratedRegex(@"尚未|暂未|仍未|还没|没有|并未|不再?改|不做修改|不撤|不取消|待定|待确认|未定|未决|未确认|尚需|要不要|有没有|能否|是否|建议|考虑|讨论|打算|希望|或许|拟定|暂定|计划|可能|如果|假设|可以考虑|吗[。！？\s]*$|[?？]", RegexOptions.CultureInvariant)]
    private static partial Regex Unsettled();

    [GeneratedRegex(@"撤回|撤销|取消|作废|废止|推翻|不再采用|不再使用|停止使用|放弃原", RegexOptions.CultureInvariant)]
    private static partial Regex Withdrawn();

    [GeneratedRegex(@"改为|改用|改成|调整为|调整至|变更为|替换为|换成|改回|改到|更改为|修订为", RegexOptions.CultureInvariant)]
    private static partial Regex ChangedDecision();

    [GeneratedRegex(@"决定|确定采用|已经确定|最终采用|一致同意|达成一致|最终选|就这样定|按这个方案|选定|定为|同意采用|确认采用|暂定|待定|待确认|尚未确定|还没确定|未定|建议采用|结论是", RegexOptions.CultureInvariant)]
    private static partial Regex DecisionMention();

    internal static bool IsLocalMeetingQuery(string question) =>
        !string.IsNullOrWhiteSpace(question) && (WantsTimeline(question) || WantsOpenPromises(question));

    private static bool WantsTimeline(string question) => TimelineIntent().IsMatch(question)
        && !Regex.IsMatch(question, "为什么|为何|什么原因|依据|理由");

    private static FollowUpAnswer DecisionTimeline(IReadOnlyList<FollowUpMeetingEvidence> sources, LookupMatcher matcher,
        string? project, CancellationToken ct)
    {
        if (matcher.Length == 0 && project is null && sources.Count > 1)
            return new("请在问题中写明议题，或选择要对比的项目。", []);
        var rows = new List<(DateTimeOffset? Start, long? Offset, int Position, FollowUpInsight Result)>();
        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();
            // Use only decision references valid for this exact version. A neighbouring reason is not a decision.
            var decisions = source.Provisional ? null : source.Version?.Artifact.Auxiliary.DecisionEvidence;
            var referenced = new Dictionary<string, string>(StringComparer.Ordinal);
            if (decisions is not null)
                foreach (var point in decisions)
                    foreach (var line in source.Resolve(point.LineIds))
                        if (!referenced.TryGetValue(line.Id, out var previous) || matcher.Score(point.Text) > matcher.Score(previous))
                            referenced[line.Id] = point.Text;
            var date = MeetingTime.GetDay(source.Source.StartUtc, source.Source.TimeZoneId)?.ToString("yyyy-MM-dd") ?? "日期待核实";
            var position = 0;
            foreach (var line in source.Source.Lines)
            {
                ++position;
                ct.ThrowIfCancellationRequested();
                var text = source.Original(line);
                var cited = referenced.TryGetValue(line.Id, out var point);
                var withdrew = Withdrawn().IsMatch(text);
                var changed = ChangedDecision().IsMatch(text);
                var edited = text != line.Text;
                if (!cited && !withdrew && !changed && !DecisionMention().IsMatch(text)
                    && !(edited && (Withdrawn().IsMatch(line.Text) || ChangedDecision().IsMatch(line.Text)
                        || DecisionMention().IsMatch(line.Text)))) continue;
                var matched = matcher.Length == 0 || matcher.Score(text) > 0;
                var byEdit = !matched && edited && matcher.Score(line.Text) > 0;
                if (!matched && !byEdit && (!cited || matcher.Score(point!) == 0)) continue;
                var uncertain = Unsettled().IsMatch(text) || source.Provisional;
                var label = uncertain ? "讨论或待确认" : withdrew && changed ? "撤回并调整" : withdrew ? "提及撤回"
                    : changed ? "提及调整" : cited ? "纪要决定" : "原话中的决定线索";
                var context = byEdit ? " · 修订稿命中" : !matched ? " · 纪要命中" : "";
                var display = byEdit ? line.Text : !matched ? point : null;
                var heading = $"{date} · {label}{context}" + (display is null ? "" : $"  {display}");
                // An unchanged keyword says nothing about a corrected date or negation.
                // Preserve the original quote and show the current text next to it.
                if (edited)
                {
                    var reason = matched ? "修订稿" : byEdit ? "修订稿命中" : $"纪要命中  {point} · 修订稿";
                    heading = $"{date} · 待核对 · {reason}  {line.Text}";
                }
                rows.Add((source.Source.StartUtc, line.ReliableTiming ? line.StartMs : null, position,
                    new(heading, [source.Cite(line, context: true)]) { MatchedCorrection = edited }));
            }
        }
        if (rows.Count == 0) return new("没有找到可核对的结论或调整记录。无法据此判断议题是否发生过变化。", []);
        // Keep the most recent twelve, then show in chronological order. Undated sources come last.
        var selected = rows.OrderByDescending(row => row.Start).ThenByDescending(row => row.Offset)
            .ThenByDescending(row => row.Position).Take(12)
            .OrderBy(row => row.Start is null).ThenBy(row => row.Start).ThenBy(row => row.Offset).ThenBy(row => row.Position)
            .Select(row => row.Result).ToArray();
        var count = selected.SelectMany(item => item.Evidence).Select(e => e.MeetingId).Distinct().Count();
        var shown = rows.Count > selected.Length ? $"共 {rows.Count} 条，展示最近 {selected.Length} 条" : $"{selected.Length} 条";
        return new($"{count} 场会议，{shown}。按时间排列，讨论、撤回和后续调整请逐条核对原话。", selected);
    }

    private static bool WantsOpenPromises(string question) =>
        (Regex.IsMatch(question, @"我(?:自己|的|答应|承诺|说过|负责|要做|需要|还有|有哪|有什|还欠|没完成|未完成|还没完成)")
            || Regex.IsMatch(question, @"^(?:最近|近|过去)(?:一个月|一月|1个月|30天|三十天)[，, ]*(?:有)?哪些答应别人")) &&
        Regex.IsMatch(question, @"承诺|答应|应允|待办|跟进项|要做|要交|未完成的事") &&
        Regex.IsMatch(question, @"没做|未做|没完成|未完成|待办|没交|待处理|待完成|还欠|哪些没|没有完成|没办|没兑现|未兑现");

    private async Task<FollowUpAnswer> OpenPromisesAsync(string question, string? project, MeetingSummary[] scope, CancellationToken ct)
    {
        var settings = ReadSettings();
        var people = await voice.GetPersonsAsync(ct).ConfigureAwait(false);
        if (settings.SelfPersonId is not { } self || people.All(person => person.Id != self))
            return new("请先在跟进设置中指定自己，才能核对本人承诺。", []);
        var month = Regex.IsMatch(question, "近一个月|近一月|近1个月|近30天|近三十天|过去一个月|过去30天");
        var since = month ? UtcNow.AddDays(-30) : DateTimeOffset.MinValue;
        var window = month ? "近 30 天" : "所选范围";
        var ids = repository.Read(db => db.Tasks(self)
            .Where(task => task.State == FollowUpTaskState.Open && task.Direction == FollowUpDirection.Promised)
            .SelectMany(task => task.Evidence).Select(e => e.MeetingId).ToHashSet(), () => new HashSet<Guid>());
        var relevant = scope.Where(m => ids.Contains(m.Id) && (!month || m.StartUtc >= since && m.StartUtc <= UtcNow)).ToArray();
        var sources = await LoadMeetingsAsync(relevant, ct).ConfigureAwait(false);
        var visible = VisibleLines(sources);
        var center = ReadCenter(people, visible);
        var zone = MeetingTime.GetTimeZone(settings.TimeZoneId);
        var findings = center.Tasks.Where(task => task.SelfPersonId == self && task.State == FollowUpTaskState.Open
                && task.Direction == FollowUpDirection.Promised && (project is null || ProjectEquals(task.Project, project)))
            // Accepting a later reschedule appends a citation in a different meeting.
            // Scope applies to the original promise; show only evidence in this scope.
            .Where(task => task.Evidence.FirstOrDefault() is { SourceAvailable: true, SourceMeetingDeleted: false })
            .OrderBy(task => task.DueUtc ?? DateTimeOffset.MaxValue)
            .Select(task => new FollowUpInsight(task.DisplayTitle + (task.DueUtc is { } due
                ? $" · 截止 {TimeZoneInfo.ConvertTime(due, zone):yyyy-MM-dd HH:mm}" : " · 未指定期限"), task.Evidence.Where(e => e.SourceAvailable && !e.SourceMeetingDeleted).ToArray())).ToArray();
        return findings.Length == 0 ? new($"{window}未找到已确认、仍开放且有可见原话的本人承诺。", [])
            : new($"{window}有 {findings.Length} 项本人确认的开放承诺，按期限排列。仅反映跟进记录中的状态。", findings);
    }
}
