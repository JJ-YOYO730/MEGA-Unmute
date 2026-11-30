using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Core.Assistant;

/// <summary>Local companion queue and evidence-backed actions. Scheduling is driven by the host.</summary>
public sealed partial class CompanionService
{
    private static readonly CompanionSettings DefaultSettings = new();
    private static readonly TimeSpan FirstLaunchMeetingWindow = TimeSpan.FromHours(24);
    private readonly FollowUpRepository repository;
    private readonly FollowUpService followUps;
    private readonly Func<CancellationToken, Task<IReadOnlyList<MeetingSummary>>> getSummaries;
    private readonly TimeProvider clock;
    private readonly bool reviewOnly;
    private readonly SemaphoreSlim refresh = new(1, 1);
    private IReadOnlyList<MeetingSummary>? knownMeetings;
    private AnalysisStamp? lastAnalysis;

    public CompanionService(AppPaths paths, MeetingMinutesCoordinator meetings, FollowUpService followUps,
        bool reviewOnly = false, TimeProvider? clock = null, AgentEngine? voiceEngine = null)
        : this(paths, meetings.GetMeetingSummariesAsync, followUps, reviewOnly, clock)
    {
        this.voiceEngine = voiceEngine;
    }

    internal CompanionService(AppPaths paths, Func<CancellationToken, Task<IReadOnlyList<MeetingSummary>>> getSummaries,
        FollowUpService followUps, bool reviewOnly = false, TimeProvider? clock = null)
    {
        repository = new(Path.Combine(paths.DataRoot, "assistant.db"), reviewOnly);
        this.getSummaries = getSummaries;
        this.followUps = followUps;
        this.reviewOnly = reviewOnly;
        this.clock = clock ?? TimeProvider.System;
    }

    public DateTimeOffset UtcNow => clock.GetUtcNow();
    public string TimeZoneId => followUps.ReadProfileIdentity().TimeZoneId;

    public CompanionSettings ReadSettings() => Read(db => db.ReadCompanionSettings() ?? DefaultSettings, () => DefaultSettings);

    public void SaveSettings(CompanionSettings settings) => UpdateSettings(_ => settings);

    public CompanionSettings UpdateSettings(Func<CompanionSettings, CompanionSettings> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return repository.Write(db =>
        {
            var settings = update(db.ReadCompanionSettings() ?? DefaultSettings);
            ValidateSettings(settings);
            db.SaveCompanionSettings(settings);
            return settings;
        });
    }

    private static void ValidateSettings(CompanionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ValidateReminder(settings.AfterMeeting, 10);
        ValidateReminder(settings.WrapUp, 1);
        ValidateReminder(settings.Question, 3);
        if (settings.QuietStart.HasValue != settings.QuietEnd.HasValue
            || settings.QuietStart.HasValue && settings.QuietStart == settings.QuietEnd)
            throw new ArgumentException("请填写两个不同的勿扰时刻，或同时清空。");
    }

