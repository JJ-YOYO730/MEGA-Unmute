using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

internal sealed class FollowUpMeetingEvidence(MeetingDetail detail, IReadOnlyDictionary<Guid, string> originalTexts)
{
    // Do not retain unrelated turns, old version bodies or past questions in the search cache.
    private readonly IReadOnlyDictionary<Guid, string> originals = detail.Source.Lines
        .Where(line => originalTexts.TryGetValue(line.UtteranceId, out var value) && value != line.Text && !string.IsNullOrWhiteSpace(value))
        .DistinctBy(line => line.UtteranceId).ToDictionary(line => line.UtteranceId, line => originalTexts[line.UtteranceId]);
    private readonly IReadOnlyDictionary<string, int> positions = detail.Source.Lines.Select((line, index) => (line.Id, index))
        .ToDictionary(item => item.Id, item => item.index, StringComparer.Ordinal);

    internal MeetingSummary Meeting { get; } = detail.Meeting;
    internal MeetingTranscript Source { get; } = detail.Source;
    internal MinutesVersion? Version { get; } = detail.CurrentVersion;
    internal bool Provisional => Meeting.IsProvisionalMinutes || Version?.Artifact.IsProvisional == true || Version?.IsPartial == true
        || !Meeting.IsComplete || !Source.IsComplete || Version is { } version && version.InputVersion != Source.InputVersion;

    internal IReadOnlyList<MeetingLine> Resolve(IReadOnlyList<string>? ids)
    {
        if (ids is null || ids.Count == 0 || ids.Any(id => string.IsNullOrEmpty(id) || !positions.ContainsKey(id))) return [];
        return ids.Distinct(StringComparer.Ordinal).OrderBy(id => positions[id]).Select(id => Source.Lines[positions[id]]).ToArray();
    }

    internal string Original(MeetingLine line) => originals.TryGetValue(line.UtteranceId, out var text) ? text : line.Text;

    // Only for interactive answers. A matched correction must not be dropped
    // when composing a cloud request from the original quotes.
    internal string DecisionCorrections(FollowUpInsight insight) => originals.Count == 0 ? "" :
        string.Join(" / ", insight.Evidence.Where(e => originals.ContainsKey(e.UtteranceId))
            .Select(e => Source.Lines[positions[e.LineId]].Text).Distinct(StringComparer.Ordinal));

    internal IReadOnlyList<FollowUpEvidence> CiteDecision(IReadOnlyList<MeetingLine> references)
    {
        var related = new List<MeetingLine>(references);
        foreach (var decision in references)
        {
            if (decision.SpeakerIdentity is null) continue;
            var index = positions[decision.Id];
            if (index > 0 && FollowUpEvidenceAnalysis.StartsAsConsequence(Original(decision)))
            {
                var previous = Source.Lines[index - 1];
                if (previous.SpeakerIdentity == decision.SpeakerIdentity) related.Add(previous);
            }
            if (index + 1 >= Source.Lines.Count) continue;
            var next = Source.Lines[index + 1];
            if (next.SpeakerIdentity == decision.SpeakerIdentity && FollowUpEvidenceAnalysis.StartsAsReason(Original(next))) related.Add(next);
        }
        return related.DistinctBy(line => line.Id).OrderBy(line => positions[line.Id]).Select(line => Cite(line, context: true)).ToArray();
    }

    internal FollowUpEvidence Cite(MeetingLine line, bool context = false)
    {
        var index = positions[line.Id];
        return new(Meeting.Id, Meeting.Title, line.Id, line.UtteranceId, Original(line), line.Speaker,
            line.StartMs >= 0 ? line.StartMs : null,
            line.ReliableTiming ? MeetingTime.AtOffset(Source.StartUtc, line.StartMs, Source.TimeZoneId) : null,
            line.EndMs >= line.StartMs ? line.EndMs : null,
            context && index > 0 ? Original(Source.Lines[index - 1]) : null,
            context && index + 1 < Source.Lines.Count ? Original(Source.Lines[index + 1]) : null)
        { MeetingStartUtc = Source.StartUtc };
    }
}

