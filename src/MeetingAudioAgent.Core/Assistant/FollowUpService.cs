using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Core.Assistant;

/// <summary>Local action center, review workflow, and durable desktop reminder claims.</summary>
public sealed partial class FollowUpService
{
    private readonly FollowUpRepository repository;
    private readonly IVoiceService voice;
    private readonly FollowUpSettings defaults;
    private readonly TimeProvider clock;
    private readonly bool reviewOnly;
    private readonly Func<CancellationToken, Task<IReadOnlyList<MeetingSummary>>> getSummaries;
    private readonly Func<Guid, CancellationToken, Task<MeetingDetail>> getMeeting;
    private readonly Func<Guid, IReadOnlyDictionary<Guid, string>> getOriginals;
    private readonly Func<CancellationToken, Task<Dictionary<Guid, string>?>>? prepareEvidence;
    private readonly Func<IReadOnlySet<Guid>> deletedMeetings = () => new HashSet<Guid>();
    private readonly SemaphoreSlim reconcile = new(1, 1);

    public FollowUpService(AppPaths paths, MeetingMinutesCoordinator meetings, IVoiceService voice,
        bool reviewOnly = false, TimeProvider? clock = null, string? defaultTimeZoneId = null)
        : this(paths, voice, meetings.GetMeetingSummariesAsync, meetings.GetMeetingForFollowUpAsync, ReadOriginals(paths),
            reviewOnly, clock, defaultTimeZoneId)
    {
        meetings.ReadSelfPersonId = () => ConfiguredSelfPersonId;
        deletedMeetings = meetings.DeletedMeetingIds;
        lookupStore = new(paths);
        readImportedRevisions = meetings.ImportedSourceRevisions;
        readMeetingRowVersions = meetings.MeetingRowVersions;
        prepareEvidence = meetings.PrepareEvidenceAsync;
        meetings.Changed += (_, _) => ClearSourceCache();
    }

    internal IReadOnlySet<Guid> DeletedMeetingIds() => deletedMeetings();

    internal FollowUpService(AppPaths paths, IVoiceService voice,
        Func<CancellationToken, Task<IReadOnlyList<MeetingSummary>>> getSummaries,
        Func<Guid, CancellationToken, Task<MeetingDetail>> getMeeting,
        Func<Guid, IReadOnlyDictionary<Guid, string>> getOriginals,
        bool reviewOnly = false, TimeProvider? clock = null, string? defaultTimeZoneId = null)
    {
        repository = new(Path.Combine(paths.DataRoot, "assistant.db"), reviewOnly);
        this.voice = voice;
        this.getSummaries = getSummaries;
        this.getMeeting = getMeeting;
        this.getOriginals = getOriginals;
        this.reviewOnly = reviewOnly;
        this.clock = clock ?? TimeProvider.System;
        defaults = new() { TimeZoneId = string.IsNullOrWhiteSpace(defaultTimeZoneId) ? "Asia/Shanghai" : defaultTimeZoneId };
    }

    public DateTimeOffset UtcNow => clock.GetUtcNow();
    public event EventHandler? TaskCompleted;
    public Guid? ConfiguredSelfPersonId => ReadSettings().SelfPersonId;

    private readonly object refreshGate = new();
    private Task<FollowUpCenter>? refreshInFlight;

    /// <summary>Re-analyse meetings and return the follow-up center. Concurrent callers share one run.</summary>
    public Task<FollowUpCenter> GetCenterAsync(CancellationToken ct = default)
    {
        if (ct.CanBeCanceled) return Task.Run(() => RefreshCenterAsync(ct), ct);
        lock (refreshGate)
        {
            if (refreshInFlight is { IsCompleted: false } running) return running;
            return refreshInFlight = Task.Run(() => RefreshCenterAsync(CancellationToken.None));
        }
    }

    private sealed record VisibleSnapshot(long Revision, IReadOnlyDictionary<Guid, HashSet<string>> Lines);
    private VisibleSnapshot? lastVisible;
    private VisibleSnapshot? CurrentVisibility =>
        Volatile.Read(ref lastVisible) is { } snapshot && snapshot.Revision == Volatile.Read(ref sourceCacheRevision)
            ? snapshot : null;
    internal bool HasStoredCenterSnapshot => CurrentVisibility is not null;