    public CompanionSettings IncreaseSilence(CompanionKind kind) => UpdateSettings(settings =>
    {
        var reminder = settings.For(kind);
        var less = reminder.DailyLimit > 1
            ? reminder with { DailyLimit = reminder.DailyLimit - 1 }
            : reminder with { Enabled = false };
        return kind switch
        {
            CompanionKind.AfterMeeting or CompanionKind.CommitmentMention => settings with { AfterMeeting = less },
            CompanionKind.WrapUp => settings with { WrapUp = less },
            CompanionKind.Question => settings with { Question = less },
            CompanionKind.WeeklyReview => settings with { WeeklyReviewEnabled = false },
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    });

    private static void ValidateReminder(CompanionReminder reminder, int max)
    {
        ArgumentNullException.ThrowIfNull(reminder);
        if (reminder.DailyLimit < 1 || reminder.DailyLimit > max)
            throw new ArgumentException($"此类提醒的每日次数可以设置为 1 至 {max}。");
    }

    public Task RefreshAsync(bool includeMeetings = true, CancellationToken ct = default) =>
        reviewOnly ? Task.CompletedTask : Task.Run(() => RefreshCoreAsync(includeMeetings, ct), ct);

    private async Task RefreshCoreAsync(bool includeMeetings, CancellationToken ct)
    {
        await refresh.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var profile = followUps.ReadProfileIdentity();
            var now = UtcNow;
            var zone = MeetingTime.GetTimeZone(profile.TimeZoneId);
            var day = CompanionRules.Day(now, zone);
            var summary = Read(db =>
            {
                var settings = db.ReadCompanionSettings() ?? DefaultSettings;
                var wrapId = WrapId(profile.SelfPersonId, day);
                var needsWrap = settings.WrapUp.Enabled && (!profile.WeekdaysOnly || CompanionRules.IsWorkday(day))
                    && now >= CompanionRules.At(day, settings.WrapUpTime, zone) && !db.HasCompanionCard(profile.SelfPersonId, wrapId);
                var week = FollowUpService.WeekStart(day);
                var needsWeek = settings.WeeklyReviewEnabled && now >= WeeklyReviewAt(day, profile, settings, zone)
                    && !db.HasCompanionCard(profile.SelfPersonId, WeeklyCardId(profile.SelfPersonId, week));
                var memory = needsWrap && settings.HabitsEnabled ? HabitScope(db, profile.SelfPersonId) : null;
                return (Settings: settings, NeedsWrap: needsWrap, NeedsWeek: needsWeek,
                    Pending: db.HasPendingCompanionCards(profile.SelfPersonId), Memory: memory);
            }, () => (Settings: DefaultSettings, NeedsWrap: false, NeedsWeek: false, Pending: false, Memory: (MemoryScope?)null));

            var meetings = Volatile.Read(ref knownMeetings);
            if (includeMeetings || meetings is null)
            {
                meetings = await getSummaries(ct).ConfigureAwait(false);
                Volatile.Write(ref knownMeetings, meetings);
            }
            await RefreshVoiceQuestionsAsync(profile, summary.Settings.Question, meetings, day, zone, now, ct).ConfigureAwait(false);

            var minutes = meetings.Where(meeting => meeting.HasMinutes && meeting.CurrentVersionId.HasValue).ToArray();
            var stamp = new AnalysisStamp(profile, summary.Settings.AfterMeeting.Enabled, summary.Settings.Question.Enabled,
                minutes.Select(MeetingStamp).ToArray());
            var reanalyze = profile.SelfPersonId.HasValue && (stamp.AfterMeeting || stamp.Question)
                && (lastAnalysis is null || !lastAnalysis.Matches(stamp));
            if (!reanalyze && !summary.NeedsWrap && !summary.NeedsWeek && !summary.Pending) return;
            var proposed = new List<CompanionCard>();
            IReadOnlyDictionary<string, CompanionCard>? currentQuestions = null;
            var pending = reanalyze && summary.Pending
                ? Read(db => db.PendingCompanionCards(profile.SelfPersonId)
                    .Where(card => card.Kind is CompanionKind.AfterMeeting or CompanionKind.Question && card.VoicePersonId is null).ToArray(), () => [])
                : [];
            var oldVersions = lastAnalysis?.Meetings.ToDictionary(meeting => meeting.Id, meeting => meeting.VersionId);
            bool IsNew(MeetingSummary meeting) => oldVersions is not null
                && (!oldVersions.TryGetValue(meeting.Id, out var version) || version != meeting.CurrentVersionId);
            bool IsFresh(DateTimeOffset created) => created <= now && created >= now - FirstLaunchMeetingWindow;
            var pendingMeetings = pending.SelectMany(card => card.Evidence).Select(item => item.MeetingId).ToHashSet();
            var assessable = reanalyze ? minutes.Where(meeting => IsNew(meeting)
                || meeting.MinutesCreatedAtUtc is not { } date || IsFresh(date) || pendingMeetings.Contains(meeting.Id)).ToArray() : [];
            var checkSources = reanalyze && (pending.Length > 0 || assessable.Length > 0);
            if (checkSources || summary.NeedsWrap)
            {
                var center = checkSources
                    ? await followUps.GetCenterAsync(ct).ConfigureAwait(false)
                    : await followUps.ReadStoredCenterAsync(ct).ConfigureAwait(false);
                // The profile or time zone changed while an earlier center was being read.
                if (center.Settings != profile) return;
                if (checkSources)
                {
                    var pendingIds = pending.Where(card => card.Kind == CompanionKind.Question).Select(card => card.Id).ToHashSet(StringComparer.Ordinal);
                    var assessed = await AssessMeetingsAsync(center, assessable, stamp, pendingIds, now, ct).ConfigureAwait(false);
                    currentQuestions = assessed.Questions;
                    proposed.AddRange(assessed.Cards.Where(card => summary.Settings.For(card.Kind).Enabled));
                    if (summary.Settings.AfterMeeting.Enabled && assessable.Length > 0)
                        proposed.AddRange(await BuildMentionCardsAsync(center, assessable, meetings, zone, now, ct).ConfigureAwait(false));
                }
                if (summary.NeedsWrap)
                {
                    var wrap = await BuildWrapUpAsync(center, meetings, day, zone, now, summary.Settings, ct).ConfigureAwait(false);
                    proposed.Add(wrap);
                }
            }
            if (summary.NeedsWeek)
            {
                var review = await followUps.BuildWeeklyReviewAsync(FollowUpService.WeekStart(day), meetings, ct).ConfigureAwait(false);
                proposed.Add(CreateWeeklyCard(review, profile.SelfPersonId, now));
            }

            ct.ThrowIfCancellationRequested();
            var deleted = followUps.DeletedMeetingIds();
            var saved = repository.Write(db =>
            {
                if (CurrentProfile(db) != profile.SelfPersonId || (db.ReadCompanionSettings() ?? DefaultSettings) != summary.Settings)
                    return false;
                foreach (var card in proposed.OrderBy(card => card.Kind))
                {
                    var pending = SyncCard(db, card, now, currentQuestions, insert: true);
                    if (pending.WrapUp?.Habit is { } habit && summary.Memory is { } memory)
                    {
                        var current = HabitScope(db, profile.SelfPersonId);
                        if (current.Reset != memory.Reset || current.Deletions.GetValueOrDefault(habit.Id) != memory.Deletions.GetValueOrDefault(habit.Id))
                            pending = WithoutHabit(pending);
                    }
                    if (pending.State != CompanionCardState.Pending || !db.TryInsertCompanionCard(profile.SelfPersonId, pending))
                        continue;
                    foreach (var candidate in pending.Tasks.Where(task => task.CompanionQuestionCandidate))
                        if (db.Task(candidate.Id) is null) db.SaveTask(candidate);
                }
                RefreshExisting(db, profile.SelfPersonId, now, currentQuestions, deleted);
                return true;
            });
            if (saved && reanalyze) lastAnalysis = stamp;
        }
        finally { refresh.Release(); }
    }

