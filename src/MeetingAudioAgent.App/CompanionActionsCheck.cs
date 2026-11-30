using System.Diagnostics;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Meetings;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using Image = System.Windows.Controls.Image;
using SystemColors = System.Windows.SystemColors;

namespace MeetingAudioAgent.App;

/// <summary>Drives the production companion controls, backed by fresh local minutes and silent audio.</summary>
internal sealed partial class CompanionActionsCheck(MainWindow window, AppServices services, string folder,
    CompanionActionsCheck.Clock clock, CompanionActionsFixture.FixtureMinutesGenerator? generator)
{
    internal sealed class Clock : TimeProvider
    {
        private long utcTicks;
        public override DateTimeOffset GetUtcNow()
        {
            var captured = Interlocked.Read(ref utcTicks);
            return captured == 0 ? DateTimeOffset.UtcNow : new DateTimeOffset(captured, TimeSpan.Zero);
        }
        internal void Set(DateTimeOffset value) => Interlocked.Exchange(ref utcTicks, value.UtcTicks);
    }

    private sealed record Check(string Name, bool Pass, object? Detail = null);
    private sealed record CardState(string Id, CompanionCardState State, DateTimeOffset? ReadAtUtc,
        DateTimeOffset? PresentedAtUtc, bool Deferred, bool QuestionDeclined);
    private sealed record TaskState(string Id, FollowUpTaskState State, FollowUpDirection? Direction,
        string? Owner, DateTimeOffset? DueUtc);
    private sealed record RestartFixture(DateTimeOffset At, Guid PersonId, CompanionSettings Settings,
        IReadOnlyList<CardState> Cards, IReadOnlyList<TaskState> Tasks);

    private readonly List<Check> checks = [];
    private readonly List<string> observedCards = [];
    private readonly List<string> questionCards = [];
    private readonly List<string> screenshots = [];
    private readonly DateTimeOffset day = new(2026, 11, 25, 0, 0, 0, TimeSpan.FromHours(8));
    private CompanionService Companion => services.Companion;
    private string diagnosticPhase = "fixture-validation";

    internal static async Task<bool> RunAsync(MainWindow window, AppServices services, string folder, Clock clock,
        CompanionActionsFixture.FixtureMinutesGenerator? generator = null)
    {
        Directory.CreateDirectory(folder);
        var run = new CompanionActionsCheck(window, services, folder, clock, generator);
        try { await run.RunChecksAsync(); }
        catch (Exception ex) { run.Record(run.diagnosticPhase, false, ex.ToString()); }
        await SaveAsync(Path.Combine(folder, "ui-actions-companion.json"), new
        {
            version = typeof(App).Assembly.GetName().Version?.ToString(),
            at = DateTimeOffset.Now,
            process = Environment.ProcessId,
            clock = clock.GetUtcNow(),
            fixture = "Synthetic transcripts in the audited writable snapshot copy",
            externalModelRequests = 0,
            simulatedCaptureState = true,
            results = run.checks
        });
        return run.checks.Count > 0 && run.checks.All(check => check.Pass);
    }

    private async Task RunChecksAsync()
    {
        Require(!services.IsReviewOnly && !services.SettingsService.HasApiKey && !services.SettingsService.HasTextApiKey
            && !services.Settings.AutoGenerateMinutes && !services.Settings.AutoProcessNewRecordings
            && File.Exists(Path.Combine(services.Paths.DataRoot, "fixture-media", "synthetic-silence.wav")),
            "The companion check requires an audited writable snapshot copy with automation off.");
        var shellBefore = new { window.IsVisible, state = window.WindowState.ToString(), window.IsActive, palette = window.ActiveCommandPalette is not null };
        await UntilAsync(() => window.ActiveCommandPalette is null, "shell diagnostics returned to main window");
        if (!window.IsVisible) window.Show();
        window.WindowState = WindowState.Normal;
        window.Activate();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Record("companion-starts-in-main-window", window.IsVisible && window.WindowState == WindowState.Normal && window.IsEnabled, shellBefore);
        clock.Set(day.AddHours(15));
        var self = (await services.Voice.GetPersonsAsync()).FirstOrDefault(person => person.Name == CompanionActionsFixture.SelfName)
            ?? await services.Voice.CreatePersonAsync(CompanionActionsFixture.SelfName);
        var colleague = await services.Voice.CreatePersonAsync(CompanionActionsFixture.ColleagueName);
        var center = await services.FollowUps.GetCenterAsync();
        await services.FollowUps.SaveSettingsAsync(center.Settings with { SelfPersonId = self.Id, DesktopNotificationsEnabled = false });

        diagnosticPhase = "settings-and-quiet-hours";
        await OpenSettingsAsync();
        using var aboutLogo = WebSurface.OpenAsset("AppIconAbout.png");
        Record("about-app-logo", window.Settings.AboutLogo.Source is BitmapSource { PixelWidth: 48, PixelHeight: 48 } && aboutLogo is { CanRead: true });
        Record("pip-first-launch-talk", HasAvatar(window.Today.DayEmptyPipAvatar, "talk", 40));
        window.Today.ShowCaptureOverview(new CaptureOverview(CaptureOverviewPhase.Recording));
        Record("pip-recording-listen", window.Today.CaptureOverviewLabel.Text == "录音中"
            && HasAvatar(window.Today.CaptureOverviewPipAvatar, "listen", 40));
        Record("default-wrap-up-time", Companion.ReadSettings().WrapUpTime == new TimeOnly(18, 0));
        window.Settings.CompanionAfterMeetingLimit.Text = "1";
        window.Settings.CompanionWrapUpTime.Text = "18:10";
        window.Settings.CompanionQuietEnabled.IsChecked = true;
        window.Settings.CompanionQuietStart.Text = "14:00";
        window.Settings.CompanionQuietEnd.Text = "16:00";
        Click(window.Settings.SaveCompanionSettings);
        await UntilAsync(() => Companion.ReadSettings() is { AfterMeeting.DailyLimit: 1, QuietStart: { Hour: 14 }, QuietEnd: { Hour: 16 } },
            "quiet hours saved through Settings");

        diagnosticPhase = "offline-generation";
        var primaryId = CompanionActionsFixture.AddMeeting(services, self, colleague, 1, day.AddHours(14));
        var secondId = CompanionActionsFixture.AddMeeting(services, self, colleague, 2, day.AddHours(14).AddMinutes(15));
        var thirdId = CompanionActionsFixture.AddMeeting(services, self, colleague, 3, day.AddHours(14).AddMinutes(30));
        var inProgressId = CompanionActionsFixture.AddMeeting(services, self, colleague, 4,
            day.AddHours(16).AddMinutes(5), day.AddHours(16).AddMinutes(15));
        await GenerateLocallyAsync([primaryId]);
        await window.EvaluateCompanionAsync();
        clock.Set(day.AddHours(15).AddMinutes(2));
        await GenerateLocallyAsync([secondId, thirdId]);
        Record("one-local-generation-per-meeting", new[] { primaryId, secondId, thirdId }
            .All(id => generator!.GeneratedMeetings.GetValueOrDefault(id) == 1));
        await services.FollowUps.LinkMeetingAsync(primaryId, CompanionActionsFixture.Project);
        var during = await services.Meetings.GetMeetingAsync(inProgressId);
        Require(during.Meeting.StartUtc == day.AddHours(16).AddMinutes(5)
            && during.Meeting.EndUtc == day.AddHours(16).AddMinutes(15), "in-progress fixture time range was lost");

        diagnosticPhase = "quiet-evaluation";
        await window.EvaluateCompanionAsync();
        var pending = Companion.ReadPending();
        var first = pending.First(card => card.Kind == CompanionKind.AfterMeeting && card.Evidence.Any(e => e.MeetingId == primaryId));
        var secondary = pending.Where(card => card.Kind == CompanionKind.AfterMeeting && card.Id != first.Id).ToArray();
        Require(secondary.Length >= 1, "need another post-meeting card to exercise the daily cap");
        Record("quiet-period-queues-cards", window.ActiveCompanionCard is null && first.PresentedAtUtc is null,
            new { pending = pending.Count, firstId = first.Id });
        clock.Set(day.AddHours(16).AddMinutes(1));
        await window.EvaluateCompanionAsync(isRecording: true);
        Record("recording-suppresses-popup", window.ActiveCompanionCard is null && Companion.ReadCard(first.Id)?.PresentedAtUtc is null);
        clock.Set(day.AddHours(16).AddMinutes(10));
        await window.EvaluateCompanionAsync(isRecording: false);
        Record("ongoing-meeting-suppresses-popup", window.ActiveCompanionCard is null && Companion.ReadCard(first.Id)?.PresentedAtUtc is null);

        diagnosticPhase = "after-meeting-card";
        clock.Set(day.AddHours(16).AddMinutes(20));
        window.Navigate(AppPage.Today);
        var after = await PresentAsync(CompanionKind.AfterMeeting);
        Require(after.Tasks.Count >= 3, "post-meeting card omitted clear personal commitments");
        Record("post-meeting-one-popup", after.Id == first.Id && Companion.ReadCard(after.Id)?.PresentedAtUtc == clock.GetUtcNow()
            && secondary.All(card => Companion.ReadCard(card.Id)?.PresentedAtUtc is null), new { tasks = after.Tasks.Count });
        await Dispatcher.Yield(DispatcherPriority.Render);
        CheckFloaterGeometry();
        CheckCardStyle("会后小结", "confirm-all");
        CheckPopupAvatar(after, "note");
        await CaptureCardAsync("card-after-meeting.png");
        await CaptureCardAsync("card-with-pip.png");
        await CaptureButtonsAsync(inProgressId);
        await CheckCardEvidenceAsync("post-meeting-evidence", after);
        await ClickCardAsync("review");
        await UntilAsync(() => CurrentPage == AppPage.Assistant, "open follow-up review from card");
        Record("post-meeting-review", true);
        await OpenCardAsync(after.Id);
        await ClickCardAsync("later");
        await UntilAsync(() => Companion.ReadCard(after.Id)?.Deferred == true && window.ActiveCompanionCard?.Id != after.Id, "card deferred durably");
        window.Navigate(AppPage.Today);
        await UntilAsync(async () => window.TodayWeb is { IsShown: true } today
            && await today.EvalAsync($"!!document.querySelector({JsString(TodayCardSelector(after.Id))})") == "true", "pending card in Today");
        var todayWeb = window.TodayWeb!;
        var totalPending = Companion.ReadPending().Count;
        Require(totalPending > 3, "the fixture needs more than three pending cards");
        var previewSelector = JsString(TodayCardSelector(after.Id));
        await UntilAsync(async () => await todayWeb.EvalAsync($$"""
            (() => {
              const row = document.querySelector({{previewSelector}});
              const img = row?.querySelector('img');
              return img?.getAttribute('src') === 'pip/note-28.png' && img.naturalWidth === 28 &&
                  /^Pip · \d{2}:\d{2}$/.test(row.querySelector('.now-text strong').nextElementSibling.textContent);
            })()
            """) == "true", "Pip recorded avatar rendered in Today");
        Record("pip-today-note-compact", true);
        Record("today-preview-three-with-unread-hint", await todayWeb.EvalAsync($"""
            document.querySelectorAll('#nowList button[data-card]').length === 3 &&
            !document.querySelector({previewSelector}).querySelector('.now-dot.unread') &&
            Array.from(document.querySelectorAll('#nowList button[data-card]'))
              .some(row => row.title.includes('未读') && !!row.querySelector('.now-dot.unread')) &&
            document.querySelector('#nowAll').textContent.includes('全部 {totalPending} 条') &&
            !['auto', 'scroll'].includes(getComputedStyle(document.querySelector('#nowList')).overflowY)
            """) == "true");
        await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, "today-now.png"));
        screenshots.Add("today-now.png");
        await todayWeb.EvalAsync("document.querySelector('#nowAll').click(); true");
        await UntilAsync(async () => await todayWeb.EvalAsync($"""
            document.querySelector('#nowDialog').open &&
            document.querySelectorAll('#nowDialogList button[data-card]').length === {totalPending}
            """) == "true", "all pending cards dialog");
        Record("today-all-pending", true, new { total = totalPending, preview = 3 });
        var dialogCardSelector = JsString(TodayCardSelector(after.Id, "#nowDialogList"));
        await todayWeb.EvalAsync($"document.querySelector({dialogCardSelector}).click(); true");
        await UntilAsync(() => window.ActiveCompanionCard?.Id == after.Id, "Today card returns to matching popup");
        Record("today-pending-and-resume", Companion.ReadCard(after.Id)?.ReadAtUtc is not null);
        window.WindowState = WindowState.Minimized;
        await window.ActivateCompanionNotificationAsync(after.Id);
        Record("background-notification-activation-route", window.WindowState != WindowState.Minimized
            && CurrentPage == AppPage.Today && window.ActiveCompanionCard?.Id == after.Id, "shared notification click handler");
        await ClickTaskOperationAsync("confirm-all", after.Tasks, task => task.State == FollowUpTaskState.Open);
        Record("post-meeting-confirm-all", Companion.ReadCard(after.Id)?.State == CompanionCardState.Processed);
        await ClickTaskOperationAsync("undo", after.Tasks, task => task.State == FollowUpTaskState.Suggested);
        Record("post-meeting-undo-all", Companion.ReadCard(after.Id) is { State: CompanionCardState.Processed, CanUndo: false });
        foreach (var task in after.Tasks)
            await services.FollowUps.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, task.ProposedDeadline?.DueUtc);
        observedCards.Add(after.Id);

        diagnosticPhase = "question-cards";
        var firstQuestion = await PresentAsync(CompanionKind.Question);
        Require(firstQuestion.Evidence.All(item => item.MeetingId == primaryId),
            "new question reminder should refer to recent synthetic minutes");
        CheckCardStyle("提问", "mine");
        CheckPopupAvatar(firstQuestion, "question");
        Record("question-other-label", CardButtons().Any(button => Equals(button.Tag, "other")
            && ButtonText(button) == "不是我的"));
        await CaptureCardAsync("card-question.png");
        await CheckCardEvidenceAsync("question-original-and-time", firstQuestion);
        await PlayQuestionAsync();
        await AnswerQuestionAsync(firstQuestion);

        var secondQuestion = await PresentAsync(CompanionKind.Question);
        await ClickCardAsync("other");
        Record("not-mine-immediately-hides-question", window.ActiveCompanionCard is null && window.CompanionCardVisual is null);
        await UntilAsync(() => window.StatusSecondary.IsVisible && window.StatusUndo.IsVisible
            && Companion.ReadCard(secondQuestion.Id) is { QuestionDeclined: true }, "optional assignment link after not mine");
        Record("not-mine-receipt-offers-optional-assignment", ButtonText(window.StatusSecondary) == "指定给…"
            && !window.CompanionNowRows.Any(row => row.Id == secondQuestion.Id));
        Click(window.StatusSecondary);
        await UntilAsync(() => CardButtons().Any(button => button.IsEnabled && IsPersonButton(button, colleague.Id))
            || CardButtons().Any(button => button.IsEnabled && Equals(button.Tag, "people-next")), "optional owner's picker");
        while (!CardButtons().Any(button => IsPersonButton(button, colleague.Id))
            && CardButtons().FirstOrDefault(button => button.IsEnabled && Equals(button.Tag, "people-next")) is { } next)
        {
            Click(next);
            await Dispatcher.Yield(DispatcherPriority.Render);
        }
        var colleagueChoice = CardButtons().FirstOrDefault(button => IsPersonButton(button, colleague.Id))
            ?? throw new InvalidOperationException("the selected person is missing from the paginated picker");
        Click(colleagueChoice);
        await WaitForTaskAsync(secondQuestion.Tasks.Single().Id,
            task => task.State == FollowUpTaskState.Open && task.Direction == FollowUpDirection.Waiting
                && task.Owner == colleague.Name, "selected owner written back");
        await CloseReceiptAsync(secondQuestion.Id);
        Record("question-choose-person", true);
        questionCards.Add(secondQuestion.Id);

        var thirdQuestion = await PresentAsync(CompanionKind.Question);
        await ClickCardAsync("skip");
        await UntilAsync(() => Companion.ReadCard(thirdQuestion.Id)?.State != CompanionCardState.Pending, "question skip saved");
        Record("question-skip", true);
        questionCards.Add(thirdQuestion.Id);
        await window.EvaluateCompanionAsync();
        var remainingQuestions = Companion.ReadPending().Where(card => card.Kind == CompanionKind.Question).ToArray();
        Record("daily-question-limit", questionCards.Count == 3 && remainingQuestions.Length > 0
            && remainingQuestions.All(card => card.PresentedAtUtc is null)
            && window.ActiveCompanionCard?.Kind != CompanionKind.Question,
            new { remaining = remainingQuestions.Length });
        Record("daily-meeting-limit", secondary.All(card => Companion.ReadCard(card.Id)?.PresentedAtUtc is null));
        Require(remainingQuestions.Length > 0, "need an unpresented fourth question to test a negative answer without assignment");
        var declined = remainingQuestions[0];
        await OpenCardAsync(declined.Id);
        await ClickCardAsync("other");
        await UntilAsync(() => window.StatusUndo.IsVisible && Companion.ReadCard(declined.Id) is { QuestionDeclined: true }, "not-mine undo appears");
        Click(window.StatusUndo);
        await UntilAsync(() => window.ActiveCompanionCard?.Id == declined.Id && Companion.ReadCard(declined.Id) is { State: CompanionCardState.Pending },
            "undo reopens question");
        Record("not-mine-undo-restores-question", true);
        await ClickCardAsync("other");
        await UntilAsync(() => Companion.ReadCard(declined.Id) is { QuestionDeclined: true }, "repeat decline saved");
        await window.EvaluateCompanionAsync();
        Record("not-mine-persists-without-assignment", Companion.ReadPending().All(card => card.Id != declined.Id)
            && (await services.FollowUps.ReadStoredCenterAsync()).Tasks.Single(task => task.Id == declined.Tasks.Single().Id).State == FollowUpTaskState.Dismissed);
        observedCards.Add(declined.Id);

        diagnosticPhase = "silence-action-and-settings";
        await OpenCardAsync(secondary[0].Id);
        await ClickCardAsync("less");
        await UntilAsync(() => (Companion.ReadSettings().AfterMeeting is { Enabled: false } or { DailyLimit: < 1 })
            && window.ActiveCompanionCard is null, "less reminder stored");
        Record("card-less-reminders", true);
        await OpenSettingsAsync();
        window.Settings.CompanionQuestionEnabled.IsChecked = false;
        Click(window.Settings.SaveCompanionSettings);
        await UntilAsync(() => !Companion.ReadSettings().Question.Enabled, "question switch persisted");
        clock.Set(day.AddDays(1).AddHours(9));
        await window.EvaluateCompanionAsync();
        Record("settings-questions-off", window.ActiveCompanionCard?.Kind != CompanionKind.Question
            && remainingQuestions.All(card => Companion.ReadCard(card.Id)?.PresentedAtUtc is null));
        clock.Set(day.AddHours(16).AddMinutes(30));

        diagnosticPhase = "habit-provenance";
        var historic = await services.FollowUps.ReadStoredCenterAsync();
        var incoming = historic.Tasks.First(task => task.Title == "提交回归试跑报告"
            && task.Evidence.Any(e => e.MeetingId == primaryId));
        await services.FollowUps.AcceptTaskAsync(incoming.Id, FollowUpDirection.Waiting, incoming.ProposedDeadline?.DueUtc);
        var movedDue = day.AddHours(17).AddMinutes(40);
        foreach (var task in after.Tasks.Take(3)) await services.FollowUps.SetDueAsync(task.Id, movedDue);
        var habits = await Companion.GetHabitsAsync();
        Require(habits.Count >= 2, "need a behavior pattern and a meeting-time pattern");
        Record("habits-multiple-supported-patterns", habits.Count >= 2 && habits.All(habit => habit.Samples.Count >= 3
            && habit.Evidence.Count > 0 && habit.Evidence.All(HasEvidence)), new { habits = habits.Count });
        await CheckRescheduleSuggestionAsync(after.Tasks[0].Id);
        foreach (var task in secondary.SelectMany(card => card.Tasks).DistinctBy(task => task.Id))
            await services.FollowUps.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, day.AddHours(18));

        diagnosticPhase = "person-memory";
        var sampleId = CompanionActionsFixture.AddVoiceSample(services, colleague.Id, primaryId, clock.GetUtcNow());
        var selfSampleId = CompanionActionsFixture.AddVoiceSample(services, self.Id, primaryId, clock.GetUtcNow());
        await CheckPersonAsync(colleague.Id, sampleId);
        await CheckMeAsync(self.Id, selfSampleId);

        diagnosticPhase = "workday-wrap-up";
        var schedule = await services.FollowUps.SaveScheduleAsync(new(Guid.Empty, CompanionActionsFixture.ScheduleTitle,
            day.AddDays(1).AddHours(9), primaryId));
        clock.Set(day.AddHours(18).AddMinutes(9));
        await window.EvaluateCompanionAsync();
        Record("wrap-up-waits-until-configured-time", !Companion.ReadPending().Any(card => card.Kind == CompanionKind.WrapUp));
        clock.Set(day.AddHours(18).AddMinutes(12));
        var wrap = await PresentAsync(CompanionKind.WrapUp);
        var snapshot = wrap.WrapUp ?? throw new InvalidOperationException("wrap-up payload missing");
        Record("after-hours-wrap-up", snapshot.MeetingCount == 4 && snapshot.NewTaskCount >= 3
            && snapshot.FirstTomorrow?.ScheduleId == schedule.Id && wrap.Tasks.Count > 3
            && snapshot.Habit is not null,
            new { snapshot.MeetingCount, snapshot.NewTaskCount, dueTasks = wrap.Tasks.Count, firstTomorrow = snapshot.FirstTomorrow?.Text });
        CheckCardStyle("下班收尾", "wrap-done");
        CheckPopupAvatar(wrap, "rest");
        Record("wrap-up-preview-limit", CardButtons().Count(button =>
                button.Tag is string tag && tag.StartsWith("wrap-complete:", StringComparison.Ordinal)) == 3
            && CardButtons().Any(button => Equals(button.Tag, "wrap-more")
                && ButtonText(button) == $"还有 {wrap.Tasks.Count - 3} 项 ›"));
        await CaptureCardAsync("card-wrapup.png");
        await CheckCardEvidenceAsync("wrap-up-originals", wrap);
        await ClickCardAsync("wrap-more");
        await UntilAsync(() => CurrentPage == AppPage.Assistant, "open all due items from wrap-up");
        Record("wrap-up-overflow-opens-follow-ups", true);
        await UntilAsync(async () => window.FollowUpsWeb is { IsShown: true } followUps && await followUps.EvalAsync("""
            (() => {
              const header = document.querySelector('.reminder-heading');
              const img = header?.querySelector('img');
              return img?.getAttribute('src') === 'pip/remind-40.png' && img.naturalWidth === 40 &&
                  /^Pip · \d{2}:\d{2}$/.test(header.querySelector('p').textContent);
            })()
            """) == "true", "Pip due-reminder avatar rendered in Follow-Ups");
        Record("pip-due-reminder", HasAvatar(window.Assistant.ReminderPipAvatar, "remind", 40));
        await OpenCardAsync(wrap.Id);
        await ClickCardAsync("tomorrow");
        await UntilAsync(() => CurrentPage == AppPage.Minutes && window.Minutes.MeetingId == primaryId, "tomorrow's linked meeting");
        Record("wrap-up-opens-linked-first-item", true);
        await OpenCardAsync(wrap.Id);
        var due = wrap.Tasks.Take(3).First(task => after.Tasks.Any(original => original.Id == task.Id));
        await ClickTaskOperationAsync("wrap-complete:" + due.Id, [due], task => task.State == FollowUpTaskState.Completed);
        Record("wrap-up-complete", true);
        await ClickTaskOperationAsync("undo", [due], task => task.State == FollowUpTaskState.Open);
        Record("wrap-up-complete-undo", true);
        await OpenCardAsync(wrap.Id);
        await UntilAsync(() => window.ActiveCompanionCard is { CanUndo: false }, "wrap-up refreshed after undo");
        var rescheduled = window.ActiveCompanionCard!.Tasks[0];
        await ClickTaskOperationAsync("wrap-tomorrow:" + rescheduled.Id, [rescheduled], task => task.DueUtc is { } when
            && when.ToOffset(day.Offset).Date == day.AddDays(1).Date);
        Record("wrap-up-reschedule-tomorrow", true);
        await ClickTaskOperationAsync("undo", [rescheduled], task => task.DueUtc == rescheduled.DueUtc);
        Record("wrap-up-reschedule-undo", true);
        await OpenCardAsync(wrap.Id);
        await ClickCardAsync("later");
        await UntilAsync(() => Companion.ReadCard(wrap.Id)?.Deferred == true && window.ActiveCompanionCard?.Id != wrap.Id, "wrap-up deferred");
        await window.EvaluateCompanionAsync();
        Record("wrap-up-once-and-deferred", window.ActiveCompanionCard?.Id != wrap.Id
            && Companion.ReadPending().Count(card => card.Kind == CompanionKind.WrapUp) == 1);
        observedCards.Add(wrap.Id);

        diagnosticPhase = "memory-removal";
        await CheckHabitRemovalAsync();
        await OpenSettingsAsync();
        await window.Settings.ClearCompanionMemoriesAsync();
        var forgotten = await Companion.GetPersonMemoryAsync(colleague.Id);
        Record("clear-habit-and-person-memory", (await Companion.GetHabitsAsync()).Count == 0
            && forgotten.Meetings.Count == 0 && forgotten.Topics.Count == 0 && forgotten.FromThem.Count == 0
            && forgotten.FromYou.Count == 0 && forgotten.LastMet is null
            && Companion.ReadCard(wrap.Id)?.WrapUp?.Habit is null
            && (await services.FollowUps.ReadStoredCenterAsync()).Tasks.Any(task => task.Id == due.Id));
        window.Settings.CompanionQuestionEnabled.IsChecked = true;
        var quieter = Companion.IncreaseSilence(CompanionKind.Question);
        Click(window.Settings.SaveCompanionSettings);
        await UntilAsync(() => Companion.ReadSettings().Question.Enabled, "question switch restored for restart test");
        Record("settings-preserve-concurrent-frequency-change", Companion.ReadSettings().Question.DailyLimit == quieter.Question.DailyLimit);
        Record("screenshots", screenshots.Count == 9 && screenshots.All(name =>
            new FileInfo(Path.Combine(folder, name)) is { Exists: true, Length: > 1000 }), screenshots);
        var state = observedCards.Concat(questionCards).Distinct(StringComparer.Ordinal)
            .Select(id => Companion.ReadCard(id) ?? throw new InvalidOperationException("Observed card does not exist."))
            .Select(CardSnapshot).ToArray();
        var changedTaskIds = after.Tasks.Concat(secondQuestion.Tasks).Concat(declined.Tasks).Select(task => task.Id).ToHashSet(StringComparer.Ordinal);
        var persistedTasks = (await services.FollowUps.ReadStoredCenterAsync()).Tasks.Where(task => changedTaskIds.Contains(task.Id))
            .OrderBy(task => task.Id, StringComparer.Ordinal).Select(TaskSnapshot).ToArray();
        Require(persistedTasks.Length == changedTaskIds.Count, "saved task states are missing from the original follow-up system");
        await SaveAsync(Path.Combine(folder, "companion-restart-fixture.json"),
            new RestartFixture(day.AddDays(1).AddHours(9), colleague.Id, Companion.ReadSettings(), state, persistedTasks));
    }

    private async Task GenerateLocallyAsync(IReadOnlyList<Guid> ids)
    {
        Require(generator is not null, "the diagnostics process needs the local fixture minutes generator");
        var initialUrl = services.Settings.TextApiBaseUrl;
        var initialModel = services.Settings.TextApiModel;
        var endpoint = "https://companion-fixture.invalid/v1";
        services.Settings.TextApiBaseUrl = endpoint;
        services.Settings.TextApiModel = "local-fixture";
        services.SettingsService.SaveTextApiKey("local-companion-fixture-never-sent", endpoint);
        try
        {
            foreach (var id in ids) await services.Meetings.QueueMeetingAsync(id);
            foreach (var id in ids)
                await UntilAsync(async () =>
                {
                    var detail = await services.Meetings.GetMeetingAsync(id);
                    if (detail.Status is MinutesJobState.Failed or MinutesJobState.Uncertain)
                        throw new InvalidOperationException(detail.Meeting.Error ?? "synthetic minutes failed");
                    return detail.CurrentVersion is not null;
                }, "meeting generation finished");
            // Do not reuse a concurrent overview refresh that started before generation completed.
            using var refresh = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await services.FollowUps.GetCenterAsync(refresh.Token);
        }
        finally
        {
            services.SettingsService.DeleteTextApiKey();
            services.Settings.TextApiBaseUrl = initialUrl;
            services.Settings.TextApiModel = initialModel;
        }
    }

    private async Task<CompanionCard> PresentAsync(CompanionKind kind)
    {
        await window.EvaluateCompanionAsync(isRecording: false);
        try
        {
            await UntilAsync(async () =>
            {
                if (window.ActiveCompanionCard is null) await window.EvaluateCompanionAsync(includeMeetings: false, isRecording: false);
                return window.ActiveCompanionCard?.Kind == kind;
            }, $"active {kind} popup");
        }
        catch (TimeoutException error)
        {
            var pending = Companion.ReadPending().GroupBy(card => card.Kind).ToDictionary(group => group.Key.ToString(),
                group => new { total = group.Count(), presented = group.Count(card => card.PresentedAtUtc.HasValue) });
            var status = JsonSerializer.Serialize(new
            {
                window.IsVisible, window.IsActive, window.IsEnabled, state = window.WindowState.ToString(),
                palette = window.ActiveCommandPalette is not null, active = window.ActiveCompanionCard?.Kind.ToString(),
                quiet = Companion.IsQuiet(isRecording: false), utc = Companion.UtcNow, pending
            });
            throw new TimeoutException(error.Message + Environment.NewLine + status, error);
        }
        return window.ActiveCompanionCard!;
    }

    private Task OpenCardAsync(string id) => UntilAsync(async () =>
    {
        window.WindowState = WindowState.Normal; window.Show(); window.Activate();
        await window.OpenCompanionCardAsync(id);
        return window.ActiveCompanionCard?.Id == id;
    }, "saved card opened");

    private async Task CheckCardEvidenceAsync(string name, CompanionCard card)
    {
        Require(card.Evidence.Count > 0 && card.Evidence.All(HasEvidence), "card omitted original speech, time or meeting");
        foreach (var evidence in card.Evidence)
        {
            var source = await services.Engine.GetTranscriptAsync(evidence.MeetingId);
            var utterance = source.Utterances.SingleOrDefault(line => line.Id == evidence.UtteranceId);
            Require(utterance is not null && utterance.OriginalText == evidence.OriginalText && utterance.StartMs == evidence.StartMs,
                "card evidence does not match the original transcript");
        }
        Require(!CardButtons().Any(button => Equals(button.Tag, "evidence:0")), "card evidence must start collapsed");
        await ClickCardAsync("evidence-list");
        await UntilAsync(() => CardButtons().Any(button => Equals(button.Tag, "evidence:0")), "inline card evidence");
        Require(window.CompanionCardVisual is { } visual
            && !Descendants<ScrollViewer>(visual).Any() && !Descendants<Expander>(visual).Any(),
            "expanded card uses a scroll viewer or default expander");
        await ClickCardAsync("evidence:0");
        await WaitForSourceAsync(card.Evidence[0]);
        Record(name, true, new { evidence = card.Evidence.Count });
        await OpenCardAsync(card.Id);
    }

    private async Task PlayQuestionAsync()
    {
        var play = CardButtons().FirstOrDefault(button => button.Tag is "play" or "play:0")
            ?? throw new InvalidOperationException("the question has no sentence playback control");
        await UntilAsync(() => play.IsEnabled, "question playback available");
        Click(play);
        await UntilAsync(() => Equals(play.Content, "停止试听") && play.IsEnabled, "silent cited-sentence playback");
        Click(play);
        await UntilAsync(() => Equals(play.Content, "播放这一句"), "stop cited-sentence playback");
        Record("question-play-excerpt", true);
    }

    private async Task AnswerQuestionAsync(CompanionCard card)
    {
        var id = card.Tasks.Single().Id;
        await ClickCardAsync("mine");
        await WaitForTaskAsync(id, task => task.State == FollowUpTaskState.Open && task.Direction == FollowUpDirection.Promised,
            "answer written back to the original task");
        Record("question-answer-mine", Companion.ReadCard(card.Id) is { State: CompanionCardState.Processed, CanUndo: true });
        await ClickCardAsync("undo");
        await UntilAsync(async () => Companion.ReadCard(card.Id) is { State: CompanionCardState.Processed, CanUndo: false }
            && (await services.FollowUps.ReadStoredCenterAsync()).Tasks.All(task => task.Id != id || task.State == FollowUpTaskState.Suggested),
            "undo question answer");
        Record("question-undo-keeps-no-repeat-state", true);
        questionCards.Add(card.Id);
    }

    private async Task CheckRescheduleSuggestionAsync(string taskId)
    {
        window.Navigate(AppPage.Assistant);
        await UntilAsync(() => window.FollowUpsWeb is { IsShown: true }, "follow-up menu view");
        var page = window.FollowUpsWeb!;
        var selector = JsString($".fu[data-id=\"{taskId}\"] [data-date-menu]");
        await UntilAsync(async () => await page.EvalAsync($"if (filter !== 'promised') $('[data-filter=promised]').click(); !!document.querySelector({selector})") == "true", "task date menu");
        await page.EvalAsync($"document.querySelector({selector}).click(); true");
        await UntilAsync(async () => await page.EvalAsync("!!document.querySelector('#habitSuggestion')?.getClientRects().length") == "true",
            "suggested reschedule based on observed history");
        var present = await page.EvalAsync("!!document.querySelector('#habitApply') && !!document.querySelector('#habitEvidence')");
        Record("reschedule-menu-with-habit-and-evidence", present == "true");
        await page.EvalAsync("document.querySelector('#habitEvidence').click(); true");
        await UntilAsync(async () => CurrentPage == AppPage.Transcript || await page.EvalAsync(
            "document.querySelector('#sheet')?.classList.contains('on') && !!document.querySelector('#sheetBody .quote')") == "true",
            "reschedule suggestion evidence");
        Record("reschedule-suggestion-opens-evidence", true);
    }

    private async Task CheckPersonAsync(Guid personId, Guid sampleId)
    {
        await window.ViewModel.RefreshAsync();
        var person = await Companion.GetPersonMemoryAsync(personId);
        var rows = person.Meetings.Concat(person.FromThem).Concat(person.FromYou).Concat(person.Topics)
            .Concat(person.LastMet is { } last ? [last] : []).ToArray();
        Require(person.Meetings.Count >= 3 && person.FromThem.Count > 0 && person.FromYou.Count > 0 && person.Topics.Count > 0
            && person.LastMet is not null && rows.All(row => row.Evidence.Count > 0 && row.Evidence.All(HasEvidence)),
            "person detail omitted an evidence-backed attendance, promise, topic or last meeting row");
        await window.OpenPersonMemoryAsync(personId);
        var personReady = $$"""
            !busy && selected === '{{personId}}' && loadedPerson === selected && !showingMe &&
            !!document.querySelector('#relationshipSummary') && !!document.querySelector('#relationship [data-memory-menu]')
            """;
        await UntilAsync(async () => window.PersonsWebSurface is { IsReady: true } web && await web.EvalAsync(
            personReady) == "true", "requested person's web memory");
        var browser = window.PersonsWebSurface!;
        var lastTitle = JsString(person.LastMet!.Text);
        var sharedTask = JsString(person.FromYou[0].Text);
        var previewCount = new[] { person.Meetings.Count, person.FromThem.Count, person.FromYou.Count, person.Topics.Count }
            .Sum(count => Math.Min(5, count));
        Record("person-memory-summary-and-four-groups", await browser.EvalAsync($$"""
            (() => {
              const summary = document.querySelector('#relationshipSummary');
              const labels = [...summary.querySelectorAll('.person-meta')].map(label => label.textContent);
              const groups = [...document.querySelectorAll('#relationship .person-section')];
              const links = [...document.querySelectorAll('#relationshipSummary button')];
              return labels.length === 3 && labels[0] === '最近共同会议' &&
                /^\d{4}-\d{2}-\d{2} \d{2}:\d{2}$/.test(labels[1]) && labels[2] === '共同事项' &&
                links[0]?.textContent === {{lastTitle}} && links[1]?.textContent === {{sharedTask}} &&
                groups.length === 4 && groups.every(group => group.querySelectorAll('.person-fact').length <= 5) &&
                document.querySelectorAll('#relationship [data-memory-menu]').length === {{previewCount}};
            })()
            """) == "true", new { previewCount, facts = rows.Length });
        Require(person.FromYou.Count > 5, "the relationship fixture needs more than five outgoing commitments");
        await browser.EvalAsync("document.querySelector('#relationship [data-person-more=fromYou]').click(); true");
        await UntilAsync(async () => await browser.EvalAsync($"""
            document.querySelector('#personMoreDialog').open &&
            document.querySelectorAll('#personMoreList .person-fact').length === {person.FromYou.Count}
            """) == "true", "all outgoing commitments");
        Record("person-memory-more-opens-complete-group", true);
        await browser.EvalAsync("document.querySelector('#personMoreDialog').close(); true");
        await UntilAsync(async () => await browser.EvalAsync($$"""
            loadedSamplesFor === selected && !document.querySelector('#quickVoice').hidden &&
            document.querySelector('#quickVoice').dataset.sampleId === '{{sampleId}}'
            """) == "true", "profile card with playable sample");
        Record("person-card-shares-avatar-and-exposes-correction", await browser.EvalAsync($$"""
            (() => {
              const row = document.querySelector('#peopleList [data-person="{{personId}}"]');
              const avatar = document.querySelector('#selectedAvatar .person-avatar');
              return row.querySelector('.person-avatar').textContent === avatar.textContent &&
                row.querySelector('.person-avatar').style.getPropertyValue('--hue') === avatar.style.getPropertyValue('--hue') &&
                !!row.querySelector('.avatar-frame use[href="#i-wave"]') &&
                !!document.querySelector('#quickVoice [data-person-action=pause-sample]').getClientRects().length;
            })()
            """) == "true");
        await browser.EvalAsync("document.querySelector('#quickPlay').click(); true");
        await UntilAsync(async () => window.Persons.PlayingSampleId == sampleId && await browser.EvalAsync(
            "!busy && document.querySelector('#quickPlay').dataset.personAction === 'stop-sample'") == "true", "play from person card");
        await browser.EvalAsync("document.querySelector('#quickPlay').click(); true");
        await UntilAsync(() => window.Persons.PlayingSampleId is null && window.Persons.SamplePlaybackError is null, "stop from person card");
        Record("person-card-plays-and-stops-sample", true);
        await UntilAsync(async () => await browser.EvalAsync("!busy && document.querySelector('#quickPlay').dataset.personAction === 'play-sample'") == "true",
            "profile card idle after playback");
        await CapturePeopleCardAsync(browser);
        Record("people-directory-empty-pip", await browser.EvalAsync("""
            (() => {
              const list = document.querySelector('#peopleList');
              window.savedPeopleRows = [...list.children];
              renderDirectory([]);
              $('.people-reader').hidden = true;
              const empty = document.querySelector('#peopleEmpty');
              return !empty.hidden && empty.querySelector('img').naturalWidth === 96 && !list.children.length;
            })()
            """) == "true");
        await UiTourRunner.ResizeForTourAsync(window, 96, 1366, 768);
        await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, "persons-empty.png"));
        await browser.EvalAsync("$('#peopleList').replaceChildren(...window.savedPeopleRows); delete window.savedPeopleRows; $('#peopleEmpty').hidden = true; $('.people-reader').hidden = false");
        await browser.EvalAsync("document.querySelector('#showVoiceSamples').click(); true");
        var sample = JsString($"#voiceSamples [data-sample-id=\"{sampleId}\"]");
        await UntilAsync(async () => await browser.EvalAsync($"!busy && !document.querySelector('#voiceSamples').hidden && !!document.querySelector({sample})") == "true",
            "silent sample in person voice tab");
        await browser.EvalAsync($"document.querySelector({sample}).querySelector('[data-person-action=play-sample]').click(); true");
        await UntilAsync(() => window.Persons.PlayingSampleId == sampleId, "play the original voice sample control");
        await UntilAsync(async () => await browser.EvalAsync($"!busy && !document.querySelector({sample}).querySelector('[data-person-action=stop-sample]').hidden") == "true",
            "stop sample button visible");
        await browser.EvalAsync($"document.querySelector({sample}).querySelector('[data-person-action=stop-sample]').click(); true");
        await UntilAsync(() => window.Persons.PlayingSampleId is null && window.Persons.SamplePlaybackError is null, "stop voice sample playback");
        Record("person-voice-controls-reuse-existing-player", true);
        await browser.EvalAsync("document.querySelector('#showRelationship').click(); true");
        await UntilAsync(async () => await browser.EvalAsync("!busy") == "true", "person bridge before evidence");
        var firstRow = JsString($"#relationship .person-fact[data-fact=\"{person.Meetings[0].Id}\"]");
        await browser.EvalAsync($"document.querySelector({firstRow}).querySelector('[data-memory-menu]').click(); true");
        await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, "person-memory.png"));
        screenshots.Add("person-memory.png");
        await browser.EvalAsync("document.querySelector('[data-memory-sources]').click(); true");
        await UntilAsync(async () => await browser.EvalAsync($"""
            !!document.querySelector({firstRow}).querySelector('.fact-sources [data-memory-evidence][data-source]')?.getClientRects().length
            """) == "true", "source shown from record menu");
        await browser.EvalAsync($"document.querySelector({firstRow}).querySelector('.fact-sources [data-memory-evidence][data-source]').click(); true");
        await UntilAsync(() => CurrentPage is AppPage.Transcript or AppPage.Minutes, "person memory opens linked evidence");
        Record("person-memory-menu-opens-evidence", true, new { facts = rows.Length });
        await window.OpenPersonMemoryAsync(personId);
        await UntilAsync(async () => CurrentPage == AppPage.Persons && await browser.EvalAsync(personReady) == "true",
            "requested person's web memory after evidence");
        Record("persons-no-legacy-switch", !window.Persons.IsVisible && await browser.EvalAsync(
            "!document.body.textContent.includes('切回旧版') && !document.querySelector('[data-person-action=classic]')") == "true");
        var removed = person.Meetings[0];
        var delete = JsString($"#relationship [data-memory-delete=\"{removed.Id}\"]");
        await window.PersonsWebSurface!.EvalAsync($"document.querySelector({firstRow}).querySelector('[data-memory-menu]').click(); true");
        await window.PersonsWebSurface!.EvalAsync($"document.querySelector({delete}).click(); true");
        await UntilAsync(async () => !(await Companion.GetPersonMemoryAsync(personId)).Meetings.Any(row => row.Id == removed.Id),
            "delete one person memory row");
        Record("delete-one-person-memory-record", (await Companion.GetPersonMemoryAsync(personId)).Meetings.Count > 0);
    }

    private async Task CapturePeopleCardAsync(WebSurface page)
    {
        var view = window.PersonsWebHost.Children.OfType<Microsoft.Web.WebView2.Wpf.WebView2>().Single().CoreWebView2;
        var dpi = (int)Math.Round(VisualTreeHelper.GetDpi(window).PixelsPerInchX);
        var width = (int)Math.Round(window.Width);
        var height = (int)Math.Round(window.Height);
        try
        {
            foreach (var (w, h, scale) in new[] { (900, 620, 96), (1536, 864, 120), (1366, 768, 96) })
            {
                await UiTourRunner.ResizeForTourAsync(window, scale, w, h);
                Record($"people-card-layout-{w * scale / 96}", await page.EvalAsync("""
                    (() => {
                      const page = $('.people-page'), quick = $('#quickVoice').getBoundingClientRect();
                      return page.scrollWidth <= page.clientWidth && quick.width > 0 && quick.right <= page.clientWidth;
                    })()
                    """) == "true");
            }
            await page.EvalAsync("$('.people-page').scrollTop = 0; document.activeElement.blur(); true");
            foreach (var theme in new[] { "light", "dark" })
            {
                using var palette = AppearanceResources.OverrideDarkForTesting(theme == "dark");
                await view.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", JsonSerializer.Serialize(new
                {
                    features = new[] { new { name = "prefers-color-scheme", value = theme } }
                }));
                await UntilAsync(async () => await page.EvalAsync($"matchMedia('(prefers-color-scheme: {theme})').matches") == "true", $"{theme} people palette");
                await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, $"e2a-{theme}.png"));
            }
        }
        finally
        {
            await view.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", "{}");
            await UiTourRunner.ResizeForTourAsync(window, dpi, width, height);
        }
    }

    private async Task CheckMeAsync(Guid selfId, Guid sampleId)
    {
        window.Navigate(AppPage.Assistant);
        await UntilAsync(() => Task.FromResult(window.FollowUpsWeb is { IsShown: true }), "follow-ups shown");
        var followUps = window.FollowUpsWeb!;
        Record("followups-centralizes-profile-settings-and-habits", await followUps.EvalAsync("""
            !document.body.textContent.includes('切回旧版') && !document.querySelector('#habitsSheet, #selfPick, #reminderSettings')
            """) == "true");
        // The follow-up page no longer carries a profile rail; the Me card lives on the people page.
        window.Navigate(AppPage.Persons);
        await UntilAsync(() => Task.FromResult(CurrentPage == AppPage.Persons && window.PersonsWebSurface is not null), "people page shown");
        var browser = window.PersonsWebSurface!;
        await UntilAsync(async () => await browser.EvalAsync("!!document.querySelector('#meCard')") == "true", "me card rendered");
        await browser.EvalAsync("document.querySelector('#meCard').click(); true");
        await UntilAsync(async () => CurrentPage == AppPage.Persons && await browser.EvalAsync($$"""
            selected === '{{selfId}}' && document.querySelector('#meCard').getAttribute('aria-current') === 'true' &&
            !!document.querySelector('#voiceSamples [data-sample-id="{{sampleId}}"]') &&
            !!document.querySelector('#habitsList .habit-card') &&
            document.querySelector('#relationship').textContent.includes('我答应的事') &&
            document.querySelector('#relationship').textContent.includes('别人答应我的事')
            """) == "true", "people page opens central Me detail");
        Record("me-card-pinned-colored-and-unique", await browser.EvalAsync($$"""
            (() => {
              const card = document.querySelector('#meCard');
              const personAvatar = card.querySelector('.person-avatar');
              const otherAvatar = document.querySelector('#peopleList .person-avatar');
              const next = card.nextElementSibling?.id === 'meBadges' ? card.nextElementSibling.nextElementSibling : card.nextElementSibling;
              return next === document.querySelector('.people-sidebar') &&
                personAvatar.offsetWidth > otherAvatar.offsetWidth && !!card.querySelector('.avatar-frame use[href="#i-wave"]') &&
                !card.querySelector('#meProfile') &&
                ['#mePromised', '#meWaiting'].every(id => {
                  const count = card.querySelector(id).textContent;
                  return /^\d+$/.test(count);
                }) &&
                document.querySelector('#personName').textContent === '{{CompanionActionsFixture.SelfName}}' &&
                !document.querySelector('#peopleList [data-person="{{selfId}}"]') &&
                !!document.querySelector('#mySettings [data-person-action=reminder-settings]').getClientRects().length &&
                !!document.querySelector('#mySettings [data-person-action=quiet-settings]').getClientRects().length &&
                !!document.querySelector('#personAliases').getClientRects().length;
            })()
            """) == "true");
        var previousDpi = (int)Math.Round(System.Windows.Media.VisualTreeHelper.GetDpi(window).PixelsPerInchX);
        var previousWidth = (int)Math.Round(window.Width);
        var previousHeight = (int)Math.Round(window.Height);
        try
        {
            await UiTourRunner.ResizeForTourAsync(window, 96, 1320, 1000);
            await browser.EvalAsync("document.querySelector('.people-page').scrollTop = 0; true");
            var settle = Stopwatch.StartNew();
            while (settle.Elapsed < TimeSpan.FromSeconds(5) && window.StatusPanel.IsVisible)
                await Task.Delay(100);
            await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, "persons-me.png"));
        }
        finally
        {
            await UiTourRunner.ResizeForTourAsync(window, previousDpi, previousWidth, previousHeight);
        }
        screenshots.Add("persons-me.png");

        await browser.EvalAsync("""
            document.querySelector('#editAliases').click();
            document.querySelector('#aliasInput').value += '\n明轩同学';
            document.querySelector('#aliasSave').click(); true
            """);
        await UntilAsync(async () => (await services.Voice.GetPersonsAsync()).Single(person => person.Id == selfId).AliasText?.Contains("明轩同学", StringComparison.Ordinal) == true
            && await browser.EvalAsync("document.querySelector('#aliasForm').hidden && document.querySelector('#aliasList').textContent.includes('明轩同学')") == "true",
            "edit and persist alias through My Profile");
        Record("me-alias-edit-reloads-persisted-value", true);

        await browser.EvalAsync("document.querySelector('[data-person-action=quiet-settings]').click(); true");
        await UntilAsync(() => CurrentPage == AppPage.Settings, "Me quiet settings entry");
        Record("me-quiet-settings-opens-settings", true);
    }

    private async Task CheckHabitRemovalAsync()
    {
        var remembered = await Companion.GetHabitsAsync();
        Require(remembered.Count >= 2, "the habits view needs separate examples for deletion and suppression");
        var first = remembered[0];
        var second = remembered[1];
        var firstCard = HabitSelector(first.Id);
        await OpenHabitsAsync(firstCard);
        var browser = window.PersonsWebSurface!;
        Record("web-habits-open-collapsed", await browser.EvalAsync($"""
            document.querySelectorAll('#habitsList .habit-card').length === {remembered.Count} &&
            [...document.querySelectorAll('#habitsList [data-habit-evidence]')]
              .every(button => button.getAttribute('aria-expanded') === 'false')
            """) == "true");
        await browser.EvalAsync($"document.querySelector({firstCard}).querySelector('[data-habit-evidence]').click(); true");
        await UntilAsync(async () => await browser.EvalAsync($"""
            !!document.querySelector({firstCard}).querySelector('[data-habit-source]')?.getClientRects().length
            """) == "true", "expanded habit with original quote");
        await browser.EvalAsync("document.querySelector('#myHabits').scrollIntoView({ block: 'start' }); true");
        await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, "habits.png"));
        screenshots.Add("habits.png");
        await browser.EvalAsync($"document.querySelector({firstCard}).querySelector('[data-habit-source]').click(); true");
        await UntilAsync(() => CurrentPage is AppPage.Transcript or AppPage.Minutes, "habit provenance opens the right meeting");
        Record("web-habit-evidence", true);
        window.NavigateBack();
        await OpenHabitsAsync(firstCard);
        await RemoveHabitAsync(first.Id, "delete");
        Record("delete-habit", true);
        await RemoveHabitAsync(second.Id, "suppress");
        Record("never-mention-habit", true);

        async Task OpenHabitsAsync(string selector)
        {
            await window.OpenMeAsync();
            await UntilAsync(async () => CurrentPage == AppPage.Persons && window.PersonsWebSurface is { IsReady: true } web
                && await web.EvalAsync($"!busy && !!document.querySelector({selector})?.getClientRects().length") == "true",
                "habits are visible in Me");
        }

        async Task RemoveHabitAsync(string id, string action)
        {
            var selector = HabitSelector(id);
            await browser.EvalAsync($"document.querySelector({selector}).querySelector('[data-habit-action={action}]').click(); true");
            await UntilAsync(async () => (await Companion.GetHabitsAsync()).All(habit => habit.Id != id)
                && await browser.EvalAsync($"!document.querySelector({selector})") == "true",
                "remove one habit from Me");
        }

        static string HabitSelector(string id) => JsString($"#habitsList .habit-card[data-habit-id=\"{id}\"]");
    }

    private async Task CaptureCardAsync(string name)
    {
        await window.CaptureCompanionCardAsync(Path.Combine(folder, name));
        screenshots.Add(name);
    }

    private async Task CaptureButtonsAsync(Guid meeting)
    {
        await window.OpenMeetingAsync(meeting);
        await UntilAsync(async () => window.MinutesWeb is { IsShown: true } minutes &&
            await minutes.EvalAsync("!!document.querySelector('#minutes-state:not([hidden]) button[data-action=generate]:not([hidden]):not(:disabled)')") == "true",
            "minutes primary action beside the post-meeting card");
        if (window.CompanionCardVisual?.Parent is not FrameworkElement { IsVisible: true } popup)
            throw new InvalidOperationException("The post-meeting card must still be visible.");
        var path = Path.Combine(folder, "buttons.png");
        await UiTourRunner.CapturePageAsync(window, path, popup);
        screenshots.Add("buttons.png");
        window.NavigateBack();
    }

    private void CheckCardStyle(string kind, string primaryAction)
    {
        var buttons = CardButtons().ToArray();
        var footer = buttons.Where(button => button.Tag is "less" or "ignore").ToArray();
        var primary = buttons.Where(button => button.FontWeight == FontWeights.SemiBold).ToArray();
        Record("card-style-" + kind, window.CompanionCardVisual is { } visual
            && !Descendants<ScrollViewer>(visual).Any() && !Descendants<Expander>(visual).Any()
            && buttons.Count(button => Equals(button.Tag, "evidence-list") && ButtonText(button) == "依据 ›") == 1
            && primary.Length == 1 && Equals(primary[0].Tag, primaryAction)
            && footer.Length == 2 && footer.All(button => button.FontSize == 13
                && Equals(button.Foreground, button.TryFindResource("Brush.Text.Tertiary"))));
        var highContrast = AppearanceResources.IsHighContrastActive;
        var normalFill = highContrast ? SystemColors.HighlightColor : Color.FromRgb(26, 111, 224);
        var hoverFill = highContrast ? SystemColors.HighlightColor : Color.FromRgb(21, 92, 186);
        var text = highContrast ? SystemColors.HighlightTextColor : Colors.White;
        Record("card-primary-colors-" + kind, primary is [var button]
            && button.Background is SolidColorBrush fill && fill.Color == (button.IsMouseOver ? hoverFill : normalFill)
            && button.Foreground is SolidColorBrush foreground && foreground.Color == text
            && button.TryFindResource("Brush.Button.Primary.Hover") is SolidColorBrush hover && hover.Color == hoverFill);
    }

    private void CheckPopupAvatar(CompanionCard card, string pose)
    {
        var zone = MeetingTime.GetTimeZone(Companion.TimeZoneId);
        var when = TimeZoneInfo.ConvertTime(card.CreatedAtUtc, zone);
        Record("pip-companion-" + pose, window.CompanionCardVisual is { } visual
            && HasAvatar(Descendants<Image>(visual)
                .SingleOrDefault(img => AutomationProperties.GetAutomationId(img) == "CompanionPipAvatar"), pose, 40)
            && Descendants<TextBlock>(visual).Any(label => label.Text == FormattableString.Invariant($"Pip · {when:HH:mm}")));
    }

    private static bool HasAvatar(Image? image, string pose, int size)
    {
        if (image?.Source is not BitmapSource bitmap || bitmap.PixelWidth != size || bitmap.PixelHeight != size
            || image.Width != size || image.Height != size) return false;
        var expected = new BitmapImage(new Uri($"pack://application:,,,/Resources/Pip/{pose}-{size}.png"));
        var stride = size * 4;
        var actualPixels = new byte[stride * size];
        var expectedPixels = new byte[stride * size];
        new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0).CopyPixels(actualPixels, stride, 0);
        new FormatConvertedBitmap(expected, PixelFormats.Bgra32, null, 0).CopyPixels(expectedPixels, stride, 0);
        return actualPixels.AsSpan().SequenceEqual(expectedPixels);
    }

    private static string? ButtonText(Button button) =>
        button.Content is TextBlock text ? text.Text : button.Content?.ToString();

    private void CheckFloaterGeometry()
    {
        if (window.Content is not FrameworkElement shell || window.CompanionCardVisual is not { } card)
        {
            Record("floating-card-geometry", false);
            return;
        }
        var shellOrigin = shell.PointToScreen(new System.Windows.Point());
        var shellEdge = shell.PointToScreen(new System.Windows.Point(shell.ActualWidth, shell.ActualHeight));
        var cardOrigin = card.PointToScreen(new System.Windows.Point());
        var cardEdge = card.PointToScreen(new System.Windows.Point(card.ActualWidth, card.ActualHeight));
        var rightGap = shellEdge.X - cardEdge.X;
        var bottomGap = shellEdge.Y - cardEdge.Y;
        Record("floating-card-geometry", window.IsEnabled && card.ActualWidth is >= 350 and <= 370
            && cardOrigin.X > shellOrigin.X + (shellEdge.X - shellOrigin.X) / 2
            && cardOrigin.Y > shellOrigin.Y + (shellEdge.Y - shellOrigin.Y) / 2
            && rightGap is >= -10 and <= 120 && bottomGap is >= -10 and <= 155,
            new { cardWidthDip = card.ActualWidth, rightGapPx = rightGap, bottomGapPx = bottomGap, shellEnabled = window.IsEnabled });
    }

    private async Task OpenSettingsAsync()
    {
        window.Navigate(AppPage.Settings);
        await UntilAsync(() => window.Settings.CompanionOptions.IsEnabled, "companion settings loaded");
    }

    private async Task CloseReceiptAsync(string cardId)
    {
        await UntilAsync(() => window.ActiveCompanionCard?.Id != cardId ||
            CardButtons().Any(button => button.IsEnabled && Equals(button.Tag, "close")), "card answer receipt");
        if (window.ActiveCompanionCard?.Id == cardId) await ClickCardAsync("close");
        await UntilAsync(() => window.ActiveCompanionCard?.Id != cardId, "close answer receipt");
    }

    private async Task ClickTaskOperationAsync(string operation, IReadOnlyList<FollowUpTask> tasks, Func<FollowUpTask, bool> predicate)
    {
        await ClickCardAsync(operation);
        foreach (var task in tasks) await WaitForTaskAsync(task.Id, predicate, operation);
    }

    private Task WaitForTaskAsync(string id, Func<FollowUpTask, bool> predicate, string operation) => UntilAsync(async () =>
        (await services.FollowUps.ReadStoredCenterAsync()).Tasks.Any(task => task.Id == id && predicate(task)), operation);

    private Task WaitForSourceAsync(FollowUpEvidence evidence) => UntilAsync(() => CurrentPage == AppPage.Transcript
        && window.Detail.Sentences.SelectedItem is UtteranceRow row
        && row.Model.RecordingId == evidence.MeetingId && row.Model.Id == evidence.UtteranceId, "exact original quote opened");

    private AppPage CurrentPage => (AppPage)window.Pages.SelectedIndex;
    private IEnumerable<Button> CardButtons() => window.CompanionCardVisual is { } visual ? FindVisibleButtons(visual) : [];
    private async Task ClickCardAsync(string tag)
    {
        await UntilAsync(() => CardButtons().Any(button => button.IsEnabled && Equals(button.Tag, tag)),
            $"{tag} card action available");
        Click(CardButtons().First(button => button.IsEnabled && Equals(button.Tag, tag)));
    }
    private static bool IsPersonButton(Button button, Guid personId) => button.Tag is string tag
        && tag.StartsWith("person:", StringComparison.Ordinal) && Guid.TryParse(tag[7..], out var id) && id == personId;
    private static IEnumerable<Button> FindVisibleButtons(DependencyObject visual) =>
        Descendants<Button>(visual).Where(button => button.IsVisible);
    private static IEnumerable<T> Descendants<T>(DependencyObject visual) where T : DependencyObject
    {
        if (visual is T control) yield return control;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(visual, i))) yield return child;
    }

    private static void Click(Button button)
    {
        Require(button.IsEnabled, $"Control is disabled: {button.Name} {button.Tag}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }

    private static bool HasEvidence(FollowUpEvidence evidence) => evidence.SourceAvailable && evidence.MeetingId != Guid.Empty
        && evidence.UtteranceId != Guid.Empty && !string.IsNullOrWhiteSpace(evidence.OriginalText)
        && !string.IsNullOrWhiteSpace(evidence.MeetingTitle) && (evidence.SpokenAt is not null || evidence.StartMs >= 0);
    private static string TodayCardSelector(string id, string list = "#nowList") => $"{list} button[data-card=\"{id}\"]";
    private static string JsString(string value) => JsonSerializer.Serialize(value);
    private void Record(string name, bool pass, object? detail = null) => checks.Add(new(name, pass, detail));

    private static Task UntilAsync(Func<bool> predicate, string description) =>
        UntilAsync(() => Task.FromResult(predicate()), description);
    private static async Task UntilAsync(Func<Task<bool>> predicate, string description)
    {
        var watch = Stopwatch.StartNew();
        var timeout = TimeSpan.FromSeconds(15);
        while (watch.Elapsed < timeout)
        {
            if (await predicate().WaitAsync(timeout)) return;
            await Task.Delay(75);
        }
        throw new TimeoutException($"Timed out waiting for {description}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static CardState CardSnapshot(CompanionCard card) =>
        new(card.Id, card.State, card.ReadAtUtc, card.PresentedAtUtc, card.Deferred, card.QuestionDeclined);
    private static TaskState TaskSnapshot(FollowUpTask task) => new(task.Id, task.State, task.Direction, task.Owner, task.DueUtc);
    private static Task SaveAsync(string path, object payload) => File.WriteAllTextAsync(path,
        JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }));

    internal static async Task<bool> VerifyReloadAsync(MainWindow window, AppServices services, string folder, Clock clock)
    {
        var results = new List<Check>();
        try
        {
            var saved = JsonSerializer.Deserialize<RestartFixture>(await File.ReadAllTextAsync(
                Path.Combine(folder, "companion-restart-fixture.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new InvalidDataException("The first companion actions process did not write restart evidence.");
            clock.Set(saved.At);
            window.Navigate(AppPage.Today);
            await window.EvaluateCompanionAsync();
            var companion = services.Companion;
            var cards = saved.Cards.Select(expected => companion.ReadCard(expected.Id)).ToArray();
            results.Add(new("restart-preserves-card-state-and-timestamps",
                cards.All(card => card is not null) && cards.Select(card => CardSnapshot(card!)).SequenceEqual(saved.Cards),
                new { cards = cards.Length }));
            results.Add(new("restart-does-not-represent-observed-cards", window.ActiveCompanionCard?.Id is not { } id
                || saved.Cards.All(card => card.Id != id)));
            results.Add(new("restart-keeps-app-settings", companion.ReadSettings() == saved.Settings));
            var ids = saved.Tasks.Select(task => task.Id).ToHashSet(StringComparer.Ordinal);
            var tasks = (await services.FollowUps.ReadStoredCenterAsync()).Tasks.Where(task => ids.Contains(task.Id))
                .OrderBy(task => task.Id, StringComparer.Ordinal).Select(TaskSnapshot).ToArray();
            results.Add(new("restart-preserves-follow-up-state-and-owner", tasks.SequenceEqual(saved.Tasks),
                new { tasks = tasks.Length }));
            var person = await companion.GetPersonMemoryAsync(saved.PersonId);
            results.Add(new("restart-keeps-clear-memory", (await companion.GetHabitsAsync()).Count == 0
                && person.Meetings.Count == 0 && person.Topics.Count == 0 && person.FromThem.Count == 0
                && person.FromYou.Count == 0 && person.LastMet is null));
        }
        catch (Exception ex) { results.Add(new("restart-diagnostics", false, ex.ToString())); }
        await SaveAsync(Path.Combine(folder, "ui-actions-companion-restart.json"), new
        {
            version = typeof(App).Assembly.GetName().Version?.ToString(),
            process = Environment.ProcessId,
            results
        });
        return results.All(check => check.Pass);
    }
}
