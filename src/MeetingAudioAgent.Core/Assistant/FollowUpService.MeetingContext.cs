using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

public sealed partial class FollowUpService
{
    public async Task LinkMeetingAsync(Guid meetingId, string? project, CancellationToken ct = default)
    {
        var summaries = await getSummaries(ct).ConfigureAwait(false);
        if (!summaries.Any(meeting => meeting.Id == meetingId)) throw new KeyNotFoundException("未找到要关联的会议。");
        var label = string.IsNullOrWhiteSpace(project) ? null : RequiredText(project, "请填写项目名称。", 120);
        Write(ct, db => db.LinkProject(meetingId, label));
    }

    public async Task<FollowUpSchedule> SaveScheduleAsync(FollowUpSchedule schedule, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var title = RequiredText(schedule.Title, "请填写会议名称。", 240);
        var project = string.IsNullOrWhiteSpace(schedule.Project) ? null : RequiredText(schedule.Project, "请填写项目名称。", 120);
        if (schedule.PriorMeetingId is { } prior)
        {
            var summaries = await getSummaries(ct).ConfigureAwait(false);
            var previous = summaries.FirstOrDefault(meeting => meeting.Id == prior) ?? throw new KeyNotFoundException("未找到要关联的上次会议。");
            if (previous.StartUtc is { } start && start >= schedule.StartsUtc)
                throw new ArgumentException("关联会议须早于预定会面时间。");
        }
        var saved = schedule with { Id = schedule.Id == Guid.Empty ? Guid.NewGuid() : schedule.Id, Title = title,
            StartsUtc = schedule.StartsUtc.ToUniversalTime(), Project = project };
        Write(ct, db =>
        {
            if (saved.PriorMeetingId is { } id && saved.Project is { } name && db.Projects().GetValueOrDefault(id) is { } oldProject
                && !ProjectEquals(oldProject, name)) throw new ArgumentException("所选上次会议与项目关联不一致。");
            saved = saved with { OwnerPersonId = db.Schedule(saved.Id) is { } previous
                ? previous.OwnerPersonId ?? (db.Settings() ?? defaults).SelfPersonId
                : (db.Settings() ?? defaults).SelfPersonId };
            db.SaveSchedule(saved);
        });
        return saved;
    }

    public Task RemoveScheduleAsync(Guid scheduleId, CancellationToken ct = default)
    {
        Write(ct, db => db.RemoveSchedule(scheduleId));
        return Task.CompletedTask;
    }

    public Task<FollowUpPreparation> PrepareAsync(Guid scheduleId, CancellationToken ct = default) =>
        Task.Run(() => PrepareCoreAsync(scheduleId, ct), ct);

