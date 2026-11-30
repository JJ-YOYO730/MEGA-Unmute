using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

public sealed partial class CompanionService
{
    private static readonly TimeSpan MemoryWindow = TimeSpan.FromDays(90);
    private const int MinimumExamples = 3;
    private static readonly Regex PreviousRescheduleStatement = new(
        @"^(.+)有 ([0-9]+) 项往后改(?:，其中 ([0-9]+) 项改到(周[日一二三四五六]))?$", RegexOptions.CultureInvariant);
    private static readonly (string Name, string[] Words)[] Categories =
    [
        ("验证", ["验证", "测试", "回归"]),
        ("评审", ["评审", "审核", "复核"]),
        ("接口", ["接口", "联调", "对接"]),
        ("文档", ["文档", "报告", "纪要", "清单"]),
        ("发布", ["发布", "部署", "交付"])
    ];

    public async Task<IReadOnlyList<CompanionHabit>> GetHabitsAsync(CancellationToken ct = default)
    {
        if (!ReadSettings().HabitsEnabled) return [];
        var center = await followUps.GetCenterAsync(ct).ConfigureAwait(false);
        if (center.Settings.SelfPersonId is null) return [];
        var meetings = await Task.Run(() => getSummaries(ct), ct).ConfigureAwait(false);
        return await CollectHabitsAsync(center, meetings, UtcNow, ct).ConfigureAwait(false);
    }

    public void DeleteHabit(string id, bool neverMention = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var self = followUps.ReadProfileIdentity().SelfPersonId;
        repository.Write(db =>
        {
            var last = db.CompanionMemoryDeletions(self).GetValueOrDefault(id);
            db.DeleteCompanionMemory(self, new(id, UtcNow, db.LastCompanionChangeId(), neverMention || last?.Never == true));
            db.StripCompanionHabits(self, id);
            return true;
        });
    }

    public void ClearMemories() => repository.Write(db =>
    {
        db.ClearCompanionMemories(new(UtcNow, db.LastCompanionChangeId()));
        return true;
    });

    public CompanionRescheduleSuggestion? GetRescheduleSuggestion(FollowUpTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        var context = followUps.ReadProfileIdentity();
        if (context.SelfPersonId != task.SelfPersonId) return null;
        var now = UtcNow;
        var zone = MeetingTime.GetTimeZone(context.TimeZoneId);
        return Read<CompanionRescheduleSuggestion?>(db =>
        {
            if (!(db.ReadCompanionSettings() ?? DefaultSettings).HabitsEnabled) return null;
            var tasks = followUps.ReadCompanionTasks(db, task.SelfPersonId);
            var history = db.CompanionHistory(task.SelfPersonId, now - MemoryWindow);
            var scope = HabitScope(db, task.SelfPersonId);
            var candidates = ReschedulePatterns(tasks, history, scope, zone, now);
            var ids = Scopes(task).Select(group => group.Id).ToArray();
            var match = ids.Select(id => candidates.FirstOrDefault(rule => rule.Habit.Id == id && rule.Weekday.HasValue))
                .FirstOrDefault(rule => rule is not null);
            if (match?.Weekday is not { } weekday) return null;
            var day = CompanionRules.Day(now, zone);
            var delta = ((int)weekday - (int)day.DayOfWeek + 7) % 7;
            var due = CompanionRules.At(day.AddDays(delta == 0 ? 7 : delta), context.DefaultDueTime, zone);
            return new($"这类跟进常改到{WeekdayLabel(weekday)}", due, match.Habit.Evidence) { Samples = match.Habit.Samples };
        }, () => null);
    }