internal static partial class FollowUpEvidenceAnalysis
{
    internal static IReadOnlyList<FollowUpTask> Suggest(FollowUpMeetingEvidence source, PersonProfile self,
        IReadOnlyList<PersonProfile> people, FollowUpSettings settings, DateTimeOffset now, MeetingPersonNames names)
    {
        if (source.Version is not { } version) return [];
        var actions = version.Artifact.Auxiliary.ActionEvidence;
        var suggestions = new List<FollowUpTask>();
        if (actions is not null)
        {
            foreach (var action in actions)
            {
                var references = source.Resolve(action.LineIds);
                if (Build(source, action, references, self, people, settings, now, legacy: false, names: names) is { } suggestion)
                    suggestions.Add(suggestion);
            }
            return suggestions;
        }

        // Older minutes have action text but no referenced lines. Match explicit source text first.
        var claimedLines = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (title, owner, due) in LegacyActions(version.Artifact.DataJson))
        {
            var anchor = ActionAnchor(title);
            if (anchor.Length < 4) continue;
            var matching = source.Source.Lines.Where(line => ContainsAnchor(line.Text, anchor)
                && (IsCommitment(line.Text) || OwnerNamed(line.Text, owner) || IsWaitingRequest(line.Text)
                    || line.RecognitionWarning is null && names.ResolveRole(owner, [line.Text], NameRole.Owner) is not null)).ToArray();
            if (matching.Length != 1) continue;
            var line = matching[0];
            var action = new MeetingActionEvidence(title, owner, null, null, null, due, null, "unspecified", "requested", [line.Id]);
            if (Build(source, action, [line], self, people, settings, now, legacy: true, names: names) is not { } suggestion) continue;
            suggestions.Add(suggestion);
            claimedLines.Add(line.Id);
        }
        if (version.IsManualEdit) return suggestions;