    private async Task<FollowUpPreparation> PrepareCoreAsync(Guid scheduleId, CancellationToken ct)
    {
        var (schedule, projects, profile, tasks, updates) = repository.Read(db =>
        {
            var selected = (db.Settings() ?? defaults).SelfPersonId;
            return (db.Schedule(scheduleId), db.Projects(), selected, selected is { } id ? db.Tasks(id) : [],
                selected is { } profileId ? db.Updates(profileId) : []);
        }, () => (null, EmptyProjects(), null, [], []));
        if (schedule is null) throw new KeyNotFoundException("未找到这项会前安排。");
        var summaries = await getSummaries(ct).ConfigureAwait(false);
        var project = schedule.Project;
        MeetingSummary? prior = null;
        if (schedule.PriorMeetingId is { } priorId)
        {
            var priorProject = projects.GetValueOrDefault(priorId);
            if (priorProject is null || project is null || ProjectEquals(priorProject, project))
                prior = summaries.FirstOrDefault(meeting => meeting.Id == priorId && (meeting.StartUtc is null || meeting.StartUtc < schedule.StartsUtc));
            project ??= priorProject;
        }
        else if (project is not null)
        {
            prior = summaries.Where(meeting => meeting.StartUtc is { } start && start < schedule.StartsUtc
                && ProjectEquals(projects.GetValueOrDefault(meeting.Id), project) && meeting.IsComplete)
                .OrderByDescending(meeting => meeting.StartUtc).FirstOrDefault();
        }

        var previous = prior is null ? null : (await LoadMeetingsAsync([prior], ct).ConfigureAwait(false)).FirstOrDefault();
        var decisions = previous is null ? [] : FollowUpEvidenceAnalysis.Decisions(previous).Take(8).ToArray();
        var people = await voice.GetPersonsAsync(ct).ConfigureAwait(false);
        var eligibleIds = summaries.Where(meeting => meeting.StartUtc is { } start && start < schedule.StartsUtc).Select(meeting => meeting.Id).ToHashSet();
        if (prior is not null) eligibleIds.Add(prior.Id);
        var scoped = profile is null || !people.Any(person => person.Id == profile) ? [] : tasks.Select(task => WithProject(task, projects))
            .Where(task => task.Evidence.Count > 0 && eligibleIds.Contains(task.Evidence[0].MeetingId)
                && (task.Evidence[0].MeetingId == prior?.Id || ProjectEquals(task.Project, project))).ToArray();
        var open = scoped.Where(task => task.State == FollowUpTaskState.Open)
            .OrderBy(task => task.DueUtc is null).ThenBy(task => task.DueUtc).ToArray();
        var scopedIds = scoped.Select(task => task.Id).ToHashSet();
        var changes = updates.Where(update => update.Applied && scopedIds.Contains(update.TaskId) && update.Evidence.Count > 0
               && update.Evidence.All(item => (item.SpokenAt ?? item.MeetingStartUtc) < schedule.StartsUtc
                   && (item.MeetingId == prior?.Id || ProjectEquals(projects.GetValueOrDefault(item.MeetingId), project))))
            .OrderByDescending(update => update.Evidence[0].SpokenAt ?? update.Evidence[0].MeetingStartUtc).Take(8).ToArray();
        var evidenceIds = open.SelectMany(task => task.Evidence).Concat(changes.SelectMany(update => update.Evidence)).Select(item => item.MeetingId).ToHashSet();
        if (prior is not null) evidenceIds.Remove(prior.Id);
        var related = await LoadMeetingsAsync(summaries.Where(meeting => evidenceIds.Contains(meeting.Id)).ToArray(), ct).ConfigureAwait(false);
        var visible = VisibleLines(previous is null ? related : related.Append(previous));
        var deleted = DeletedMeetingIds();
        open = open.Select(task => task with { Evidence = WithVisibility(task.Evidence, visible, deleted) }).ToArray();
        var decisionChanges = await ReadDecisionChangesAsync(summaries, projects, project, schedule.StartsUtc, previous, ct).ConfigureAwait(false);
        var note = previous is null ? "关联范围内没有可核对的上次会议。"
            : decisions.Length == 0 ? "上次会议未找到可以定位到原话的决策。"
            : previous.Provisional ? "以下原话来自临时结果或已变化的会议原文，请查看上下文。" : null;
        return new(schedule, decisions, open, note)
        {
            Changes = decisionChanges.Concat(changes.Select(update => new FollowUpInsight(update.Title + (update.Kind == FollowUpUpdateKind.Complete
                    ? "（已确认完成）" : "（已确认改期）"), WithVisibility(update.Evidence, visible, deleted).Where(item => item.SourceAvailable).ToArray()))
                .Where(change => change.Evidence.Count > 0)).Take(8).ToArray()
        };
    }

