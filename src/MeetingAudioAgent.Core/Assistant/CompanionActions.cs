using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

public sealed partial class CompanionService
{
    public async Task<bool> ConfirmAllAsync(string cardId, CancellationToken ct = default)
    {
        var card = ReadCard(cardId);
        if (card is not { Kind: CompanionKind.AfterMeeting, State: CompanionCardState.Pending }) return false;
        var center = await followUps.GetCenterAsync(ct).ConfigureAwait(false);
        var now = UtcNow;
        var source = await FindSourceAsync(card, ct).ConfigureAwait(false);
        if (source is null) throw new InvalidOperationException("原话已不可用，请刷新后查看。");

        var candidates = card.Tasks.Select(task => center.Tasks.FirstOrDefault(current => current.Id == task.Id)).ToArray();
        if (candidates.Length == 0 || candidates.Any(task => task is not { State: FollowUpTaskState.Suggested, Direction: FollowUpDirection.Promised }
                || CompanionRules.Question(task, source, center.Settings) is not null || !CurrentEvidence(source, task)))
            throw new InvalidOperationException("待确认的事项已变化，请逐条查看。");
        ct.ThrowIfCancellationRequested();
        return repository.Write(db =>
        {
            if (CurrentPendingCard(db, card) is not { } current) return false;
            var changes = candidates.Select(candidate =>
            {
                var task = followUps.CurrentTask(db, candidate!.Id);
                if (!SameTask(task, candidate with { Project = task.Project }))
                    throw new InvalidOperationException("待确认的事项已变化，请逐条查看。");
                var accepted = FollowUpService.AcceptSuggestion(db, task, FollowUpDirection.Promised, CompanionRules.SuggestedDue(task));
                return FollowUpService.SaveTaskChange(db, task, accepted, now);
            }).ToArray();
            SaveResolution(db, current, changes, CompanionCardState.Processed, now);
            return true;
        });
    }

    public Task<bool> DeclineQuestionAsync(string cardId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var card = ReadCard(cardId);
        if (card is not { Kind: CompanionKind.Question, State: CompanionCardState.Pending, VoicePersonId: null })
            return Task.FromResult(false);
        return Task.FromResult(repository.Write(db =>
        {
            if (CurrentPendingCard(db, card) is not { } current) return false;
            var before = current.Tasks.Single();
            var task = followUps.CurrentTask(db, before.Id);
            if (task.State != FollowUpTaskState.Suggested || !task.IsCurrent
                || !SameTask(task, before with { Project = task.Project })) return false;
            var now = UtcNow;
            var change = FollowUpService.SaveTaskChange(db, task,
                FollowUpService.ChangeTaskState(task, FollowUpTaskState.Dismissed), now);
            SaveResolution(db, current with { QuestionDeclined = true }, [change], CompanionCardState.Processed, now);
            return true;
        }));
    }

    public async Task<bool> AnswerAsync(string cardId, Guid? ownerPersonId, CancellationToken ct = default)
    {
        var card = ReadCard(cardId);
        if (card is not { Kind: CompanionKind.Question, VoicePersonId: null }) return false;
        var declined = card is { State: CompanionCardState.Processed, QuestionDeclined: true, CanUndo: true };
        if (card.State != CompanionCardState.Pending && !declined) return false;
        if (ownerPersonId is null)
        {
            if (declined) return false;
            Ignore(cardId);
            return true;
        }

        var center = await followUps.GetCenterAsync(ct).ConfigureAwait(false);
        var person = center.Persons.FirstOrDefault(item => item.Id == ownerPersonId)
            ?? throw new InvalidOperationException("这位同事的档案已不可用，请重新选择。");
        var source = await FindSourceAsync(card, ct).ConfigureAwait(false);
        var before = card.Tasks.Single();
        if (source is null || !CurrentEvidence(source, before))
            throw new InvalidOperationException("原话已变化，请刷新后查看。");
        var now = UtcNow;
        ct.ThrowIfCancellationRequested();
        return repository.Write(db =>
        {
            var current = declined ? db.CompanionCard(CurrentProfile(db), card.Id) : CurrentPendingCard(db, card);
            if (current is null) return false;
            var task = followUps.CurrentTask(db, before.Id);
            var suggestion = task;
            if (declined)
            {
                if (current is not { State: CompanionCardState.Processed, QuestionDeclined: true, CanUndo: true }
                    || person.Id == task.SelfPersonId
                    || db.CompanionUndo(card.Id) is not [var rejection] || !SameTask(rejection.After, task)) return false;
                suggestion = rejection.Before;
                // Replace the rejected snapshot within this transaction so same-source deduplication can still run.
                db.SaveTask(suggestion);
            }
            else if (!SameTask(task, before with { Project = task.Project }))
                throw new InvalidOperationException("负责人或原话已变化，请刷新后查看。");
            var direction = person.Id == task.SelfPersonId ? FollowUpDirection.Promised : FollowUpDirection.Waiting;
            var accepted = FollowUpService.AcceptSuggestion(db, suggestion, direction, CompanionRules.SuggestedDue(suggestion)) with
            {
                Owner = person.Name,
                OwnerIdentity = FollowUpEvidenceAnalysis.PersonKey(person.Id),
                ReviewReason = task.ProposedDeadline is { DueUtc: null } deadline ? deadline.Note : null
            };
            var change = FollowUpService.SaveTaskChange(db, suggestion, accepted, now) with { Before = task };
            SaveResolution(db, current with { QuestionDeclined = false }, [change], CompanionCardState.Processed, now);
            return true;
        });
    }