        foreach (var line in source.Source.Lines)
        {
            if (claimedLines.Contains(line.Id) || PersonOf(line) != self.Id) continue;
            var clause = Clauses().Split(line.Text).FirstOrDefault(text => (IsCommitment(text) || IsWaitingRequest(text)) && IsSubstantiveClause(text));
            if (string.IsNullOrWhiteSpace(clause)) continue;
            var action = new MeetingActionEvidence(clause.Trim(), null, null, null, null,
                FollowUpDeadlineResolver.ExtractRaw(clause), null, "unspecified", "requested", [line.Id]);
            if (Build(source, action, [line], self, people, settings, now, legacy: true) is { } suggestion)
                suggestions.Add(suggestion);
        }
        return suggestions;
    }

    internal static IReadOnlyList<FollowUpTask> UnownedCompanionSuggestions(FollowUpMeetingEvidence source, PersonProfile self,
        IReadOnlyList<PersonProfile> people, FollowUpSettings settings, DateTimeOffset now)
    {
        if (source.Version is not { } version) return [];
        var incoming = new List<(MeetingActionEvidence Action, IReadOnlyList<MeetingLine> Lines)>();
        if (version.Artifact.Auxiliary.ActionEvidence is { } actions)
        {
            foreach (var action in actions)
                incoming.Add((action, source.Resolve(action.LineIds)));
        }
        else
        {
            foreach (var (title, owner, due) in LegacyActions(version.Artifact.DataJson))
            {
                var anchor = ActionAnchor(title);
                if (!IsUnresolvedOwner(owner) || anchor.Length < 4) continue;
                var matches = source.Source.Lines.Where(line => ContainsAnchor(source.Original(line), anchor)).Take(2).ToArray();
                if (matches.Length == 1)
                    incoming.Add((new(title, owner, null, null, null, due, null, "unspecified", "requested", [matches[0].Id]), matches));
            }
        }

        var candidates = new List<FollowUpTask>();
        foreach (var (action, lines) in incoming)
        {
            if (ParsePerson(action.OwnerIdentity) is not null || !IsUnresolvedOwner(action.Owner)
                || !lines.Any(line => !(IsManual(line) && PersonOf(line) is not null && IsCommitment(line.Text))
                    && IsSubstantiveClause(source.Original(line)))) continue;
            var anchor = ActionAnchor(action.Action);
            if (anchor.Length < 2 || !lines.Any(line => ContainsAnchor(source.Original(line), anchor)
                    || IsCommitment(source.Original(line)))) continue;
            var suggestion = Build(source, action, lines, self, people, settings, now,
                legacy: version.Artifact.Auxiliary.ActionEvidence is null, includeUnowned: true);
            if (suggestion is { Direction: null }) candidates.Add(suggestion with { CompanionQuestionCandidate = true });
        }
        return candidates;
    }

    internal static bool IsUnresolvedOwner(string? name) => string.IsNullOrWhiteSpace(name)
        || Normalize(name) is "我" or "待确认" or "待定" or "待明确" or "未明确" or "未知" or "未指定" or "负责人待定" or "负责人待确认"
        || name.StartsWith("未知说话人", StringComparison.Ordinal) || name.StartsWith("说话人", StringComparison.Ordinal);

    private static FollowUpTask? Build(FollowUpMeetingEvidence source, MeetingActionEvidence action, IReadOnlyList<MeetingLine> lines,
        PersonProfile self, IReadOnlyList<PersonProfile> people, FollowUpSettings settings, DateTimeOffset now, bool legacy,
        bool includeUnowned = false, MeetingPersonNames? names = null)
    {
        if (lines.Count == 0 || string.IsNullOrWhiteSpace(action.Action)) return null;
        var selfNameIsUnique = people.Count(person => NamedRole(person.Name, self.Name)) == 1;
        var ownerId = ParsePerson(action.OwnerIdentity);
        var recipientId = ParsePerson(action.RecipientIdentity);
        var owners = lines.Where(line => IsCommitment(line.Text) && (ownerId is { } id ? PersonOf(line) == id
                : NamedRole(action.Owner, line.Speaker) || PersonOf(line) == self.Id && string.IsNullOrWhiteSpace(action.Owner)))
            .DistinctBy(line => line.SpeakerIdentity ?? line.Id).ToArray();
        var ownerLine = owners.Length == 1 ? owners[0] : null;
        ownerId ??= ownerLine is { } speaker ? PersonOf(speaker) : null;
        var spokenOwnerId = ownerId;
        var spokenRecipientId = recipientId;
        var witnesses = lines.Where(line => line.RecognitionWarning is null).Select(line => line.Text).ToArray();
        var linkedOwner = ownerId is null ? names?.ResolveRole(action.Owner, witnesses, NameRole.Owner) : null;
        var linkedRecipient = recipientId is null ? names?.ResolveRole(action.Recipient, witnesses, NameRole.Recipient) : null;
        ownerId ??= linkedOwner?.Person.PersonId;
        recipientId ??= linkedRecipient?.Person.PersonId;
        var selfLine = lines.FirstOrDefault(line => PersonOf(line) == self.Id && IsCommitment(line.Text));
        var selfAsRequester = lines.FirstOrDefault(line => PersonOf(line) == self.Id && IsWaitingRequest(line.Text));
        var selfExplicitlyAssigned = selfNameIsUnique && NamedRole(action.Owner, self.Name) && lines.Any(line => OwnerNamed(line.Text, self.Name));
        var selfExplicitRecipient = selfNameIsUnique && NamedRole(action.Recipient, self.Name) && lines.Any(line => OwnerNamed(line.Text, self.Name));
        var requestedFromSelf = selfNameIsUnique && NamedRole(action.RequestedFrom, self.Name) && lines.Any(line => OwnerNamed(line.Text, self.Name))
            || names?.ResolveRole(action.RequestedFrom, witnesses, NameRole.RequestedFrom)?.Person.PersonId == self.Id;
        var selfOwner = ownerId == self.Id || selfExplicitlyAssigned || selfLine is not null && ownerId is null && owners.Length < 2
            && (string.IsNullOrWhiteSpace(action.Owner) || NamedRole(action.Owner, selfLine.Speaker));
        var selfRecipient = recipientId == self.Id || selfExplicitRecipient || selfAsRequester is not null && recipientId is null;
        var direction = selfOwner || requestedFromSelf ? (FollowUpDirection?)FollowUpDirection.Promised
            : selfRecipient ? FollowUpDirection.Waiting : null;
        if (direction is null && names?.AmbiguousRole(action.Owner) == true) return null;
        var unknownCommitment = lines.Any(line => PersonOf(line) is null && IsCommitment(line.Text));
        if (direction is null && !unknownCommitment && !includeUnowned) return null;
        if (lines.All(line => Clauses().Split(line.Text).Where(clause => !string.IsNullOrWhiteSpace(clause)).All(IsCompletedClause)))
            return null;

        var review = new List<string>();
        if (source.Provisional) review.Add("会议纪要为临时结果或原文已有更新");
        if (legacy) review.Add("从旧版纪要与原话定位，需确认待办");
        if (direction is null) review.Add("说话人身份或与本人的关系待确认");
        if (selfLine is not null && !IsManual(selfLine) || selfAsRequester is not null && !IsManual(selfAsRequester))
            review.Add("本人身份来自声纹候选，需确认归属");
        if (!string.Equals(action.Assignment, "assigned", StringComparison.Ordinal) && !legacy) review.Add("请求是否已被接受待确认");
        if (!string.IsNullOrWhiteSpace(action.Condition)) review.Add("有前提条件：" + action.Condition);
        if (direction == FollowUpDirection.Waiting && ownerId is null && string.IsNullOrWhiteSpace(action.Owner))
            review.Add("执行人待确认");

        var rawDue = action.DueRaw?.Trim();
        if (!string.IsNullOrWhiteSpace(rawDue) && !lines.Any(line => ContainsLiteral(line.Text, rawDue) || ContainsLiteral(source.Original(line), rawDue)))
        {
            review.Add("所提期限未能在所引原话中核对");
            rawDue = null;
        }
        if (legacy && string.IsNullOrWhiteSpace(rawDue) && lines.Count == 1)
        {
            var sourceClause = Clauses().Split(lines[0].Text).FirstOrDefault(clause => IsCommitment(clause) || IsWaitingRequest(clause));
            if (sourceClause is not null) rawDue = FollowUpDeadlineResolver.ExtractRaw(sourceClause);
        }
        var tentative = string.Equals(action.DueStrength, "target", StringComparison.Ordinal) || !string.IsNullOrWhiteSpace(action.Condition)
            || lines.Any(line => FollowUpDeadlineResolver.IsTentative(line.Text));
        var deadline = ResolveDue(source, rawDue, lines, settings, tentative);
        if (deadline is null) review.Add("截止时间由本人确认");
        var text = action.Action.Trim();
        var namedRecipients = people.Where(person => NamedRole(action.Recipient, person.Name)
            && lines.Any(line => OwnerNamed(source.Original(line), person.Name))).Take(2).ToArray();
        var confirmedRecipient = linkedRecipient?.Person.PersonId ?? (namedRecipients.Length == 1 ? namedRecipients[0].Id
            : selfRecipient && (selfExplicitRecipient || selfAsRequester is not null && IsManual(selfAsRequester)) ? self.Id : (Guid?)null);
        var namedOwners = people.Where(person => NamedRole(action.Owner, person.Name)
            && lines.Any(line => OwnerNamed(source.Original(line), person.Name))).Take(2).ToArray();
        var idKey = StableId(self.Id.ToString("N"), source.Meeting.Id.ToString("N"), Normalize(text),
            spokenOwnerId?.ToString("N") ?? Normalize((action.Owner ?? action.RequestedFrom) ?? ""),
            spokenRecipientId?.ToString("N") ?? Normalize(action.Recipient ?? ""),
            string.Join(",", lines.Select(line => line.UtteranceId.ToString("N")).Order(StringComparer.Ordinal)));
        return new(idKey, self.Id, text, CleanRole(action.Owner) ?? (selfOwner ? self.Name : ownerLine?.Speaker ?? CleanRole(action.RequestedFrom)),
            CleanRole(action.Recipient) ?? (selfRecipient ? self.Name : null), direction, FollowUpTaskState.Suggested,
            deadline, null, null, review.Count == 0 ? null : string.Join("。", review) + "。", lines.Select(line => source.Cite(line)).ToArray())
        {
            SourceAction = text,
            OwnerIdentity = ownerId is { } owner && lines.Any(line => IsManual(line) && PersonOf(line) == owner) ? PersonKey(owner)
                : selfOwner && selfLine is not null && IsManual(selfLine) ? PersonKey(self.Id)
                : linkedOwner is not null ? PersonKey(linkedOwner.Person.PersonId)
                : namedOwners.Length == 1 ? PersonKey(namedOwners[0].Id) : null,
            RecipientIdentity = confirmedRecipient is { } recipient ? PersonKey(recipient) : null,
            UpdatedAtUtc = now
        };
    }

    internal static IReadOnlyList<FollowUpUpdate> UpdateSuggestions(FollowUpMeetingEvidence source, IReadOnlyList<FollowUpTask> openTasks,
        IReadOnlyDictionary<Guid, string> projects, IReadOnlyList<PersonProfile> people, FollowUpSettings settings)
    {
        if (source.Source.StartUtc is not { } start || !source.Source.IsComplete || source.Version?.Artifact.IsProvisional == true) return [];
        var sourceProject = projects.GetValueOrDefault(source.Meeting.Id);
        if (sourceProject is null) return [];
        var eligible = openTasks.Select(task => (Task: task, Anchor: ActionAnchor(task.SourceAction ?? task.Title), Owner: KnownOwner(task, people)))
            .Where(item => item.Anchor.Length >= 4 && item.Owner is not null && item.Task.Evidence.Count > 0
                && item.Task.Evidence.All(evidence => evidence.MeetingId != source.Meeting.Id)
                && item.Task.Evidence.All(evidence => (evidence.SpokenAt ?? evidence.MeetingStartUtc) is { } when && when < start)
                && string.Equals(projects.GetValueOrDefault(item.Task.Evidence[0].MeetingId), sourceProject, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (eligible.Length == 0) return [];
        var updates = new List<FollowUpUpdate>();
        foreach (var line in source.Source.Lines.Where(IsManual))
        {
            var actor = PersonOf(line);
            if (actor is null) continue;
            var clauses = Clauses().Split(source.Original(line)).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
            for (var index = 0; index < clauses.Length; index++)
            {
                var clause = clauses[index];
                var matching = eligible.Where(item => item.Owner == actor && (ContainsAnchor(clause, item.Anchor)
                    || index > 0 && OutcomeContinuation().IsMatch(clause) && ContainsAnchor(clauses[index - 1], item.Anchor))).ToArray();
                if (matching.Length != 1 || NotAnOutcome().IsMatch(clause)) continue;
                var task = matching[0].Task;
                var move = RescheduleWords().Match(clause);
                var rawDue = move.Success ? FollowUpDeadlineResolver.ExtractRaw(clause[(move.Index + move.Length)..]) : null;
                var deadline = ResolveDue(source, rawDue, [line], settings, FollowUpDeadlineResolver.IsTentative(clause));
                var complete = IsCompletedClause(clause);
                if (move.Success == complete || move.Success && deadline is null) continue;
                var kind = complete ? FollowUpUpdateKind.Complete : FollowUpUpdateKind.Reschedule;
                var id = StableId(task.Id, source.Meeting.Id.ToString("N"), line.UtteranceId.ToString("N"), kind.ToString());
                updates.Add(new(id, task.Id, kind, task.Title, deadline, [source.Cite(line, context: true)])
                    { ExpectedDueUtc = task.DueUtc });
            }
        }
        return updates.DistinctBy(update => update.Id).ToArray();
    }

    internal static IReadOnlyList<FollowUpInsight> Decisions(FollowUpMeetingEvidence source)
    {
        var decisions = source.Version?.Artifact.Auxiliary.DecisionEvidence;
        if (decisions is { Count: > 0 } && !source.Provisional)
            return decisions.Select(point => new FollowUpInsight(point.Text, source.CiteDecision(source.Resolve(point.LineIds))))
                .Where(point => point.Evidence.Count > 0).ToArray();
        return source.Source.Lines.Where(line => Clauses().Split(line.Text).Any(clause =>
                DecisionWords().IsMatch(clause) && !NotAnOutcome().IsMatch(clause) || PendingDecision().IsMatch(clause)))
            .Select(line => new FollowUpInsight(source.Original(line), source.CiteDecision([line]))).ToArray();
    }

    internal static IReadOnlyList<FollowUpInsight> DecisionChanges(FollowUpMeetingEvidence latest, FollowUpMeetingEvidence? earlier)
    {
        var earlierEvidence = earlier is null ? [] : Decisions(earlier).SelectMany(decision => decision.Evidence).DistinctBy(evidence => evidence.LineId).ToArray();
        var changes = new List<FollowUpInsight>();
        foreach (var line in latest.Source.Lines)
        {
            var original = latest.Original(line);
            if (!DecisionChange().IsMatch(original) || NotAnOutcome().IsMatch(original)
                || TentativeChange().IsMatch(original)) continue;
            var evidence = new List<FollowUpEvidence> { latest.Cite(line, context: true) };
            if (PriorDecisionName().Match(original) is { Success: true } named)
            {
                var name = Normalize(named.Groups["prior"].Value);
                var matches = earlierEvidence.Where(item => name.Length >= 3 && ContainsAnchor(item.OriginalText, name)).ToArray();
                if (matches.Length == 1) evidence.Add(matches[0]);
            }
            changes.Add(new(original, evidence));
        }
        return changes;
    }

    internal static bool IsReason(string text) => ReasonWords().IsMatch(text);
    internal static bool StartsAsConsequence(string text) => ConsequenceStart().IsMatch(text);
    internal static bool StartsAsReason(string text) => ReasonStart().IsMatch(text);
    internal static bool ContainsLiteral(string text, string fragment) => ContainsAnchor(text, Normalize(fragment));
    internal static bool ContainsAnchor(string text, string anchor) => anchor.Length > 0 && Normalize(text).Contains(anchor, StringComparison.Ordinal);
    internal static string StableId(params string[] values) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", values))));
    internal static string Normalize(string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormKC);
        Span<char> buffer = normalized.Length <= 384 ? stackalloc char[normalized.Length] : new char[normalized.Length];
        var length = 0;
        foreach (var rune in normalized.EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune)) length += Rune.ToLowerInvariant(rune).EncodeToUtf16(buffer[length..]);
        return buffer[..length].SequenceEqual(normalized) ? normalized : new string(buffer[..length]);
    }

    internal static bool SameAction(FollowUpTask left, FollowUpTask right) =>
        Normalize(left.SourceAction ?? left.Title) == Normalize(right.SourceAction ?? right.Title);

    internal static bool SameSourceAction(FollowUpTask left, FollowUpTask right)
    {
        if (left.Id == right.Id) return true;
        if (!SameAction(left, right) || !ShareOriginalUtterance(left, right)) return false;
        var leftUtterances = ActionUtterances(left);
        var rightUtterances = ActionUtterances(right);
        if (leftUtterances.Length > 0 && rightUtterances.Length > 0)
            return leftUtterances.Intersect(rightUtterances).Any();
        return OriginalQuotes(left).Select(quote => quote.UtteranceId).ToHashSet()
            .SetEquals(OriginalQuotes(right).Select(quote => quote.UtteranceId));
    }

    private static Guid[] ActionUtterances(FollowUpTask task)
    {
        var quotes = OriginalQuotes(task).ToArray();
        if (quotes.Length == 1) return [quotes[0].UtteranceId];
        var anchor = ActionAnchor(task.SourceAction ?? task.Title);
        var commitments = quotes.Where(quote => IsCommitment(quote.OriginalText) || IsWaitingRequest(quote.OriginalText)).ToArray();
        var direct = (commitments.Length > 0 ? commitments : quotes).Where(quote => ContainsAnchor(quote.OriginalText, anchor)).ToArray();
        return (direct.Length > 0 ? direct : commitments).Select(quote => quote.UtteranceId).ToArray();
    }

    internal static bool CanReconcileRewordedAction(FollowUpTask saved, FollowUpTask candidate)
    {
        if (SameAction(saved, candidate) || !ShareOriginalUtterance(saved, candidate)) return false;
        var previous = Normalize(saved.SourceAction ?? saved.Title);
        var proposed = Normalize(candidate.SourceAction ?? candidate.Title);
        if (previous.Length == 0 || proposed.Length == 0) return true;

        var previousMentions = OriginalQuotes(saved).Select(quote => (quote.UtteranceId, Text: Normalize(quote.OriginalText)))
            .Where(quote => quote.Text.Contains(previous, StringComparison.Ordinal));
        var proposedMentions = OriginalQuotes(candidate).Select(quote => (quote.UtteranceId, Text: Normalize(quote.OriginalText)))
            .Where(quote => quote.Text.Contains(proposed, StringComparison.Ordinal)).ToArray();
        return !previousMentions.Any(first => proposedMentions.Any(second => first.UtteranceId != second.UtteranceId
            || HasSeparateMentions(first.Text, previous, proposed) || HasSeparateMentions(second.Text, previous, proposed)));
    }

    private static bool HasSeparateMentions(string text, string left, string right)
    {
        var firstLeft = text.IndexOf(left, StringComparison.Ordinal);
        var firstRight = text.IndexOf(right, StringComparison.Ordinal);
        return firstLeft >= 0 && firstRight >= 0 && (firstLeft + left.Length <= text.LastIndexOf(right, StringComparison.Ordinal)
            || firstRight + right.Length <= text.LastIndexOf(left, StringComparison.Ordinal));
    }

    internal static bool ShareOriginalUtterance(FollowUpTask left, FollowUpTask right)
    {
        // A confirmed task can also cite outcomes from later meetings. Compare its source meeting only.
        var meeting = left.Evidence.FirstOrDefault()?.MeetingId;
        return meeting is not null && right.Evidence.FirstOrDefault()?.MeetingId == meeting
            && OriginalQuotes(left).Any(first => OriginalQuotes(right).Any(second => second.UtteranceId == first.UtteranceId));
    }

    private static IEnumerable<FollowUpEvidence> OriginalQuotes(FollowUpTask task) => task.Evidence.Where(quote =>
        quote.MeetingId == task.Evidence[0].MeetingId && quote.UtteranceId != Guid.Empty);

    internal static FollowUpTask[] DistinctSuggestions(IEnumerable<FollowUpTask> candidates)
    {
        var retained = new List<(FollowUpTask Task, int Position)>();
        // Prefer a direct citation over a wider quote set that could span two separate commitments.
        foreach (var item in candidates.Select((task, position) => (Task: task, Position: position)).OrderBy(item => item.Task.Evidence.Count))
            if (!retained.Any(previous => SameSourceAction(previous.Task, item.Task))) retained.Add(item);
        return retained.OrderBy(item => item.Position).Select(item => item.Task).ToArray();
    }

    internal static string ActionAnchor(string text)
    {
        var stripped = text.Trim();
        if (FollowUpDeadlineResolver.ExtractRaw(stripped) is { Length: > 0 } date && stripped.Contains(date, StringComparison.Ordinal))
            stripped = stripped.Replace(date, "", StringComparison.Ordinal);
        return Normalize(ActionPrefixes().Replace(stripped, ""));
    }

    private static FollowUpDeadline? ResolveDue(FollowUpMeetingEvidence source, string? raw, IReadOnlyList<MeetingLine> lines,
        FollowUpSettings settings, bool tentative)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var timeZoneId = source.Source.TimeZoneId;
        var matching = lines.Where(line => ContainsLiteral(source.Original(line), raw) || ContainsLiteral(line.Text, raw)).ToArray();
        var anchors = matching.Select(line => line.ReliableTiming
            ? MeetingTime.AtOffset(source.Source.StartUtc, line.StartMs, timeZoneId) : null).ToArray();
        var end = source.Source.EndUtc ?? MeetingTime.AtOffset(source.Source.StartUtc, source.Source.DurationMs, timeZoneId);
        var crossesMidnight = end is not null && MeetingTime.GetDay(end, timeZoneId) != MeetingTime.GetDay(source.Source.StartUtc, timeZoneId);
        if (anchors.Where(anchor => anchor is not null).Select(anchor => MeetingTime.GetDay(anchor, timeZoneId)).Distinct().Skip(1).Any()
            || crossesMidnight && (anchors.Length == 0 || anchors.Any(anchor => anchor is null)))
            return new(raw, null, null, tentative, false, "同一期限措辞出现在跨日发言中，请确认采用哪次发言。");
        var anchor = anchors is { Length: > 0 } && anchors.All(value => value is not null) ? anchors[0] : source.Source.StartUtc;
        return FollowUpDeadlineResolver.Resolve(raw, anchor, timeZoneId, settings.DefaultDueTime, tentative);
    }

    internal static bool IsCommitment(string text) => Clauses().Split(text).Any(clause => CommitmentWords().IsMatch(clause) && !NotAnOutcome().IsMatch(clause));
    private static bool IsWaitingRequest(string text) => Clauses().Split(text).Any(clause => WaitingWords().IsMatch(clause) && !NotAnOutcome().IsMatch(clause));
    /// <summary>
    /// Raw-speech fallback only: keep clauses that name something to deliver. Show-and-tell remarks
    /// ("我给你看一下"), already-delivered statements ("整个都发给我了") and descriptive fragments are dropped.
    /// </summary>
    internal static bool IsSubstantiveClause(string clause)
    {
        var text = Fillers().Replace(clause, "").Trim();
        if (DeliveredOrRhetorical().IsMatch(text)) return false;
        var core = ShowAndTell().Replace(ActionPrefixes().Replace(text, ""), "");
        core = Pronouns().Replace(core, "");
        return core.Length >= 4;
    }
    [GeneratedRegex(@"[嗯呃啊哦噢哈诶欸]|那个|这个|就是|然后|反正|其实|我(?=我)|给(?=给)", RegexOptions.CultureInvariant)]
    private static partial Regex Fillers();
    [GeneratedRegex(@"(?:看|展示|演示|标|讲|说|开|翻|找|点|查|试|弄)(?:一下|下|一)?(?:那个|这个|那|这)?$|^(?:来|去)?(?:开|看)$", RegexOptions.CultureInvariant)]
    private static partial Regex ShowAndTell();
    [GeneratedRegex(@"我们?|你们?|您|他们?|她们?|大家|一下|一点|都|也|就|还|又|再|直接|应该|可以|会|能", RegexOptions.CultureInvariant)]
    private static partial Regex Pronouns();
    [GeneratedRegex(@"给我们?了|发(?:给我们?)?了|[的嘛吧呢了]$|^(?:是|不是)", RegexOptions.CultureInvariant)]
    private static partial Regex DeliveredOrRhetorical();
    private static bool IsCompletedClause(string clause) => CompletionWords().IsMatch(clause) && !NotAnOutcome().IsMatch(clause);
    internal static bool IsManual(MeetingLine line) => string.Equals(line.Identity, "Manual", StringComparison.OrdinalIgnoreCase);
    internal static string PersonKey(Guid id) => "person:" + id.ToString("N");
    internal static Guid? ParsePerson(string? identity) => identity is not null && identity.StartsWith("person:", StringComparison.Ordinal)
        && Guid.TryParse(identity.AsSpan(7), out var id) ? id : null;
    internal static Guid? PersonOf(MeetingLine line) => ParsePerson(line.SpeakerIdentity);
    private static bool OwnerNamed(string text, string? name) => !string.IsNullOrWhiteSpace(name) && ContainsLiteral(text, name);
    private static string? CleanRole(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static bool NamedRole(string? role, string name) => role is not null
        && (Normalize(role) == Normalize(name) || Normalize(MinutesFactEvidence.ActorName(role)) == Normalize(name));

    private static Guid? KnownOwner(FollowUpTask task, IReadOnlyList<PersonProfile> people)
    {
        if (task.Direction == FollowUpDirection.Promised) return task.SelfPersonId;
        if (ParsePerson(task.OwnerIdentity) is { } known) return known;
        var matches = people.Where(person => NamedRole(task.Owner, person.Name)).ToArray();
        return matches.Length == 1 ? matches[0].Id : null;
    }

    private static IReadOnlyList<(string Title, string? Owner, string? Due)> LegacyActions(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("actions", out var actions)
                || actions.ValueKind != JsonValueKind.Array) return [];
            static string? Read(JsonElement row, string field) => row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
            return actions.EnumerateArray().Where(row => row.ValueKind == JsonValueKind.Object)
                .Select(row => (Title: Read(row, "task") ?? "", Owner: Read(row, "owner"), Due: Read(row, "due")))
                .Where(item => !string.IsNullOrWhiteSpace(item.Title)).ToArray();
        }
        catch (JsonException) { return []; }
    }

    [GeneratedRegex(@"[。！？；，、?!;,\r\n]+", RegexOptions.CultureInvariant)]
    private static partial Regex Clauses();
    [GeneratedRegex(@"我\s*(?:来|会(?!议)|负责|承诺|安排|(?:先|再|就)?(?:发|把|给|补|提交|交付|同步|整理|提供|输出)|(?:今天|明天|后天|大后天|本周|这周|下周|周[一二三四五六日天]|星期[一二三四五六日天]|尽量|争取|可以).{0,24}(?:发|把|给|补|提交|交付|同步|整理|提供|更新|输出))", RegexOptions.CultureInvariant)]
    private static partial Regex CommitmentWords();
    [GeneratedRegex(@"(?:发|给|交|同步|反馈|转|通知|回)给?我|(?:请|麻烦|等).{0,16}(?:给我|发我|回我|同步我|通知我)", RegexOptions.CultureInvariant)]
    private static partial Regex WaitingWords();
    [GeneratedRegex(@"^(?:(?:我(?:们)?|请|麻烦|先|再|还要|负责|尽量|争取|计划|预计|帮我|把|将|向|的|前|之前|以内)\s*|(?:给(?:你|您|我|他|她|大家)|发送|发出|发给|发|交付|整理|准备|输出|更新|提交|给出|提供|核对|确认|完成|同步|下发)\s*)+", RegexOptions.CultureInvariant)]
    private static partial Regex ActionPrefixes();
    [GeneratedRegex(@"(?:已(?:经)?(?:完成|提交|交付|发送|发出|处理完|合入|发布|提供|结案|解决|归档|发[了完给])|(?:完成|提交|交付|发出|发完|提供|归档|解决|合入|发布)了|发(?:完|好了|掉了))", RegexOptions.CultureInvariant)]
    private static partial Regex CompletionWords();
    [GeneratedRegex(@"尚未|还没|没有|没完成|未完成|未发送|未提交|待(?:完成|提交|发|确认)|是否|能否|能不能|可不可以|如果|假设|可能|了吗|了没|吗[\s。！？?？]*$|[?？]", RegexOptions.CultureInvariant)]
    private static partial Regex NotAnOutcome();
    [GeneratedRegex(@"改(?:到|为|成)|推迟(?:到|至)|提前(?:到|至)|(?:延期|顺延|调整|延后|延|挪)(?:到|至)", RegexOptions.CultureInvariant)]
    private static partial Regex RescheduleWords();
    [GeneratedRegex(@"^\s*(?:那|就|我)?\s*(?:改(?:到|为|成)|推迟(?:到|至)|提前(?:到|至)|(?:延期|顺延|调整|延后|延|挪)(?:到|至)|已经|已(?:发|完成|处理|提交|交付)|发完)", RegexOptions.CultureInvariant)]
    private static partial Regex OutcomeContinuation();
    [GeneratedRegex(@"决定(?:用|采用|先|由|暂|保留|不|改|选|做|定|在)|就这样定|确定(?:用|采用|为|先|由|在)|按这个方案|最终选|达成一致|一致同意|选定", RegexOptions.CultureInvariant)]
    private static partial Regex DecisionWords();
    [GeneratedRegex(@"^\s*(?:目前|现阶段|这次|我们)?\s*(?:尚未|还没|没有|仍未)(?:决定|确定|达成一致)", RegexOptions.CultureInvariant)]
    private static partial Regex PendingDecision();
    [GeneratedRegex(@"因为|原因|依据|考虑到|为了|由于|基于|权衡|所以|因此|出于|鉴于", RegexOptions.CultureInvariant)]
    private static partial Regex ReasonWords();
    [GeneratedRegex(@"^\s*(?:所以|因此|故而|基于这一点)", RegexOptions.CultureInvariant)]
    private static partial Regex ConsequenceStart();
    [GeneratedRegex(@"^\s*(?:因为|原因是|考虑到|这是因为|这么做是因为|这样做是因为|主要是因为|由于|理由是)", RegexOptions.CultureInvariant)]
    private static partial Regex ReasonStart();
    [GeneratedRegex(@"(?:撤回|撤销|废止|取消)(?:上次|上回|此前|之前|原定|原先).{1,36}|(?:上次|上回|此前|原先|原来|原定|原方案).{1,36}(?:改为|改用|改成|替换成|换成)|(?:决定|确定|一致同意)(?:改用|改为|撤回|废止)", RegexOptions.CultureInvariant)]
    private static partial Regex DecisionChange();
    [GeneratedRegex(@"(?:建议|考虑|希望|讨论是否|打算|计划|或许|拟|暂定).{0,12}(?:改为|改用|改成|撤回|废止)", RegexOptions.CultureInvariant)]
    private static partial Regex TentativeChange();
    [GeneratedRegex(@"(?:(?:撤回|撤销|废止|取消)(?:上次|上回|此前|之前)(?:定下的|决定采用的|定的|的)?|(?:上次|上回|此前|原先|原来)(?:用|采用|定为))(?<prior>[^，,。；;、！？?!]{3,40})(?=[，,。；;、！？?!])", RegexOptions.CultureInvariant)]
    private static partial Regex PriorDecisionName();
}

/// <summary>Public entry for the raw-speech commitment filter (used by tests and diagnostics).</summary>
public static class FollowUpSuggestionFilter
{
    public static bool IsSubstantive(string clause) => FollowUpEvidenceAnalysis.IsSubstantiveClause(clause);
}