    private async Task<IReadOnlyList<FollowUpInsight>> ReadDecisionChangesAsync(IReadOnlyList<MeetingSummary> meetings,
        IReadOnlyDictionary<Guid, string> projects, string? project, DateTimeOffset scheduled, FollowUpMeetingEvidence? loaded, CancellationToken ct)
    {
        if (project is null) return [];
        var preceding = meetings.Where(meeting => meeting.IsComplete && meeting.StartUtc is { } start && start < scheduled
                && ProjectEquals(projects.GetValueOrDefault(meeting.Id), project))
            .OrderByDescending(meeting => meeting.StartUtc).Take(3).ToArray();
        if (preceding.Length < 2 || preceding[0].StartUtc == preceding[1].StartUtc) return [];
        var priorIsUnambiguous = preceding.Length < 3 || preceding[1].StartUtc != preceding[2].StartUtc;
        var required = preceding.Take(priorIsUnambiguous ? 2 : 1).Where(meeting => meeting.Id != loaded?.Meeting.Id).ToArray();
        var sources = await LoadMeetingsAsync(required, ct).ConfigureAwait(false);
        var latest = loaded?.Meeting.Id == preceding[0].Id ? loaded : sources.FirstOrDefault(source => source.Meeting.Id == preceding[0].Id);
        var earlier = !priorIsUnambiguous ? null : loaded?.Meeting.Id == preceding[1].Id ? loaded : sources.FirstOrDefault(source => source.Meeting.Id == preceding[1].Id);
        return latest is null ? [] : FollowUpEvidenceAnalysis.DecisionChanges(latest, earlier);
    }

    public async Task<FollowUpAnswer> AskAsync(string question, Guid? meetingId = null, string? project = null, CancellationToken ct = default) =>
        (await StableAnswerAsync(question, meetingId, project, ct).ConfigureAwait(false)).Answer;

    private Dictionary<Guid, string> LiveSourceRevisions() => lookupStore is not null && File.Exists(lookupStore.Paths.DatabasePath)
        ? lookupStore.ReadSourceRevisions() : new();

    private async Task<Dictionary<Guid, string>?> PrepareSourcesAsync(CancellationToken ct) =>
        prepareEvidence is null ? LiveSourceRevisions() : await prepareEvidence(ct).ConfigureAwait(false);

    private static readonly FollowUpAnswer UpdatingAnswer = new("会议正在更新，请稍后重新查询。", []);
    private readonly Func<Dictionary<Guid, string>>? readMeetingRowVersions;
    private readonly record struct QuestionVersion(string? Recording, string? Transcript, Guid? Minutes,
        string? Presentation, string? Project);
    private sealed record CheckedAnswer(FollowUpAnswer Answer, Func<bool> StillCurrent,
        IReadOnlyDictionary<Guid, QuestionVersion>? Versions = null);