    public bool IsQuiet(bool isRecording)
    {
        if (isRecording) return true;
        var now = UtcNow;
        return QuietUntil(ReadSettings(), now, MeetingTime.GetTimeZone(TimeZoneId)).HasValue;
    }

    private DateTimeOffset? QuietUntil(CompanionSettings settings, DateTimeOffset now, TimeZoneInfo zone)
    {
        var dueToMeetings = (Volatile.Read(ref knownMeetings) ?? []).Where(meeting => meeting.StartUtc <= now)
            .Select(CompanionRules.MeetingEnd).Where(end => end > now).DefaultIfEmpty().Max();
        var dueToSettings = CompanionRules.QuietUntil(settings, now, zone);
        return dueToMeetings > dueToSettings || dueToSettings is null ? dueToMeetings : dueToSettings;
    }

    public DateTimeOffset? NextQuietChangeUtc()
    {
        var now = UtcNow;
        var settings = ReadSettings();
        var zone = MeetingTime.GetTimeZone(TimeZoneId);
        if (QuietUntil(settings, now, zone) is { } end) return end;
        if (settings.QuietStart is not { } start || settings.QuietEnd is null) return null;
        var day = CompanionRules.Day(now, zone);
        var next = CompanionRules.At(day, start, zone);
        return next > now ? next : CompanionRules.At(day.AddDays(1), start, zone);
    }