    /// <summary>
    /// Re-read stored follow-ups without re-analysing meetings (milliseconds instead of seconds). Use after the
    /// user's own edits; falls back to a full refresh until one has run in this session.
    /// </summary>
    public async Task<FollowUpCenter> ReadStoredCenterAsync(CancellationToken ct = default)
    {
        if (CurrentVisibility is not { } snapshot) return await GetCenterAsync(ct).ConfigureAwait(false);
        var people = await voice.GetPersonsAsync(ct).ConfigureAwait(false);
        var result = ReadCenter(people, snapshot.Lines);
        ct.ThrowIfCancellationRequested();
        return ReferenceEquals(snapshot, CurrentVisibility) ? result : await GetCenterAsync(ct).ConfigureAwait(false);
    }

    private async Task<FollowUpCenter> RefreshCenterAsync(CancellationToken ct)
    {
        var people = await voice.GetPersonsAsync(ct).ConfigureAwait(false);
        var settings = ReadSettings();
        if (people.FirstOrDefault(person => person.Id == settings.SelfPersonId) is not { } self)
            return ReadCenter(people);

        await reconcile.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var stamps = await PrepareSourcesAsync(ct).ConfigureAwait(false)
                ?? await PrepareSourcesAsync(ct).ConfigureAwait(false);
            if (stamps is null) return ReadCenter(people);
            var revision = Volatile.Read(ref sourceCacheRevision);
            bool Current() => revision == Volatile.Read(ref sourceCacheRevision);
            var summaries = await getSummaries(ct).ConfigureAwait(false);
            var storedTasks = repository.Read(db => db.Tasks(self.Id), () => []);
            var activeTasks = storedTasks.Where(task => task.State == FollowUpTaskState.Open).ToArray();
            var oldMeetingIds = activeTasks.Where(task => task.Evidence.Count > 0).Select(task => task.Evidence[0].MeetingId).ToHashSet();
            var citedMeetingIds = storedTasks.SelectMany(task => task.Evidence).Select(item => item.MeetingId).ToHashSet();
            if (reviewOnly)
                citedMeetingIds.UnionWith(repository.Read(db => db.Updates(self.Id), () => []).Where(update => update.IsCurrent && !update.Reviewed)
                    .SelectMany(update => update.Evidence).Select(item => item.MeetingId));
            var earliest = summaries.Where(summary => oldMeetingIds.Contains(summary.Id)).Min(summary => summary.StartUtc);
            var relevant = summaries.Where(summary => citedMeetingIds.Contains(summary.Id) || !reviewOnly && (summary.HasMinutes
                || earliest is { } since && summary.IsComplete && summary.StartUtc > since)).ToArray();
            var sources = await LoadMeetingsAsync(relevant, ct, stamps).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!Current()) return ReadCenter(people);
            var visible = VisibleLines(sources);
            FollowUpCenter Publish()
            {
                var center = ReadCenter(people, visible);
                // A change can arrive while another meeting is still loading. Never
                // undo that invalidation by republishing the previous visibility set.
                lock (sourceCacheGate)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Current() && center.Settings.SelfPersonId == self.Id)
                    {
                        Volatile.Write(ref lastVisible, new VisibleSnapshot(revision, visible));
                        return center;
                    }
                }
                return ReadCenter(people);
            }
            if (reviewOnly) return Publish();
            var now = UtcNow;
            var names = new MeetingPersonNames(MeetingPersonNames.Roster(people, self.Id));
            var proposedTasks = sources.SelectMany(source => FollowUpEvidenceAnalysis.Suggest(source, self, people, settings, now, names))
                .DistinctBy(task => task.Id).ToArray();
            ct.ThrowIfCancellationRequested();
            var projects = repository.Read(db => db.Projects(), EmptyProjects);
            var proposedUpdates = sources.SelectMany(source => FollowUpEvidenceAnalysis.UpdateSuggestions(source, activeTasks, projects, people, settings))
                .DistinctBy(update => update.Id).ToArray();
            var removed = deletedMeetings();

            ct.ThrowIfCancellationRequested();
            var saved = repository.Write(db =>
            {
                if (!Current() || (db.Settings() ?? defaults) != settings
                    || !db.Projects().OrderBy(pair => pair.Key).SequenceEqual(projects.OrderBy(pair => pair.Key)))
                    return false;
                ReconcileSuggestions(db, self.Id, proposedTasks, proposedUpdates, visible, removed);
                return true;
            });
            return saved ? Publish() : ReadCenter(people);
        }
        finally { reconcile.Release(); }
    }

    public async Task SaveSettingsAsync(FollowUpSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var zoneId = RequiredText(settings.TimeZoneId, "请填写时区。", 100);
        MeetingTime.GetTimeZone(zoneId);
        if (settings.WorkdayStart == settings.WorkdayEnd) throw new ArgumentException("工作开始与结束时刻必须不同。");
        if (settings.DesktopNotificationsEnabled && settings.SelfPersonId is null)
            throw new ArgumentException("请先确认自己的人员档案。");
        if (settings.SelfPersonId is { } id && !(await voice.GetPersonsAsync(ct).ConfigureAwait(false)).Any(person => person.Id == id))
            throw new ArgumentException("选择的人员档案已不可用，请重新选择。");
        Write(ct, db => db.SaveSettings(settings with { TimeZoneId = zoneId }));
        ClearSourceCache();
    }

    public async Task AcceptTaskAsync(string taskId, FollowUpDirection direction, DateTimeOffset? dueUtc, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(direction)) throw new ArgumentOutOfRangeException(nameof(direction));
        // Recheck the source before accepting a card from a view that may have been open for a while.
        _ = await GetCenterAsync(ct).ConfigureAwait(false);
        Write(ct, db =>
        {
            var task = CurrentTask(db, taskId);
            SaveTaskChange(db, task, AcceptSuggestion(db, task, direction, dueUtc), UtcNow);
        });
    }

    internal static FollowUpTask AcceptSuggestion(FollowUpRepository.Session db, FollowUpTask task,
        FollowUpDirection direction, DateTimeOffset? dueUtc)
    {
        if (task.State != FollowUpTaskState.Suggested || !task.IsCurrent)
            throw new InvalidOperationException("待办候选已变化，请刷新后重新查看原文。");
        if (db.Tasks(task.SelfPersonId).Any(saved => saved.State != FollowUpTaskState.Suggested
                && FollowUpEvidenceAnalysis.SameSourceAction(saved, task)))
            throw new InvalidOperationException("原话中的这项跟进已处理，请刷新后查看。");
        return task with { State = FollowUpTaskState.Open, Direction = direction, DueUtc = dueUtc?.ToUniversalTime() };
    }

    public Task SetDueAsync(string taskId, DateTimeOffset? dueUtc, CancellationToken ct = default) =>
        ChangeTask(taskId, ct, task => WithDue(RequireOpen(task), dueUtc));

    public Task RenameTaskAsync(string taskId, string title, CancellationToken ct = default) =>
        ChangeTask(taskId, ct, task => RequireOpen(task) with { Title = RequiredText(title, "请填写待办标题。", 500) });

    public Task EditTaskAsync(string taskId, string title, DateTimeOffset? dueUtc, CancellationToken ct = default) =>
        ChangeTask(taskId, ct, task => WithDue(RequireOpen(task), dueUtc) with { Title = RequiredText(title, "请填写待办标题。", 500) });

    public Task SnoozeAsync(string taskId, DateTimeOffset? untilUtc, CancellationToken ct = default) =>
        ChangeTask(taskId, ct, task =>
        {
            RequireOpen(task);
            if (untilUtc is { } until && until <= UtcNow) throw new ArgumentException("稍后提醒时间必须晚于当前时间。");
            return task with { SnoozedUntilUtc = untilUtc?.ToUniversalTime() };
        });

    public Task SetDirectionAsync(string taskId, FollowUpDirection direction, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(direction)) throw new ArgumentOutOfRangeException(nameof(direction));
        return ChangeTask(taskId, ct, task => RequireOpen(task) with { Direction = direction });
    }

    public Task SetTaskMutedAsync(string taskId, bool muted, CancellationToken ct = default) =>
        ChangeTask(taskId, ct, task => RequireOpen(task) with { DesktopMuted = muted });

    public Task SetTaskStateAsync(string taskId, FollowUpTaskState state, CancellationToken ct = default) =>
        ChangeTask(taskId, ct, task => ChangeTaskState(task, state));

    internal static FollowUpTask ChangeTaskState(FollowUpTask task, FollowUpTaskState state)
    {
        if (task.State == state) return task;
        var valid = (task.State, state) switch
        {
            (FollowUpTaskState.Suggested, FollowUpTaskState.Dismissed) => true,
            (FollowUpTaskState.Open, FollowUpTaskState.Completed or FollowUpTaskState.Archived) => true,
            (FollowUpTaskState.Completed, FollowUpTaskState.Open or FollowUpTaskState.Archived) => true,
            (FollowUpTaskState.Archived, FollowUpTaskState.Open) => true,
            (FollowUpTaskState.Dismissed, FollowUpTaskState.Suggested) => true,
            _ => false
        };
        if (!valid) throw new InvalidOperationException("该待办不能切换到所选状态。");
        return task with { State = state, SnoozedUntilUtc = null };
    }

    public async Task ReviewUpdateAsync(string updateId, bool apply, DateTimeOffset? dueUtc = null, CancellationToken ct = default)
    {
        if (apply) _ = await GetCenterAsync(ct).ConfigureAwait(false);
        var completed = false;
        Write(ct, db =>
        {
            var update = db.Update(updateId) ?? throw new KeyNotFoundException("该后续证据已不可用。");
            var task = CurrentTask(db, update.TaskId);
            if (!update.IsCurrent || update.Reviewed || task.State != FollowUpTaskState.Open)
                throw new InvalidOperationException("该后续证据或任务状态已变化，请刷新行动中心。");
            if (apply)
            {
                if (task.DueUtc != update.ExpectedDueUtc)
                    throw new InvalidOperationException("待办截止时间已变化，请核对较新的任务记录。");
                if (update.Kind == FollowUpUpdateKind.Reschedule && dueUtc is null)
                    throw new ArgumentException("请确认改期后的具体提醒时间。");
                var edited = update.Kind == FollowUpUpdateKind.Complete
                    ? task with { State = FollowUpTaskState.Completed, SnoozedUntilUtc = null }
                    : WithDue(task, dueUtc) with { ProposedDeadline = update.ProposedDeadline };
                SaveTaskChange(db, task, edited with
                {
                    Evidence = task.Evidence.Concat(update.Evidence).DistinctBy(item => (item.MeetingId, item.LineId)).ToArray()
                }, UtcNow, update.Evidence.FirstOrDefault());
                completed = edited.State == FollowUpTaskState.Completed;
            }
            db.SaveUpdate(update with { Reviewed = true, Applied = apply });
        });
        if (completed) TaskCompleted?.Invoke(this, EventArgs.Empty);
    }

    public async Task<IReadOnlyList<FollowUpReminder>> ClaimDueRemindersAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (reviewOnly) return [];
        var settings = ReadSettings();
        if (!settings.DesktopNotificationsEnabled || settings.SelfPersonId is not { } self || !IsWorkingTime(UtcNow, settings)) return [];
        if (!(await voice.GetPersonsAsync(ct).ConfigureAwait(false)).Any(person => person.Id == self)) return [];
        ct.ThrowIfCancellationRequested();
        return repository.Write<IReadOnlyList<FollowUpReminder>>(db =>
        {
            var now = UtcNow;
            if (db.Settings() != settings || !IsWorkingTime(now, settings)) return [];
            var reminders = new List<FollowUpReminder>();
            foreach (var task in db.OpenTasks(self))
            {
                if (NotificationTime(task) is not { } when || when > now) continue;
                var token = Guid.NewGuid();
                if (!db.TryClaim(task.Id, when, now, token)) continue;
                // A delivered snooze also consumes the overdue occurrence it replaces.
                var replaced = task.DueUtc is { } due && due < when && db.TryClaim(task.Id, due, now, token) ? due : (DateTimeOffset?)null;
                reminders.Add(new(task.Id, task.Title, when) { ClaimToken = token, ReplacedTriggerAtUtc = replaced });
            }
            return reminders.OrderBy(reminder => reminder.TriggerAtUtc).ToArray();
        });
    }

    public async Task<IReadOnlyList<FollowUpReminder>> GetStillEligibleClaimedRemindersAsync(
        IReadOnlyList<FollowUpReminder> reminders, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (reviewOnly || reminders.Count == 0) return [];
        var settings = ReadSettings();
        if (!settings.DesktopNotificationsEnabled || settings.SelfPersonId is not { } self
            || !(await voice.GetPersonsAsync(ct).ConfigureAwait(false)).Any(person => person.Id == self)) return [];
        ct.ThrowIfCancellationRequested();
        return repository.Read<IReadOnlyList<FollowUpReminder>>(db =>
        {
            var now = UtcNow;
            if (db.Settings() != settings || !IsWorkingTime(now, settings)) return [];
            return reminders.Where(reminder => reminder.ClaimToken != Guid.Empty && reminder.TriggerAtUtc <= now
                && db.Task(reminder.TaskId) is { State: FollowUpTaskState.Open } task && task.SelfPersonId == self
                && NotificationTime(task) == reminder.TriggerAtUtc && db.HasClaim(reminder)).ToArray();
        }, () => []);
    }

    /// <summary>Release only claims for which no desktop emission was attempted.</summary>
    public Task ReleaseUndeliveredRemindersAsync(IReadOnlyList<FollowUpReminder> reminders, CancellationToken ct = default)
    {
        if (reviewOnly || reminders.Count == 0) return Task.CompletedTask;
        Write(ct, db =>
        {
            foreach (var reminder in reminders.Where(reminder => reminder.ClaimToken != Guid.Empty))
            {
                db.ReleaseClaim(reminder.TaskId, reminder.TriggerAtUtc, reminder.ClaimToken);
                if (reminder.ReplacedTriggerAtUtc is { } due) db.ReleaseClaim(reminder.TaskId, due, reminder.ClaimToken);
            }
        });
        return Task.CompletedTask;
    }

    private static DateTimeOffset? NotificationTime(FollowUpTask task) => task.DesktopMuted || task.Direction is null ? null
        : task.SnoozedUntilUtc > task.DueUtc || task.DueUtc is null ? task.SnoozedUntilUtc : task.DueUtc;

    public async Task<int> GetDueCountAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var settings = ReadSettings();
        if (settings.SelfPersonId is not { } self
            || !(await voice.GetPersonsAsync(ct).ConfigureAwait(false)).Any(person => person.Id == self)) return 0;
        var now = UtcNow;
        var zone = MeetingTime.GetTimeZone(settings.TimeZoneId);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        return repository.Read(db =>
        {
            if ((db.Settings() ?? defaults) != settings) return 0;
            return db.OpenTasks(self).Count(task => !(task.SnoozedUntilUtc > now)
                && (task.DueUtc is { } due ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(due, zone).DateTime) <= today
                    : task.SnoozedUntilUtc is not null));
        }, () => 0);
    }

    private static bool IsWorkingTime(DateTimeOffset utc, FollowUpSettings settings)
    {
        var local = TimeZoneInfo.ConvertTime(utc, MeetingTime.GetTimeZone(settings.TimeZoneId));
        var time = TimeOnly.FromDateTime(local.DateTime);
        var inWindow = settings.WorkdayStart < settings.WorkdayEnd
            ? time >= settings.WorkdayStart && time < settings.WorkdayEnd
            : time >= settings.WorkdayStart || time < settings.WorkdayEnd;
        var startDay = settings.WorkdayStart > settings.WorkdayEnd && time < settings.WorkdayEnd ? local.AddDays(-1) : local;
        return inWindow && (!settings.WeekdaysOnly || startDay.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday));
    }

    private Task ChangeTask(string id, CancellationToken ct, Func<FollowUpTask, FollowUpTask> change)
    {
        var completed = false;
        Write(ct, db =>
        {
            var task = CurrentTask(db, id);
            var updated = change(task);
            if (updated != task) SaveTaskChange(db, task, updated, UtcNow);
            completed = task.State != updated.State && updated.State == FollowUpTaskState.Completed;
        });
        if (completed) TaskCompleted?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    internal static CompanionTaskChange SaveTaskChange(FollowUpRepository.Session db, FollowUpTask before,
        FollowUpTask after, DateTimeOffset atUtc, FollowUpEvidence? evidence = null)
    {
        after = after with { UpdatedAtUtc = atUtc };
        after = RecordCommitmentActivity(before, after, atUtc, evidence);
        db.SaveTask(after);
        return new(before, after, db.RecordCompanionChanges(before, after));
    }

    internal FollowUpTask CurrentTask(FollowUpRepository.Session db, string id)
    {
        var task = db.Task(id);
        if (task is null || (db.Settings() ?? defaults).SelfPersonId != task.SelfPersonId)
            throw new KeyNotFoundException("当前人员档案下找不到该待办。");
        if (task.State is FollowUpTaskState.Suggested or FollowUpTaskState.Dismissed && deletedMeetings() is { Count: > 0 } removed
            && task.Evidence.Any(item => removed.Contains(item.MeetingId)))
            throw new InvalidOperationException("来源会议已删除");
        return task;
    }

    internal static FollowUpTask RequireOpen(FollowUpTask task) => task.State == FollowUpTaskState.Open ? task
        : throw new InvalidOperationException("请在进行中的待办上修改时间或标题。");

    internal static FollowUpTask WithDue(FollowUpTask task, DateTimeOffset? dueUtc) => task.DueUtc == dueUtc ? task
        : task with { DueUtc = dueUtc?.ToUniversalTime(), SnoozedUntilUtc = null };

    private FollowUpSettings ReadSettings() => repository.Read(db => db.Settings() ?? defaults, () => defaults);

    // Suggestions stored by earlier versions from raw speech stay hidden when they name nothing to deliver.
    private static bool IsRawSpeechNoise(FollowUpTask task) => task.ReviewReason?.Contains("从旧版纪要与原话定位", StringComparison.Ordinal) == true
        && string.Equals(task.SourceAction, task.Title, StringComparison.Ordinal) && !FollowUpEvidenceAnalysis.IsSubstantiveClause(task.Title);

    private FollowUpCenter ReadCenter(IReadOnlyList<PersonProfile> people,
        IReadOnlyDictionary<Guid, HashSet<string>>? visible = null)
    {
        var removed = deletedMeetings();
        return repository.Read(db =>
        {
            var settings = db.Settings() ?? defaults;
            var projects = db.Projects();
            var names = new Lazy<MeetingPersonNames>(() => new(MeetingPersonNames.Roster(people, settings.SelfPersonId)));
            var tasks = people.Any(person => person.Id == settings.SelfPersonId) && settings.SelfPersonId is { } self
                ? db.Tasks(self).Where(task => task.State != FollowUpTaskState.Suggested
                        || task.IsCurrent && !task.CompanionQuestionCandidate && !IsRawSpeechNoise(task))
                    .Where(task => task.State is not (FollowUpTaskState.Suggested or FollowUpTaskState.Dismissed)
                        || !task.Evidence.Any(item => removed.Contains(item.MeetingId)))
                    .Select(task => PresentNames(WithProject(task, projects) with { Evidence = WithVisibility(task.Evidence, visible, removed) }, names.Value))
                    .OrderByDescending(task => task.UpdatedAtUtc).ToArray() : [];
            var activeIds = tasks.Where(task => task.State == FollowUpTaskState.Open).Select(task => task.Id).ToHashSet();
            var updates = settings.SelfPersonId is { } profile && activeIds.Count > 0
                ? db.Updates(profile).Where(update => update.IsCurrent && !update.Reviewed && activeIds.Contains(update.TaskId)
                        && !update.Evidence.Any(item => removed.Contains(item.MeetingId)))
                    .Select(update => update with { Evidence = WithVisibility(update.Evidence, visible, removed) })
                    .OrderByDescending(update => update.Evidence.FirstOrDefault()?.SpokenAt).ToArray() : [];
            return new FollowUpCenter(settings, people, tasks, updates, db.Schedules().OrderBy(item => item.StartsUtc).ToArray(), projects);
        }, () => new(defaults, people, [], [], [], EmptyProjects()));
    }

    private static FollowUpTask WithProject(FollowUpTask task, IReadOnlyDictionary<Guid, string> projects) => task with
    { Project = task.Evidence.Count == 0 ? null : projects.GetValueOrDefault(task.Evidence[0].MeetingId) };

    private static FollowUpTask PresentNames(FollowUpTask task, MeetingPersonNames names)
    {
        var title = names.PresentText(task.Title).Links;
        var owner = names.PresentRole(task.Owner ?? "", task.OwnerIdentity).Links;
        var recipient = names.PresentRole(task.Recipient ?? "", task.RecipientIdentity).Links;
        if (title.Count + owner.Count + recipient.Count == 0) return task;
        return task with { NameLinks = new Dictionary<string, IReadOnlyList<PersonNameLink>>
        {
            ["title"] = title, ["owner"] = owner, ["recipient"] = recipient
        } };
    }

    private static IReadOnlyDictionary<Guid, string> EmptyProjects() => new Dictionary<Guid, string>();

    private static IReadOnlyDictionary<Guid, HashSet<string>> VisibleLines(IEnumerable<FollowUpMeetingEvidence> sources) =>
        sources.ToDictionary(source => source.Meeting.Id, source => source.Source.Lines.Select(line => line.Id).ToHashSet(StringComparer.Ordinal));

    private static IReadOnlyList<FollowUpEvidence> WithVisibility(IReadOnlyList<FollowUpEvidence> evidence,
        IReadOnlyDictionary<Guid, HashSet<string>>? visible, IReadOnlySet<Guid> removed) => evidence.Select(item =>
        removed.Contains(item.MeetingId) ? DeletedEvidence(item)
        : visible?.GetValueOrDefault(item.MeetingId)?.Contains(item.LineId) == true
            ? item with { ContextBefore = null, ContextAfter = null }
            : item with { SourceAvailable = false, OriginalText = "", Speaker = "", StartMs = null, EndMs = null,
                SpokenAt = null, MeetingStartUtc = null, ContextBefore = null, ContextAfter = null }).ToArray();

    internal static FollowUpEvidence DeletedEvidence(FollowUpEvidence item) => item with
    {
        MeetingTitle = "来源会议已删除", SourceMeetingDeleted = true, SourceAvailable = false,
        LineId = "", UtteranceId = Guid.Empty, OriginalText = "", Speaker = "", StartMs = null, EndMs = null,
        SpokenAt = null, MeetingStartUtc = null, ContextBefore = null, ContextAfter = null
    };

    internal static void PurgeMeetingSuggestions(AppPaths paths, IReadOnlySet<Guid> ids)
    {
        var database = Path.Combine(paths.DataRoot, "assistant.db");
        if (!File.Exists(database)) return;
        new FollowUpRepository(database, readOnly: false).Write(db =>
        {
            var values = System.Text.Json.JsonSerializer.Serialize(ids);
            const string matchingEvidence = """
                EXISTS(SELECT 1 FROM json_each(payload, '$.Evidence') WHERE json_extract(value, '$.MeetingId') IN
                    (SELECT value FROM json_each($ids)))
                """;
            db.Execute($"DELETE FROM followup_updates WHERE {matchingEvidence}", ("$ids", values));
            db.Execute($"DELETE FROM companion_cards WHERE {matchingEvidence}", ("$ids", values));
            var tasks = db.TasksWithMeetingEvidence(values);
            foreach (var task in tasks)
            {
                if (task.State is FollowUpTaskState.Suggested or FollowUpTaskState.Dismissed)
                {
                    db.Execute("DELETE FROM followup_claims WHERE task_id=$id; DELETE FROM followup_updates WHERE task_id=$id; DELETE FROM companion_history WHERE task_id=$id; DELETE FROM followup_tasks WHERE id=$id",
                        ("$id", task.Id));
                }
                else db.SaveTask(task with
                {
                    Evidence = task.Evidence.Select(item => ids.Contains(item.MeetingId) ? DeletedEvidence(item) : item).ToArray(),
                    Activities = task.Activities.Select(activity => activity.Evidence is { } source && ids.Contains(source.MeetingId)
                        ? activity with { Evidence = DeletedEvidence(source) } : activity).ToArray()
                });
            }
            foreach (var id in ids) db.LinkProject(id, null);
            return true;
        });
    }

    private void Write(CancellationToken ct, Action<FollowUpRepository.Session> action)
    {
        ct.ThrowIfCancellationRequested();
        repository.Write(db => { action(db); return true; });
    }

    private static string RequiredText(string? value, string error, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException(error);
        var text = value.Trim();
        if (text.Length > maxLength) throw new ArgumentException($"文字长度不能超过 {maxLength} 个字符。");
        return text;
    }

    private static Func<Guid, IReadOnlyDictionary<Guid, string>> ReadOriginals(AppPaths paths)
    {
        var transcripts = new SqliteRepository(paths);
        return id => File.Exists(paths.DatabasePath) ? transcripts.ReadOriginalTexts(id)
            : new Dictionary<Guid, string>();
    }
}