    private async Task<IReadOnlyList<CompanionHabit>> CollectHabitsAsync(FollowUpCenter center,
        IReadOnlyList<MeetingSummary> summaries, DateTimeOffset now, CancellationToken ct)
    {
        if (center.Settings.SelfPersonId is not { } self || !center.Persons.Any(person => person.Id == self)) return [];
        var data = Read(db => (Enabled: (db.ReadCompanionSettings() ?? DefaultSettings).HabitsEnabled,
                History: db.CompanionHistory(self, now - MemoryWindow), Scope: HabitScope(db, self)),
            () => (Enabled: true, History: (IReadOnlyList<CompanionChange>)[], Scope: MemoryScope.Empty));
        if (!data.Enabled) return [];

        var zone = MeetingTime.GetTimeZone(center.Settings.TimeZoneId);
        var habits = ReschedulePatterns(center.Tasks, data.History, data.Scope, zone, now)
            .OrderByDescending(rule => rule.Habit.Samples.Count).ThenBy(rule => rule.Habit.Id, StringComparer.Ordinal)
            .Take(4).Select(rule => rule.Habit).ToList();
        var completed = CompletionHabit(center, data.History, data.Scope, zone, now);
        if (completed is not null) habits.Add(completed);
        var meetings = await MeetingHoursHabit(center, summaries, data.Scope, zone, now, ct).ConfigureAwait(false);
        if (meetings is not null) habits.Add(meetings);

        // A deletion can finish while solving the pattern from source rows.
        var stillAllowed = Read(db => (Enabled: (db.ReadCompanionSettings() ?? DefaultSettings).HabitsEnabled, Scope: HabitScope(db, self)),
            () => (Enabled: true, Scope: MemoryScope.Empty));
        if (!stillAllowed.Enabled || stillAllowed.Scope.Reset != data.Scope.Reset) return [];
        return habits.Where(habit => stillAllowed.Scope.Deletions.GetValueOrDefault(habit.Id)
            == data.Scope.Deletions.GetValueOrDefault(habit.Id)).ToArray();
    }

    private static IReadOnlyList<ReschedulePattern> ReschedulePatterns(IReadOnlyList<FollowUpTask> tasks,
        IReadOnlyList<CompanionChange> history, MemoryScope scope, TimeZoneInfo zone, DateTimeOffset now)
    {
        var byId = tasks.Where(task => task.Evidence.Any(CompanionRules.HasQuote)).ToDictionary(task => task.Id);
        var delayed = history.Where(change => change.Kind == CompanionChangeKind.Rescheduled && change.AtUtc <= now && byId.ContainsKey(change.TaskId))
            .DistinctBy(change => change.TaskId).Where(change => change.AfterDueUtc > change.BeforeDueUtc)
            .SelectMany(change => Scopes(byId[change.TaskId]).Select(group => (Change: change, Group: group)));
        var results = new List<ReschedulePattern>();
        foreach (var group in delayed.GroupBy(item => item.Group))
        {
            var gate = scope.HistoryGate(group.Key.Id);
            if (gate is null) continue;
            var examples = group.Select(item => item.Change).Where(change => change.Id > gate.Value)
                .DistinctBy(change => change.TaskId).ToArray();
            if (examples.Length < MinimumExamples) continue;
            var weekday = examples.GroupBy(change => CompanionRules.Day(change.AfterDueUtc!.Value, zone).DayOfWeek)
                .OrderByDescending(item => item.Count()).ThenBy(item => item.Key).First();
            var preferred = weekday.Count() * 3 >= examples.Length * 2 ? weekday.Key : (DayOfWeek?)null;
            var statement = RescheduleStatement(group.Key.Label, examples.Length, weekday.Count(),
                preferred is { } day ? WeekdayLabel(day) : null);
            var samples = examples.Select(change => HistoryFact(byId[change.TaskId], change, zone)).ToArray();
            results.Add(new(new(group.Key.Id, statement, samples), preferred));
        }
        return results;
    }