    public Task<bool> ApplyWrapUpAsync(string cardId, string taskId, FollowUpUpdateKind kind, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var now = UtcNow;
        var profile = followUps.ReadProfileIdentity();
        var zone = MeetingTime.GetTimeZone(profile.TimeZoneId);
        var tomorrow = CompanionRules.Day(now, zone).AddDays(1);
        return Task.FromResult(repository.Write(db =>
        {
            if (db.CompanionCard(profile.SelfPersonId, cardId) is not { Kind: CompanionKind.WrapUp,
                    State: CompanionCardState.Pending } card || !card.Tasks.Any(task => task.Id == taskId)) return false;
            var task = followUps.CurrentTask(db, taskId);
            if (!CompanionRules.Overdue(task, now)) throw new InvalidOperationException("这项跟进的状态已变化，请刷新后查看。");
            var after = kind switch
            {
                FollowUpUpdateKind.Complete => FollowUpService.ChangeTaskState(task, FollowUpTaskState.Completed),
                FollowUpUpdateKind.Reschedule => FollowUpService.WithDue(task, CompanionRules.At(tomorrow, profile.DefaultDueTime, zone)),
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
            var change = FollowUpService.SaveTaskChange(db, task, after, now);
            card = SyncCard(db, card, now, questions: null, insert: false);
            SaveResolution(db, card, [change], CompanionCardState.Pending, now);
            return true;
        }));
    }

    public Task<bool> UndoAsync(string cardId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(repository.Write(db =>
        {
            if (db.CompanionCard(CurrentProfile(db), cardId) is not { CanUndo: true } card) return false;
            var undo = db.CompanionUndo(cardId);
            if (undo.Length == 0) return false;
            foreach (var change in undo)
            {
                var task = followUps.CurrentTask(db, change.After.Id);
                if (!SameTask(task, change.After))
                    throw new InvalidOperationException("事项已有新的变更，无法覆盖，请到跟进中查看。");
            }
            foreach (var change in undo)
            {
                db.SaveTask(change.Before);
                foreach (var id in change.HistoryIds) db.RemoveCompanionChange(id);
            }
            card = card.QuestionDeclined
                ? card with { CanUndo = false, QuestionDeclined = false, State = CompanionCardState.Pending }
                : card with { CanUndo = false };
            if (card.Kind == CompanionKind.WrapUp && card.WrapUp is { } wrap)
            {
                var tasks = card.Tasks.Concat(undo.Select(change => change.Before)).DistinctBy(task => task.Id)
                    .OrderBy(task => task.DueUtc).ToArray();
                card = card with { Tasks = tasks, Body = WrapBody(wrap, tasks.Length), Evidence = WrapEvidence(wrap, tasks) };
            }
            db.SaveCompanionCard(card);
            db.SaveCompanionUndo(cardId, []);
            return true;
        }));
    }

    private static CompanionCard? CurrentPendingCard(FollowUpRepository.Session db, CompanionCard before)
    {
        var current = db.CompanionCard(CurrentProfile(db), before.Id);
        return current is { State: CompanionCardState.Pending } && SameTasks(before.Tasks, current.Tasks) ? current : null;
    }

    private static void SaveResolution(FollowUpRepository.Session db, CompanionCard card, CompanionTaskChange[] changes,
        CompanionCardState state, DateTimeOffset now)
    {
        db.SaveCompanionUndo(card.Id, changes);
        db.SaveCompanionCard(card with { State = state, ReadAtUtc = card.ReadAtUtc ?? now, CanUndo = changes.Length > 0 });
    }

    private async Task<FollowUpMeetingEvidence?> FindSourceAsync(CompanionCard card, CancellationToken ct)
    {
        var id = card.Evidence.FirstOrDefault()?.MeetingId;
        var summaries = await Task.Run(() => getSummaries(ct), ct).ConfigureAwait(false);
        return await followUps.LoadMeetingsAsync(summaries.Where(summary => summary.Id == id).ToArray(), ct).ConfigureAwait(false)
            is { Count: > 0 } meetings ? meetings[0] : null;
    }

    private static bool CurrentEvidence(FollowUpMeetingEvidence source, FollowUpTask task) =>
        task.Evidence.Count > 0 && task.Evidence.All(item => source.Resolve([item.LineId]).Any(line =>
            line.UtteranceId == item.UtteranceId && source.Original(line) == item.OriginalText));

    private static bool SameTask(FollowUpTask left, FollowUpTask right) =>
        left with { Evidence = right.Evidence, Activities = right.Activities, NameLinks = null } == right with { NameLinks = null }
        && left.Evidence.SequenceEqual(right.Evidence) && left.Activities.SequenceEqual(right.Activities);

    private static bool SameTasks(IReadOnlyList<FollowUpTask> left, IReadOnlyList<FollowUpTask> right) =>
        left.Count == right.Count && left.Zip(right).All(pair => SameTask(pair.First, pair.Second));

    private static void RefreshExisting(FollowUpRepository.Session db, Guid? profile, DateTimeOffset now,
        IReadOnlyDictionary<string, CompanionCard>? questions, IReadOnlySet<Guid> deleted)
    {
        foreach (var card in db.PendingCompanionCards(profile))
        {
            if (card.VoicePersonId.HasValue || !HasVisibleCardSource(card, deleted)) continue;
            var updated = SyncCard(db, card, now, questions, insert: false);
            if (updated == card) continue;
            if (updated.State == CompanionCardState.Pending && updated.Kind == CompanionKind.Question
                && updated.Tasks[0] is { CompanionQuestionCandidate: true } candidate)
                db.SaveTask(candidate);
            db.SaveCompanionCard(updated);
        }
    }

    private static CompanionCard SyncCard(FollowUpRepository.Session db, CompanionCard card, DateTimeOffset now,
        IReadOnlyDictionary<string, CompanionCard>? questions, bool insert)
    {
        if (card.VoicePersonId.HasValue || card.Kind is CompanionKind.WeeklyReview or CompanionKind.CommitmentMention) return card;
        if (card.Kind == CompanionKind.Question)
        {
            var question = card.Tasks.Single();
            var latest = questions?.GetValueOrDefault(question.Id);
            if (questions is not null && latest is null) return card with { State = CompanionCardState.Ignored, Tasks = [], Evidence = [] };
            var stored = db.Task(question.Id);
            if (stored is null) return insert && question.CompanionQuestionCandidate ? card
                : card with { State = CompanionCardState.Ignored, Tasks = [], Evidence = [] };
            if (stored.State != FollowUpTaskState.Suggested || !stored.IsCurrent)
                return card with { State = CompanionCardState.Ignored, Tasks = [], Evidence = [] };
            var current = stored.CompanionQuestionCandidate ? latest?.Tasks[0] ?? question
                : stored with { Project = question.Project };
            current = current with { UpdatedAtUtc = stored.UpdatedAtUtc };
            var reason = latest?.QuestionReason ?? card.QuestionReason;
            return SameTask(current, question) && reason == card.QuestionReason ? card
                : card with { Tasks = [current], Evidence = CompanionRules.Quotes(current.Evidence), QuestionReason = reason, Body = reason ?? card.Body };
        }

        var tasks = card.Tasks.Select(snapshot =>
            {
                var current = db.Task(snapshot.Id);
                return current is null ? null : current with { Project = snapshot.Project };
            })
            .OfType<FollowUpTask>()
            .Where(task => task.Evidence.Any(CompanionRules.HasQuote) && (card.Kind == CompanionKind.WrapUp
                ? CompanionRules.Overdue(task, now)
                : task is { IsCurrent: true, State: FollowUpTaskState.Suggested, Direction: FollowUpDirection.Promised }
                    && questions?.ContainsKey(task.Id) != true)).ToArray();
        if (card.Kind == CompanionKind.AfterMeeting)
        {
            if (tasks.Length == 0) return card with { State = CompanionCardState.Processed, Tasks = [], Evidence = [] };
            if (SameTasks(tasks, card.Tasks)) return card;
            return card with { Title = AfterTitle(tasks.Length), Tasks = tasks, Evidence = CompanionRules.Quotes(tasks.SelectMany(task => task.Evidence)) };
        }
        if (card.WrapUp is not { } wrap || SameTasks(tasks, card.Tasks)) return card;
        return card with { Body = WrapBody(wrap, tasks.Length), Tasks = tasks, Evidence = WrapEvidence(wrap, tasks) };
    }
}