    public DateTimeOffset? NextWakeUtc(bool isRecording)
    {
        if (reviewOnly) return null;
        var profile = followUps.ReadProfileIdentity();
        var now = UtcNow;
        var zone = MeetingTime.GetTimeZone(profile.TimeZoneId);
        return Read<DateTimeOffset?>(db =>
        {
            var settings = db.ReadCompanionSettings() ?? DefaultSettings;
            var next = settings.WrapUp.Enabled ? CompanionRules.NextWrapUp(settings, now, zone, profile.WeekdaysOnly) : (DateTimeOffset?)null;
            if (settings.WeeklyReviewEnabled)
            {
                var weekly = WeeklyReviewAt(CompanionRules.Day(now, zone), profile, settings, zone);
                if (weekly <= now) weekly = WeeklyReviewAt(CompanionRules.Day(now, zone).AddDays(7), profile, settings, zone);
                if (next is null || weekly < next) next = weekly;
            }
            if (isRecording) return next;

            var day = CompanionRules.Day(now, zone);
            var cards = db.PendingCompanionCards(profile.SelfPersonId).Where(card => CanPresent(card, day, zone))
                .Where(card => settings.For(card.Kind).Enabled).ToArray();
            if (cards.Length == 0) return next;
            var start = CompanionRules.At(day, TimeOnly.MinValue, zone);
            var midnight = CompanionRules.At(day.AddDays(1), TimeOnly.MinValue, zone);
            var quietUntil = QuietUntil(settings, now, zone);
            foreach (var kind in cards.Select(card => card.Kind).Distinct())
            {
                var capped = db.CompanionPresentationCount(kind, start, midnight) >= settings.For(kind).DailyLimit;
                var due = capped && !(quietUntil > midnight) ? midnight : quietUntil;
                if (due is { } wake && wake > now && (next is null || wake < next)) next = wake;
            }
            return next;
        }, () => null);
    }

    public CompanionCard? TryPresentNext(bool isRecording)
    {
        if (reviewOnly || isRecording) return null;
        var deleted = followUps.DeletedMeetingIds();
        var profile = followUps.ReadProfileIdentity();
        var zone = MeetingTime.GetTimeZone(profile.TimeZoneId);
        return repository.Write<CompanionCard?>(db =>
        {
            if (CurrentProfile(db) != profile.SelfPersonId) return null;
            var settings = db.ReadCompanionSettings() ?? DefaultSettings;
            var now = UtcNow;
            if (QuietUntil(settings, now, zone) is not null) return null;
            var day = CompanionRules.Day(now, zone);
            var start = CompanionRules.At(day, TimeOnly.MinValue, zone);
            var end = CompanionRules.At(day.AddDays(1), TimeOnly.MinValue, zone);
            foreach (var card in db.PendingCompanionCards(profile.SelfPersonId).Where(card => CanPresent(card, day, zone)
                && HasVisibleCardSource(card, deleted)))
            {
                var reminder = settings.For(card.Kind);
                if (!reminder.Enabled || db.CompanionPresentationCount(card.Kind, start, end) >= reminder.DailyLimit) continue;
                var current = SyncCard(db, card, now, questions: null, insert: false);
                if (current.State != CompanionCardState.Pending) { db.SaveCompanionCard(current); continue; }
                current = current with { PresentedAtUtc = now };
                db.SaveCompanionCard(current);
                return ForDisplay(current, settings, day, zone, deleted);
            }
            return null;
        });
    }

    private static bool CanPresent(CompanionCard card, DateOnly today, TimeZoneInfo zone) =>
        !card.Deferred && card.PresentedAtUtc is null && card.ReadAtUtc is null
        && (card.Kind != CompanionKind.WrapUp || WrapDay(card, zone) == today)
        && IsCurrentWeeklyCard(card, today);

    private static bool IsCurrentWeeklyCard(CompanionCard card, DateOnly day) =>
        card.Kind != CompanionKind.WeeklyReview || card.ReviewWeek == FollowUpService.WeekStart(day);