    private static string PresentHabitStatement(CompanionHabit habit)
    {
        if (!habit.Id.StartsWith("reschedule:", StringComparison.Ordinal)) return habit.Text;
        var match = PreviousRescheduleStatement.Match(habit.Text);
        if (!match.Success || !int.TryParse(match.Groups[2].Value, out var count)) return habit.Text;
        _ = int.TryParse(match.Groups[3].Value, out var sameDay);
        var scope = match.Groups[1].Value;
        if (scope.StartsWith("项目「", StringComparison.Ordinal)) scope += "的跟进";
        return RescheduleStatement(scope, count, sameDay, match.Groups[4].Success ? match.Groups[4].Value : null);
    }

    private static string RescheduleStatement(string scope, int count, int sameDay, string? weekday) =>
        weekday is null ? $"{scope}，你最近往后改了 {count} 项"
        : sameDay == count ? $"{scope}，你最近 {count} 次都改到了{weekday}"
        : $"{scope}，你最近往后改了 {count} 项，其中 {sameDay} 项改到了{weekday}";

    private static CompanionHabit? CompletionHabit(FollowUpCenter center, IReadOnlyList<CompanionChange> history,
        MemoryScope scope, TimeZoneInfo zone, DateTimeOffset now)
    {
        const string id = "completion:hours";
        if (scope.HistoryGate(id) is not { } gate) return null;
        var tasks = center.Tasks.Where(task => task.State is FollowUpTaskState.Completed or FollowUpTaskState.Archived
                && task.Evidence.Any(CompanionRules.HasQuote)).ToDictionary(task => task.Id);
        var completions = history.Where(change => change.Kind is CompanionChangeKind.Completed or CompanionChangeKind.Reopened
                && change.AtUtc <= now && change.Id > gate && tasks.ContainsKey(change.TaskId))
            .DistinctBy(change => change.TaskId).Where(change => change.Kind == CompanionChangeKind.Completed).ToArray();
        var peak = PeakHours(completions, change => change.AtUtc, zone);
        return peak is null ? null : new(id, $"最近 {completions.Length} 次完成跟进中，有 {peak.Count()} 次在 {HoursLabel(peak.Key)}",
            peak.Select(change => HistoryFact(tasks[change.TaskId], change, zone)).ToArray());
    }

    private async Task<CompanionHabit?> MeetingHoursHabit(FollowUpCenter center, IReadOnlyList<MeetingSummary> summaries,
        MemoryScope scope, TimeZoneInfo zone, DateTimeOffset now, CancellationToken ct)
    {
        const string id = "meeting:hours";
        if (scope.Deletions.GetValueOrDefault(id)?.Never == true || center.Settings.SelfPersonId is not { } self) return null;
        var cutoff = new[] { now - MemoryWindow, scope.Reset?.AtUtc, scope.Deletions.GetValueOrDefault(id)?.AtUtc }.Max();
        var candidates = summaries.Where(meeting => meeting.StartUtc > cutoff && meeting.StartUtc <= now)
            .OrderByDescending(meeting => meeting.StartUtc).ToArray();
        if (candidates.Length < MinimumExamples) return null;
        var sources = await followUps.LoadMeetingsAsync(candidates, ct).ConfigureAwait(false);
        var facts = sources.Select(source => CompanionRules.MeetingFact(source.Meeting,
                CompanionRules.Quotes(source.Source.Lines.Where(line => IsConfirmed(line, self)).Select(line => source.Cite(line))).Take(1).ToArray()))
            .Where(fact => fact.Evidence.Count > 0 && fact.TimeUtc.HasValue).ToArray();
        var peak = PeakHours(facts, fact => fact.TimeUtc!.Value, zone);
        return peak is null ? null : new(id, $"最近 {facts.Length} 场有本人发言记录的会议中，有 {peak.Count()} 场在 {HoursLabel(peak.Key)} 开始",
            peak.ToArray());
    }