    private Task<CheckedAnswer> StableAnswerAsync(string question, Guid? meetingId, string? project, CancellationToken ct,
        bool forText = false) =>
        Task.Run(async () =>
        {
            question = RequiredText(question, "请填写要查询的会议问题。", 1000);
            // Exclusion edits by other writers can precede the next change notification.
            // Compare the committed recording stamps before admitting a cache hit, at
            // the end of the read and again before using evidence outside this process.
            for (var retry = 0; retry < 2; retry++)
            {
                var before = await PrepareSourcesAsync(ct).ConfigureAwait(false);
                if (before is null) continue;
                var revision = Volatile.Read(ref sourceCacheRevision);
                var rows = forText ? readMeetingRowVersions?.Invoke() : null;
                var summaries = await getSummaries(ct).ConfigureAwait(false);
                var projects = repository.Read(db => db.Projects(), EmptyProjects);
                var answer = await AskCoreAsync(question, meetingId, project, before, summaries, projects, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var ids = answer.Findings.SelectMany(f => f.Evidence).Select(e => e.MeetingId).Distinct().ToArray();
                // A persisted title or project can change before a cache notification.
                // Keep the live visibility and notification check last, just before sending.
                bool Current() => (!forText || SameRevisions(projects, repository.Read(db => db.Projects(), EmptyProjects))
                        && (rows is null || SameRevisions(rows, readMeetingRowVersions!())))
                    && IsEvidenceCurrent(before, revision, ids);
                if (!Current()) continue;
                if (!forText) return new CheckedAnswer(answer, Current);
                var relevant = ids.ToHashSet();
                var versions = summaries.Where(summary => relevant.Contains(summary.Id)).ToDictionary(summary => summary.Id,
                    summary => new QuestionVersion(before.GetValueOrDefault(summary.Id), summary.SourceInputVersion,
                        summary.CurrentVersionId, summary.MinutesPresentationVersion, projects.GetValueOrDefault(summary.Id)));
                return new CheckedAnswer(answer, Current, versions);
            }
            return new CheckedAnswer(UpdatingAnswer, () => false);
        }, ct);

    private async Task<FollowUpAnswer> AskCoreAsync(string question, Guid? meetingId, string? project, Dictionary<Guid, string> stamps,
        IReadOnlyList<MeetingSummary> summaries, IReadOnlyDictionary<Guid, string> projects, CancellationToken ct)
    {
        var selected = meetingId is { } id ? summaries.FirstOrDefault(meeting => meeting.Id == id) : null;
        if (meetingId is not null && selected is null) return new("所选会议当前不可用。", []);
        var timeline = WantsTimeline(question);
        var previous = !timeline && Regex.IsMatch(question, "上次|上一场|上一次|前一次|上回");
        var reason = Regex.IsMatch(question, "为什么|为何|什么原因|依据|理由");
        var decision = reason || Regex.IsMatch(question, "怎么定|这么定|如何定|定了什么|决定|结论|方案|共识");
        project = string.IsNullOrWhiteSpace(project) ? null : project.Trim();
        if (project is null && meetingId is null)
        {
            var mentioned = projects.Values.Distinct(StringComparer.OrdinalIgnoreCase).Where(value => value.Length >= 2
                && question.Contains(value, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (mentioned.Length == 1) project = mentioned[0];
        }
        var selectedProject = selected is null ? null : projects.GetValueOrDefault(selected.Id);
        if (selected is not null && project is not null && !ProjectEquals(selectedProject, project))
            return new("所选会议与项目关联不一致，请调整查询范围。", []);
        if (previous && selected is null && project is null)
            return new("请选择会议或项目，以定位要查询的上次讨论。", []);

        IEnumerable<MeetingSummary> scope = summaries;
        if (project is not null) scope = scope.Where(meeting => ProjectEquals(projects.GetValueOrDefault(meeting.Id), project));
        if (previous && project is not null)
        {
            if (selected is not null && selected.StartUtc is null) return new("所选会议的开始时间待确认，无法确定同项目的上次会议。", []);
            var before = selected?.StartUtc ?? UtcNow;
            var earlier = scope.Where(meeting => meeting.StartUtc is { } start && start < before && meeting.IsComplete)
                .OrderByDescending(meeting => meeting.StartUtc).Take(2).ToArray();
            if (earlier.Length == 2 && earlier[0].StartUtc == earlier[1].StartUtc)
                return new("项目有多场开始时间相同的近期会议，请选择具体会议。", []);
            scope = earlier.Take(1);
        }
        else if (selected is not null) scope = scope.Where(meeting => meeting.Id == selected.Id);

        var scoped = scope.OrderByDescending(item => item.StartUtc).ToArray();
        if (scoped.Length == 0) return new("所选范围未找到可查询的会议。", []);
        if (WantsOpenPromises(question)) return await OpenPromisesAsync(question, project, scoped, ct).ConfigureAwait(false);
        var query = LookupTerms(question, project, timeline);
        var matcher = new LookupMatcher(query);
        if (!decision && !timeline && matcher.Length != 0)
            return await FindQuotesAsync(scoped, matcher, false, stamps, ct).ConfigureAwait(false);
        if (timeline && matcher.Length != 0 && scoped.Length > 6 && lookupStore is not null
            && readImportedRevisions is not null && File.Exists(lookupStore.Paths.DatabasePath))
        {
            // A decision can use a term absent from its quotes. Only prune meetings
            // with neither a usable decision nor an original/edited transcript hit.
            var candidates = scoped.Where(m => !m.MayHaveDecisionEvidence).Select(m => m.Id);
            var bounds = lookupStore.ReadLookupBounds(candidates, readImportedRevisions(),
                matcher.Score, matcher.Maximum, ct);
            scoped = scoped.Where(m => !bounds.TryGetValue(m.Id, out var score) || score > 0).ToArray();
            if (scoped.Length == 0) return DecisionTimeline([], matcher, project, ct);
        }
        var sources = await LoadMeetingsAsync(scoped, ct, stamps).ConfigureAwait(false);
        if (sources.Count == 0) return new("所选范围未找到可查询的会议。", []);
        if (timeline) return DecisionTimeline(sources, matcher, project, ct);
        if (decision)
        {
            var possible = sources.SelectMany(source => FollowUpEvidenceAnalysis.Decisions(source)
                .Select(point => (Point: point, Revisions: source.DecisionCorrections(point))));
            var matches = possible.Where(item => query.Length == 0 || matcher.Score(item.Point.Text
                    + string.Join("", item.Point.Evidence.Select(e => e.OriginalText))) > 0
                    || item.Revisions.Length > 0 && matcher.Score(item.Revisions) > 0)
                .Select(item => item.Revisions.Length == 0 ? item.Point
                    : item.Point with { Text = "待核对 · 修订稿  " + item.Revisions, MatchedCorrection = true }).ToArray();
            if (reason)
            {
                var explained = matches.Where(point => point.Evidence.Any(evidence => FollowUpEvidenceAnalysis.IsReason(evidence.OriginalText))).Take(5).ToArray();
                if (explained.Length > 0) return new("找到包含决策依据的原话。", explained);
                if (matches.Length > 0) return new("找到相关决策，所引原话未说明理由。", matches.Take(5).ToArray());
            }
            else if (matches.Length > 0) return new("找到有原文出处的决策。", matches.Take(5).ToArray());
        }

        if (query.Length == 0) return new(reason ? "所选范围没有可核对的决策依据。" : "请补充要查找的议题或关键词。", []);
        return await FindQuotesAsync(scoped, matcher, reason, stamps, ct).ConfigureAwait(false);
    }

    private static string LookupTerms(string question, string? project, bool timeline)
    {
        var content = project is null ? question : question.Replace(project, "", StringComparison.OrdinalIgnoreCase);
        if (timeline) content = TimelinePrompt().Replace(content, "");
        content = Regex.Replace(content,
            "请问|帮我查一下|帮我看下|这次|上次|上一场|上一次|前一次|上回|我们|为什么|什么原因|是怎么|这么定|这样定|如何定|怎么定的?|依据是|理由是|为何|谁负责|谁来|定了什么|说了什么|提到过|提到了|怎么样|是什么|什么|有没有|已不已经|这个|会议|纪要|结论|决定|的?(?:吗|呢|么)$", "");
        return FollowUpEvidenceAnalysis.Normalize(content).Trim('的', '是', '要');
    }

    private long sourceCacheRevision;
    /// <summary>Forget loaded meetings when minutes, transcripts or people change.</summary>
    internal void ClearSourceCache()
    {
        lock (sourceCacheGate)
        {
            Interlocked.Increment(ref sourceCacheRevision);
            Volatile.Write(ref lastVisible, null);
            sourceCache.Clear();
            recentSources.Clear();
            cachedWeight = 0;
        }
    }

    private static string SourceKey(MeetingSummary summary) => string.Join("|", summary.CurrentVersionId, summary.CandidateVersionId,
        summary.Status, summary.IsComplete, summary.IsProvisionalMinutes, summary.DurationMs, summary.StartUtc?.UtcTicks, summary.SourceInputVersion, summary.MinutesPresentationVersion, summary.Title);

    internal async Task<IReadOnlyList<FollowUpMeetingEvidence>> LoadMeetingsAsync(IReadOnlyList<MeetingSummary> summaries, CancellationToken ct,
        Dictionary<Guid, string>? stamps = null)
    {
        if (summaries.Count == 0) return [];
        stamps ??= await PrepareSourcesAsync(ct).ConfigureAwait(false)
            ?? await PrepareSourcesAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(UpdatingAnswer.Answer);
        var removed = deletedMeetings();
        var revision = Volatile.Read(ref sourceCacheRevision);
        var data = new List<FollowUpMeetingEvidence>(summaries.Count);
        foreach (var summary in summaries)
        {
            ct.ThrowIfCancellationRequested();
            if (removed.Contains(summary.Id)) continue;
            var key = string.Concat(stamps.GetValueOrDefault(summary.Id), "|", SourceKey(summary));
            if (CachedEvidence(summary.Id, key) is { } cached) { data.Add(cached); continue; }
            MeetingDetail detail;
            try { detail = await getMeeting(summary.Id, ct).ConfigureAwait(false); }
            catch (KeyNotFoundException) { continue; }
            var evidence = new FollowUpMeetingEvidence(detail, getOriginals(summary.Id));
            // A batch analysis can touch the entire archive. Keep the interactive working
            // set instead of evicting it one meeting at a time for a single bulk read.
            if (summaries.Count <= CacheMeetingLimit && SourceKey(detail.Meeting) == SourceKey(summary))
                CacheEvidence(summary.Id, key, evidence, revision);
            data.Add(evidence);
        }
        return data;
    }

    private static void ReconcileSuggestions(FollowUpRepository.Session db, Guid profileId,
        IReadOnlyList<FollowUpTask> proposedTasks, IReadOnlyList<FollowUpUpdate> proposedUpdates,
        IReadOnlyDictionary<Guid, HashSet<string>> visible, IReadOnlySet<Guid> removed)
    {
        var savedTasks = db.Tasks(profileId);
        var active = savedTasks.Where(task => task.State == FollowUpTaskState.Open).ToDictionary(task => task.Id);
        var accepted = savedTasks.Where(task => task.State is FollowUpTaskState.Open or FollowUpTaskState.Completed or FollowUpTaskState.Archived).ToArray();
        var projects = db.Projects();
        var existing = savedTasks.ToLookup(task => task.Evidence.FirstOrDefault()?.MeetingId);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var proposals = proposedTasks.Where(candidate => !CoveredByAcceptedTask(candidate, accepted, proposedUpdates, projects));
        foreach (var group in proposals.GroupBy(task => task.Evidence[0].MeetingId))
        {
            var reviewed = existing[group.Key].Where(task => task.State != FollowUpTaskState.Suggested).ToArray();
            var before = existing[group.Key].Where(task => !task.CompanionQuestionCandidate).ToArray();
            var candidates = FollowUpEvidenceAnalysis.DistinctSuggestions(group);
            var incoming = candidates.Where(task => !reviewed.Any(saved => FollowUpEvidenceAnalysis.SameSourceAction(saved, task))).ToArray();
            var matches = new Dictionary<string, FollowUpTask>();
            foreach (var task in incoming)
                if (before.FirstOrDefault(saved => saved.Id == task.Id) is { } exact && seen.Add(exact.Id)) matches.Add(task.Id, exact);
            foreach (var task in incoming.Where(task => !matches.ContainsKey(task.Id)))
            {
                var matchingSource = before.Where(saved => !seen.Contains(saved.Id) && FollowUpEvidenceAnalysis.SameSourceAction(saved, task)
                        && candidates.Count(other => FollowUpEvidenceAnalysis.SameSourceAction(saved, other)) == 1)
                    .OrderByDescending(saved => saved.IsCurrent).FirstOrDefault();
                if (matchingSource is not null && seen.Add(matchingSource.Id)) matches.Add(task.Id, matchingSource);
            }
            var visibleInMeeting = visible[group.Key];
            foreach (var task in incoming.Where(task => !matches.ContainsKey(task.Id)))
            {
                // Use the old same-title fallback when the prior original lines have been replaced.
                var canonical = before.Where(saved => !seen.Contains(saved.Id) && FollowUpEvidenceAnalysis.SameAction(saved, task)
                    && CompatibleRoles(saved, task) && !saved.Evidence.Any(item => item.MeetingId == group.Key && visibleInMeeting.Contains(item.LineId))).ToArray();
                if (canonical.Length == 1 && candidates.Count(other => FollowUpEvidenceAnalysis.SameAction(other, task) && CompatibleRoles(other, task)) == 1
                    && seen.Add(canonical[0].Id)) matches.Add(task.Id, canonical[0]);
            }
            foreach (var task in incoming.Where(task => !matches.ContainsKey(task.Id)))
            {
                var overlapping = before.Where(saved => !seen.Contains(saved.Id)
                    && FollowUpEvidenceAnalysis.CanReconcileRewordedAction(saved, task)).ToArray();
                if (overlapping.Length == 1 && candidates.Count(other => FollowUpEvidenceAnalysis.ShareOriginalUtterance(overlapping[0], other)) == 1
                    && seen.Add(overlapping[0].Id)) matches.Add(task.Id, overlapping[0]);
            }
            foreach (var task in incoming)
            {
                if (!matches.TryGetValue(task.Id, out var saved)) { db.SaveTask(task); seen.Add(task.Id); continue; }
                if (saved.State != FollowUpTaskState.Suggested) continue;
                var updated = task with { Id = saved.Id, UpdatedAtUtc = saved.UpdatedAtUtc, Activities = saved.Activities };
                if (updated with { Evidence = saved.Evidence } != saved || !updated.Evidence.SequenceEqual(saved.Evidence))
                    db.SaveTask(updated with { UpdatedAtUtc = task.UpdatedAtUtc });
            }
        }
        foreach (var old in savedTasks.Where(task => task.State == FollowUpTaskState.Suggested && task.IsCurrent
                   && !task.CompanionQuestionCandidate && !seen.Contains(task.Id)
                   && !task.Evidence.Any(item => removed.Contains(item.MeetingId))))
            db.SaveTask(old with { IsCurrent = false });

        var updates = db.Updates(profileId).ToDictionary(update => update.Id);
        var seenUpdates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var update in proposedUpdates)
        {
            if (!active.TryGetValue(update.TaskId, out var task) || task.DueUtc != update.ExpectedDueUtc) continue;
            seenUpdates.Add(update.Id);
            if (!updates.TryGetValue(update.Id, out var old)) db.SaveUpdate(update);
            else if (!old.Reviewed && (update with { Evidence = old.Evidence } != old || !update.Evidence.SequenceEqual(old.Evidence)))
                db.SaveUpdate(update);
        }
        foreach (var old in updates.Values.Where(update => !update.Reviewed && update.IsCurrent && !seenUpdates.Contains(update.Id)
            && !update.Evidence.Any(item => removed.Contains(item.MeetingId))))
            db.SaveUpdate(old with { IsCurrent = false });
    }

    private static bool CoveredByAcceptedTask(FollowUpTask candidate, IEnumerable<FollowUpTask> accepted,
        IReadOnlyList<FollowUpUpdate> updates, IReadOnlyDictionary<Guid, string> projects)
    {
        var meetingId = candidate.Evidence[0].MeetingId;
        var project = projects.GetValueOrDefault(meetingId);
        if (project is null) return false;
        var anchor = FollowUpEvidenceAnalysis.ActionAnchor(candidate.SourceAction ?? candidate.Title);
        var same = accepted.Where(task => task.Evidence.Count > 0 && task.Evidence[0].MeetingId != meetingId
            && ProjectEquals(projects.GetValueOrDefault(task.Evidence[0].MeetingId), project)
            && CompatibleRoles(task, candidate) && (FollowUpEvidenceAnalysis.SameAction(task, candidate)
                || anchor.Length >= 4 && FollowUpEvidenceAnalysis.ActionAnchor(task.SourceAction ?? task.Title) == anchor));
        bool CandidateCites(FollowUpEvidence evidence) => candidate.Evidence.Any(source => source.MeetingId == evidence.MeetingId && source.LineId == evidence.LineId);
        return same.Any(task => task.Evidence.Any(evidence => evidence.MeetingId == meetingId && CandidateCites(evidence))
            || updates.Any(update => update.TaskId == task.Id && update.Evidence.Any(CandidateCites))
            || task.State == FollowUpTaskState.Open && candidate.ProposedDeadline?.DueUtc is { } proposed && proposed == task.DueUtc);
    }

    private static bool CompatibleRoles(FollowUpTask a, FollowUpTask b) => (a.Direction == b.Direction || a.Direction is null || b.Direction is null)
        && (a.OwnerIdentity is null || b.OwnerIdentity is null || a.OwnerIdentity == b.OwnerIdentity)
        && (a.Recipient is null || b.Recipient is null || string.Equals(a.Recipient, b.Recipient, StringComparison.OrdinalIgnoreCase));

    private static bool ProjectEquals(string? a, string? b) => a is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