    public IReadOnlyList<CompanionCard> ReadPending()
    {
        var deleted = followUps.DeletedMeetingIds();
        var zone = MeetingTime.GetTimeZone(TimeZoneId);
        var day = CompanionRules.Day(UtcNow, zone);
        return Read(db =>
        {
            var settings = db.ReadCompanionSettings() ?? DefaultSettings;
            return db.PendingCompanionCards(CurrentProfile(db)).Where(card => settings.For(card.Kind).Enabled)
                .Where(card => IsCurrentWeeklyCard(card, day) && HasVisibleCardSource(card, deleted))
                .Select(card => ForDisplay(card, settings, day, zone, deleted)).ToArray();
        }, () => []);
    }

    public CompanionCard? ReadCard(string cardId)
    {
        var deleted = followUps.DeletedMeetingIds();
        var zone = MeetingTime.GetTimeZone(TimeZoneId);
        var day = CompanionRules.Day(UtcNow, zone);
        return Read<CompanionCard?>(db => db.CompanionCard(CurrentProfile(db), cardId) is { } card && HasVisibleCardSource(card, deleted)
            ? ForDisplay(card, db.ReadCompanionSettings() ?? DefaultSettings, day, zone, deleted) : null, () => null);
    }

    private static bool HasVisibleCardSource(CompanionCard card, IReadOnlySet<Guid> deleted) =>
        card.Kind == CompanionKind.WrapUp || !card.Evidence.Any(item => deleted.Contains(item.MeetingId));

    public void MarkRead(string cardId) => ChangeCard(cardId, (card, now) => card with { ReadAtUtc = card.ReadAtUtc ?? now });
    public void Defer(string cardId) => ChangeCard(cardId, (card, now) => card with { Deferred = true, ReadAtUtc = card.ReadAtUtc ?? now });
    public void Ignore(string cardId) => ChangeCard(cardId, (card, now) => card with
        { State = CompanionCardState.Ignored, ReadAtUtc = card.ReadAtUtc ?? now });
    public void MarkProcessed(string cardId) => ChangeCard(cardId, (card, now) => card with
        { State = CompanionCardState.Processed, ReadAtUtc = card.ReadAtUtc ?? now });