    private static IGrouping<int, T>? PeakHours<T>(T[] values, Func<T, DateTimeOffset> time, TimeZoneInfo zone)
    {
        if (values.Length < MinimumExamples) return null;
        var peak = values.GroupBy(item => CompanionRules.Local(time(item), zone).Hour / 2 * 2)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key).First();
        return peak.Count() >= MinimumExamples && peak.Count() * 3 >= values.Length * 2 ? peak : null;
    }

    private static CompanionFact HistoryFact(FollowUpTask task, CompanionChange change, TimeZoneInfo zone)
    {
        var fact = CompanionRules.TaskFact(task, change.AtUtc);
        var detail = change.Kind == CompanionChangeKind.Rescheduled
            ? $"改期到 {CompanionRules.Local(change.AfterDueUtc!.Value, zone):M月d日 HH:mm}"
            : "已完成";
        return fact with
        {
            Id = "history:" + change.Id,
            Text = $"{fact.Text} · {detail}",
            ItemTitle = task.Title,
            RescheduledToUtc = change.Kind == CompanionChangeKind.Rescheduled ? change.AfterDueUtc : null
        };
    }

    private static IEnumerable<MemoryGroup> Scopes(FollowUpTask task)
    {
        MemoryGroup Group(string type, string name, string label) =>
            new("reschedule:" + type + ":" + FollowUpEvidenceAnalysis.StableId(FollowUpEvidenceAnalysis.Normalize(name)), label);
        if (!string.IsNullOrWhiteSpace(task.Project)) yield return Group("project", task.Project, $"项目「{task.Project}」的跟进");
        var peer = task.Direction == FollowUpDirection.Waiting ? task.Owner : task.Recipient;
        if (!string.IsNullOrWhiteSpace(peer) && !FollowUpEvidenceAnalysis.IsUnresolvedOwner(peer)
            && task.Evidence.Any(item => item.SourceAvailable && FollowUpEvidenceAnalysis.ContainsLiteral(item.OriginalText, peer)))
            yield return Group("person", peer, $"和{peer}有关的事");
        var category = Categories.FirstOrDefault(group => group.Words.Any(word => task.Title.Contains(word, StringComparison.Ordinal)));
        if (category.Name is not null) yield return Group("category", category.Name, $"「{category.Name}」类跟进");
    }

    private static string WeekdayLabel(DayOfWeek day) => "周" + "日一二三四五六"[(int)day];
    private static string HoursLabel(int hour) => $"{hour:D2}:00–{hour + 2:D2}:00";

    public Task<CompanionPersonMemory> GetPersonMemoryAsync(Guid personId, CancellationToken ct = default) =>
        Task.Run(() => GetPersonMemoryCoreAsync(personId, ct), ct);

    private async Task<CompanionPersonMemory> GetPersonMemoryCoreAsync(Guid personId, CancellationToken ct)
    {
        if (!ReadSettings().PersonMemoryEnabled) return CompanionPersonMemory.Empty(personId);
        var center = await followUps.GetCenterAsync(ct).ConfigureAwait(false);
        if (center.Settings.SelfPersonId is not { } self || self == personId
            || !center.Persons.Any(person => person.Id == self) || center.Persons.FirstOrDefault(person => person.Id == personId) is not { } peer)
            return CompanionPersonMemory.Empty(personId);
        var now = UtcNow;
        var scope = Read(db => HabitScope(db, self), () => MemoryScope.Empty);
        var prefix = PersonMemoryPrefix(personId);
        var cutoff = new[] { now - MemoryWindow, scope.Reset?.AtUtc, scope.Deletions.GetValueOrDefault(prefix)?.AtUtc }.Max();
        var summaries = await getSummaries(ct).ConfigureAwait(false);
        var candidates = summaries.Where(meeting => meeting.StartUtc > cutoff && meeting.StartUtc <= now)
            .OrderByDescending(meeting => meeting.StartUtc).ToArray();
        var sources = await followUps.LoadMeetingsAsync(candidates, ct).ConfigureAwait(false);
        var shared = sources.Select(source => (Source: source, Attendance: Attendance(source, self, peer.Id)))
            .Where(item => item.Attendance.Length == 2).ToArray();

        var current = Read(db => (Enabled: (db.ReadCompanionSettings() ?? DefaultSettings).PersonMemoryEnabled, Scope: HabitScope(db, self)),
            () => (Enabled: true, Scope: MemoryScope.Empty));
        if (!current.Enabled || current.Scope.Reset != scope.Reset
            || current.Scope.Deletions.GetValueOrDefault(prefix) != scope.Deletions.GetValueOrDefault(prefix))
            return CompanionPersonMemory.Empty(personId);
        bool Include(CompanionFact fact) => !current.Scope.Deletions.ContainsKey(prefix + fact.Id);

        var meetings = shared.Select(item => CompanionRules.MeetingFact(item.Source.Meeting, item.Attendance))
            .Where(Include).ToArray();
        var tasks = center.Tasks.Where(task => task.State is FollowUpTaskState.Open or FollowUpTaskState.Completed or FollowUpTaskState.Archived)
            .Where(task => task.Evidence.Any(item => CompanionRules.HasQuote(item) && (item.SpokenAt ?? item.MeetingStartUtc) > cutoff))
            .OrderByDescending(task => task.UpdatedAtUtc).ToArray();
        var profile = center.Persons.First(person => person.Id == self);
        var fromYou = tasks.Where(task => task.Direction == FollowUpDirection.Promised && IsAddressedTo(task, peer, center.Persons))
            .Select(task => CompanionRules.TaskFact(task)).Where(Include).ToArray();
        var fromThem = tasks.Where(task => task.Direction == FollowUpDirection.Waiting && IsOwnedBy(task, peer, sources, center.Persons)
                && IsAddressedTo(task, profile, center.Persons))
            .Select(task => CompanionRules.TaskFact(task)).Where(Include).ToArray();
        var topics = shared.SelectMany(item => TopicMentions(item.Source))
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .Select(group => group.DistinctBy(item => item.Fact.MeetingId).Select(item => item.Fact).ToArray())
            .Where(items => items.Length >= 2)
            .OrderByDescending(items => items.Length).ThenByDescending(items => items[0].TimeUtc)
            .Select(items => items[0] with
            {
                Text = $"{items[0].Text} · {items.Length} 场",
                Evidence = CompanionRules.Quotes(items.SelectMany(item => item.Evidence))
            })
            .Where(Include).ToArray();
        return new(personId, meetings, fromThem, fromYou, topics, meetings.FirstOrDefault());
    }

    public void DeletePersonMemory(Guid personId) => DeletePersonMemoryByKey(personId, "");

    public void DeletePersonMemoryFact(Guid personId, string factId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(factId);
        DeletePersonMemoryByKey(personId, factId);
    }

    private void DeletePersonMemoryByKey(Guid personId, string suffix)
    {
        var self = followUps.ReadProfileIdentity().SelfPersonId;
        repository.Write(db =>
        {
            db.DeleteCompanionMemory(self, new(PersonMemoryPrefix(personId) + suffix, UtcNow, db.LastCompanionChangeId(), suffix.Length > 0));
            return true;
        });
    }

    private static string PersonMemoryPrefix(Guid id) => "person:" + id.ToString("N") + ":";

    private static FollowUpEvidence[] Attendance(FollowUpMeetingEvidence source, Guid self, Guid peer) =>
        CompanionRules.Quotes(new[] { self, peer }.SelectMany(person => source.Source.Lines
            .Where(line => IsConfirmed(line, person)).Select(line => source.Cite(line)).Where(CompanionRules.HasQuote).Take(1)));

    private static bool IsConfirmed(MeetingLine line, Guid person) =>
        FollowUpEvidenceAnalysis.IsManual(line) && FollowUpEvidenceAnalysis.PersonOf(line) == person;

    private static bool IsAddressedTo(FollowUpTask task, PersonProfile person, IReadOnlyList<PersonProfile> people) =>
        FollowUpEvidenceAnalysis.ParsePerson(task.RecipientIdentity) == person.Id
        || NameMatch(task.Recipient, person, people) && task.Evidence.Any(item => item.SourceAvailable
            && FollowUpEvidenceAnalysis.ContainsLiteral(item.OriginalText, person.Name));

    private static bool IsOwnedBy(FollowUpTask task, PersonProfile person, IReadOnlyList<FollowUpMeetingEvidence> sources,
        IReadOnlyList<PersonProfile> people) => FollowUpEvidenceAnalysis.ParsePerson(task.OwnerIdentity) == person.Id
        || NameMatch(task.Owner, person, people) && task.Evidence.Any(item => item.SourceAvailable
            && (FollowUpEvidenceAnalysis.ContainsLiteral(item.OriginalText, person.Name)
                || sources.FirstOrDefault(source => source.Meeting.Id == item.MeetingId)?.Resolve([item.LineId]).Any(line => IsConfirmed(line, person.Id)) == true));

    private static bool NameMatch(string? role, PersonProfile person, IReadOnlyList<PersonProfile> people)
    {
        if (string.IsNullOrWhiteSpace(role)) return false;
        var name = FollowUpEvidenceAnalysis.Normalize(person.Name);
        return FollowUpEvidenceAnalysis.Normalize(role) == name
            && people.Count(candidate => FollowUpEvidenceAnalysis.Normalize(candidate.Name) == name) == 1;
    }

    private static IEnumerable<(string Key, CompanionFact Fact)> TopicMentions(FollowUpMeetingEvidence source)
    {
        if (source.Version is not { } version || source.Provisional) yield break;
        var points = version.Artifact.Auxiliary.Highlights.Select(point => (Text: point.Text,
            Evidence: CompanionRules.Quotes(source.Resolve(point.LineIds).Select(line => source.Cite(line))))).ToArray();
        var title = version.Artifact.Auxiliary.Title;
        var titleKey = TopicKey(title);
        var titleEvidence = CompanionRules.Quotes(source.Source.Lines.Where(line => FollowUpEvidenceAnalysis.ContainsAnchor(source.Original(line), titleKey))
            .Take(2).Select(line => source.Cite(line)));
        foreach (var (titleText, quotes) in points.Prepend((title, titleEvidence)))
        {
            var key = TopicKey(titleText);
            if (key.Length < 3 || quotes.Length == 0) continue;
            yield return (key, new("topic:" + FollowUpEvidenceAnalysis.StableId(key), titleText, source.Meeting.StartUtc, source.Meeting.Id, quotes));
        }
    }

    private static string TopicKey(string text) =>
        FollowUpEvidenceAnalysis.Normalize(Regex.Replace(text, @"20[0-9]{2}[-/年]?[0-9]{0,2}[-/月]?[0-9]{0,2}日?|^关于|讨论$|会议纪要$|项目周会$", ""));

    private static MemoryScope HabitScope(FollowUpRepository.Session db, Guid? self) =>
        new(db.ReadCompanionMemoryReset(), db.CompanionMemoryDeletions(self));

    private sealed record MemoryScope(CompanionMemoryReset? Reset, IReadOnlyDictionary<string, CompanionMemoryDeletion> Deletions)
    {
        internal static readonly MemoryScope Empty = new(null, new Dictionary<string, CompanionMemoryDeletion>());
        internal long? HistoryGate(string id)
        {
            var removal = Deletions.GetValueOrDefault(id);
            return removal?.Never == true ? null : Math.Max(Reset?.LastChangeId ?? 0, removal?.LastChangeId ?? 0);
        }
    }
    private sealed record MemoryGroup(string Id, string Label);
    private sealed record ReschedulePattern(CompanionHabit Habit, DayOfWeek? Weekday);
}