    private void ChangeCard(string id, Func<CompanionCard, DateTimeOffset, CompanionCard> change)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        repository.Write(db =>
        {
            if (db.CompanionCard(CurrentProfile(db), id) is { State: CompanionCardState.Pending } card)
                db.SaveCompanionCard(change(card, UtcNow));
            return true;
        });
    }

    private static DateOnly WrapDay(CompanionCard card, TimeZoneInfo zone) =>
        card.WrapUp?.LocalDay ?? CompanionRules.Day(card.CreatedAtUtc, zone);

    private static CompanionCard ForDisplay(CompanionCard card, CompanionSettings settings, DateOnly today,
        TimeZoneInfo zone, IReadOnlySet<Guid> deleted)
    {
        if (card.WrapUp is not { } wrap) return card;
        if (deleted.Count > 0 && card.Evidence.Any(item => deleted.Contains(item.MeetingId)))
        {
            bool VisibleFact(CompanionFact fact) => (!fact.MeetingId.HasValue || !deleted.Contains(fact.MeetingId.Value))
                && !fact.Evidence.Any(item => deleted.Contains(item.MeetingId));
            var meetings = wrap.Meetings.Where(VisibleFact).ToArray();
            var newTasks = wrap.NewTasks.Where(VisibleFact).ToArray();
            var tasks = card.Tasks.Select(task => task with
            {
                Evidence = task.Evidence.Select(item => deleted.Contains(item.MeetingId) ? FollowUpService.DeletedEvidence(item) : item).ToArray()
            }).ToArray();
            wrap = wrap with
            {
                MeetingCount = Math.Max(0, wrap.MeetingCount - (wrap.Meetings.Count - meetings.Length)),
                NewTaskCount = Math.Max(0, wrap.NewTaskCount - (wrap.NewTasks.Count - newTasks.Length)),
                Meetings = meetings, NewTasks = newTasks,
                FirstTomorrow = wrap.FirstTomorrow is { } first && VisibleFact(first) ? first : null,
                Habit = wrap.Habit is { } removedHabit && removedHabit.Samples.All(VisibleFact) ? removedHabit : null
            };
            card = card with { WrapUp = wrap, Tasks = tasks, Body = WrapBody(wrap, tasks.Length),
                Evidence = WrapEvidence(wrap, tasks).Where(item => !deleted.Contains(item.MeetingId)).ToArray() };
        }
        var wrapDay = WrapDay(card, zone);
        if (wrapDay != today)
            card = card with { Title = $"{wrapDay:M月d日}收尾", Body = WrapBody(wrap, card.Tasks.Count, "当天") };
        if (!settings.WeeklyPraiseEnabled && wrap.WeeklyPraise is not null)
        {
            wrap = wrap with { WeeklyPraise = null };
            card = card with { WrapUp = wrap };
        }
        if (wrap.Habit is not { } habit) return card;
        if (!settings.HabitsEnabled) return WithoutHabit(card);
        var statement = PresentHabitStatement(habit);
        return statement == habit.Text ? card : card with { WrapUp = wrap with { Habit = habit with { Text = statement } } };
    }

    internal static CompanionCard WithoutHabit(CompanionCard card)
    {
        if (card.WrapUp?.Habit is null) return card;
        var wrap = card.WrapUp with { Habit = null };
        return card with { WrapUp = wrap, Evidence = WrapEvidence(wrap, card.Tasks) };
    }

    private async Task<MeetingAssessment> AssessMeetingsAsync(FollowUpCenter center, MeetingSummary[] summaries,
        AnalysisStamp stamp, IReadOnlySet<string> pendingQuestions, DateTimeOffset now, CancellationToken ct)
    {
        var self = center.Persons.FirstOrDefault(person => person.Id == center.Settings.SelfPersonId);
        var result = new List<CompanionCard>();
        var questions = new Dictionary<string, CompanionCard>(StringComparer.Ordinal);
        if (self is null) return new(result, questions);
        var sources = await followUps.LoadMeetingsAsync(summaries, ct).ConfigureAwait(false);
        var normal = center.Tasks.ToLookup(task => task.Evidence.FirstOrDefault()?.MeetingId);
        var knownHidden = Read(db => db.Tasks(self.Id).Where(task => task.CompanionQuestionCandidate).ToArray(), () => []);
        var hidden = knownHidden.ToLookup(task => task.Evidence.FirstOrDefault()?.MeetingId);
        var knownPending = knownHidden.Where(task => pendingQuestions.Contains(CompanionRules.CardId(CompanionKind.Question, self.Id, task.Id)))
            .SelectMany(task => task.Evidence).Select(item => item.MeetingId).ToHashSet();
        var previous = lastAnalysis?.Meetings.ToDictionary(meeting => meeting.Id);
        foreach (var source in sources.OrderBy(item => item.Version?.CreatedAtUtc))
        {
            if (source.Version is not { } version || version.CreatedAtUtc > now) continue;
            var id = source.Meeting.Id;
            var newVersion = previous is not null && (!previous.TryGetValue(id, out var old) || old.VersionId != version.Id);
            var fresh = newVersion || version.CreatedAtUtc >= now - FirstLaunchMeetingWindow;
            var relevant = normal[id];
            var candidates = relevant.Where(task => task.State == FollowUpTaskState.Suggested).ToList();
            if ((stamp.Question && fresh) || knownPending.Contains(id))
            {
                var unowned = FollowUpEvidenceAnalysis.DistinctSuggestions(
                    FollowUpEvidenceAnalysis.UnownedCompanionSuggestions(source, self, center.Persons, center.Settings, now));
                foreach (var candidate in unowned.Where(candidate => !relevant.Any(existing => FollowUpEvidenceAnalysis.SameSourceAction(existing, candidate))))
                {
                    var saved = hidden[id].Where(existing => FollowUpEvidenceAnalysis.SameSourceAction(existing, candidate))
                        .OrderBy(existing => existing.State == FollowUpTaskState.Suggested).FirstOrDefault();
                    if (saved is null)
                    {
                        var overlapping = hidden[id].Where(existing => FollowUpEvidenceAnalysis.CanReconcileRewordedAction(existing, candidate)).Take(2).ToArray();
                        if (overlapping.Length == 1 && unowned.Count(other => FollowUpEvidenceAnalysis.ShareOriginalUtterance(overlapping[0], other)) == 1)
                            saved = overlapping[0];
                    }
                    if (saved is null) candidates.Add(candidate);
                    else if (saved.State == FollowUpTaskState.Suggested) candidates.Add(candidate with { Id = saved.Id });
                }
            }

            var ready = new List<FollowUpTask>();
            foreach (var candidate in candidates.DistinctBy(task => task.Id))
            {
                var evidence = CompanionRules.Quotes(candidate.Evidence);
                if (evidence.Length == 0) continue;
                if (CompanionRules.Question(candidate, source, center.Settings) is { } question)
                {
                    var questionId = CompanionRules.CardId(CompanionKind.Question, self.Id, candidate.Id);
                    var card = new CompanionCard(questionId,
                        CompanionKind.Question, "这件跟进是你的吗", question, now)
                    {
                        Tasks = [candidate], Evidence = evidence, QuestionReason = question
                    };
                    questions[candidate.Id] = card;
                    if (fresh || pendingQuestions.Contains(questionId)) result.Add(card);
                }
                else if (candidate.Direction == FollowUpDirection.Promised) ready.Add(candidate);
            }

            if (stamp.AfterMeeting && !version.IsManualEdit && !source.Provisional && ready.Count > 0
                && fresh)
            {
                result.Add(new(CompanionRules.CardId(CompanionKind.AfterMeeting, self.Id, id.ToString("N")),
                    CompanionKind.AfterMeeting, AfterTitle(ready.Count), source.Meeting.Title, now)
                {
                    Tasks = ready,
                    Evidence = CompanionRules.Quotes(ready.SelectMany(task => task.Evidence))
                });
            }
        }
        return new(result, questions);
    }

    private async Task<CompanionCard> BuildWrapUpAsync(FollowUpCenter center, IReadOnlyList<MeetingSummary> meetings,
        DateOnly day, TimeZoneInfo zone, DateTimeOffset now, CompanionSettings settings, CancellationToken ct)
    {
        var self = center.Settings.SelfPersonId;
        var tomorrow = day.AddDays(1);
        var todayMeetings = meetings.Where(meeting => meeting.StartUtc is { } start && start <= now
                && CompanionRules.Day(start, zone) == day && (CompanionRules.MeetingEnd(meeting) <= now
                    || CompanionRules.MeetingEnd(meeting) is null && meeting.IsComplete))
            .OrderBy(meeting => meeting.StartUtc).ToArray();
        var sourceLookup = (await followUps.LoadMeetingsAsync(todayMeetings, ct).ConfigureAwait(false))
            .ToDictionary(source => source.Meeting.Id);
        var meetingFacts = todayMeetings.Select(meeting =>
        {
            var source = sourceLookup.GetValueOrDefault(meeting.Id);
            var evidence = source is null ? [] : CompanionRules.Quotes(source.Source.Lines.Select(line => source.Cite(line))).Take(1).ToArray();
            return CompanionRules.MeetingFact(meeting, evidence);
        }).ToArray();
        var startToday = CompanionRules.At(day, TimeOnly.MinValue, zone);
        var additions = Read(db => db.CompanionHistory(self, startToday).Where(history => history.Kind == CompanionChangeKind.Accepted
            && history.AtUtc <= now).DistinctBy(history => history.TaskId).ToArray(), () => []);
        var taskLookup = center.Tasks.ToDictionary(task => task.Id, StringComparer.Ordinal);
        var newTasks = additions.Where(item => taskLookup.ContainsKey(item.TaskId))
            .Select(item => CompanionRules.TaskFact(taskLookup[item.TaskId], item.AtUtc)).ToArray();
        var scheduled = center.Schedule.Where(schedule => schedule.OwnerPersonId == self && CompanionRules.Day(schedule.StartsUtc, zone) == tomorrow)
            .Select(schedule => new CompanionFact("schedule:" + schedule.Id.ToString("N"), schedule.Title, schedule.StartsUtc,
                schedule.PriorMeetingId, [], ScheduleId: schedule.Id));
        var dueTomorrow = center.Tasks.Where(task => task.State == FollowUpTaskState.Open && task.DueUtc is { } due
                && CompanionRules.Day(due, zone) == tomorrow && task.Evidence.Any(CompanionRules.HasQuote))
            .Select(task => CompanionRules.TaskFact(task, task.DueUtc));
        var first = scheduled.Concat(dueTomorrow).OrderBy(item => item.TimeUtc).FirstOrDefault();
        var overdue = center.Tasks.Where(task => CompanionRules.Overdue(task, now) && task.Evidence.Any(CompanionRules.HasQuote))
            .OrderBy(task => task.DueUtc).ToArray();
        var habit = (await CollectHabitsAsync(center, meetings, now, ct).ConfigureAwait(false)).FirstOrDefault();
        var wrap = new CompanionWrapUp(meetingFacts.Length, newTasks.Length, first, habit)
        {
            LocalDay = day, Meetings = meetingFacts,
            NewTasks = newTasks, WeeklyPraise = followUps.WeeklyPraise(center.Settings, settings, day, zone, now)
        };
        return new(WrapId(self, day), CompanionKind.WrapUp, "今天收个尾", WrapBody(wrap, overdue.Length), now)
        {
            Tasks = overdue, Evidence = WrapEvidence(wrap, overdue), WrapUp = wrap
        };
    }

    private static string WrapId(Guid? self, DateOnly day) =>
        CompanionRules.CardId(CompanionKind.WrapUp, self, day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));

    private static string WrapBody(CompanionWrapUp wrap, int outstanding, string day = "今天") =>
        $"{day} {wrap.MeetingCount} 场会议，新增 {wrap.NewTaskCount} 项跟进。\n"
        + (outstanding > 0 ? $"还有 {outstanding} 项到期待处理。" : "没有到期待处理的跟进。");

    private static string AfterTitle(int count) => $"这场有 {count} 件看起来是你的";

    private static FollowUpEvidence[] WrapEvidence(CompanionWrapUp wrap, IEnumerable<FollowUpTask> tasks) =>
        CompanionRules.Quotes(wrap.Meetings.SelectMany(item => item.Evidence).Concat(wrap.NewTasks.SelectMany(item => item.Evidence))
            .Concat(wrap.FirstTomorrow?.Evidence ?? []).Concat(wrap.Habit?.Evidence ?? []).Concat(tasks.SelectMany(item => item.Evidence)));

    private static Guid? CurrentProfile(FollowUpRepository.Session db) => db.Settings()?.SelfPersonId;

    private T Read<T>(Func<FollowUpRepository.Session, T> action, Func<T> empty) =>
        repository.Read(db => reviewOnly && !db.CompanionTablesExist() ? empty() : action(db), empty);

    private static SourceStamp MeetingStamp(MeetingSummary meeting) => new(meeting.Id, meeting.CurrentVersionId, meeting.Title,
        meeting.StartUtc, meeting.NeedsUpdate, meeting.IsProvisionalMinutes, meeting.MinutesPresentationVersion);

    private sealed record SourceStamp(Guid Id, Guid? VersionId, string Title, DateTimeOffset? StartUtc,
        bool NeedsUpdate, bool Provisional, string? SourceRevision);
    private sealed record MeetingAssessment(IReadOnlyList<CompanionCard> Cards, IReadOnlyDictionary<string, CompanionCard> Questions);
    private sealed record AnalysisStamp(FollowUpSettings Profile, bool AfterMeeting, bool Question, SourceStamp[] Meetings)
    {
        internal bool Matches(AnalysisStamp current) => Profile == current.Profile && AfterMeeting == current.AfterMeeting
            && Question == current.Question && Meetings.SequenceEqual(current.Meetings);
    }
}
