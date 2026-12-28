using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Assistant;

namespace MeetingAudioAgent.App;

internal sealed partial class CompanionActionsCheck
{
    internal static async Task<bool> RunWeeklyAsync(MainWindow window, AppServices services, string folder, Clock clock,
        CompanionActionsFixture.FixtureMinutesGenerator? generator)
    {
        Directory.CreateDirectory(folder);
        var run = new CompanionActionsCheck(window, services, folder, clock, generator);
        try { await run.CheckWeeklyAsync(); }
        catch (Exception error) { run.Record(run.diagnosticPhase, false, error.ToString()); }
        await SaveAsync(Path.Combine(folder, "ui-actions-weekly.json"), new { results = run.checks, externalModelRequests = 0 });
        return run.checks.Count > 0 && run.checks.All(check => check.Pass);
    }

    private async Task CheckWeeklyAsync()
    {
        Require(!services.IsReviewOnly && !services.SettingsService.HasApiKey && !services.SettingsService.HasTextApiKey
            && !services.Settings.AutoGenerateMinutes && !services.Settings.AutoProcessNewRecordings
            && File.Exists(Path.Combine(services.Paths.DataRoot, "fixture-media", "synthetic-silence.wav")),
            "An isolated synthetic profile is required.");
        window.Activate();
        var friday = day.AddDays(2);
        clock.Set(day.AddHours(16));
        var self = await services.Voice.CreatePersonAsync("李予安");
        var colleague = await services.Voice.CreatePersonAsync("张晓蕾");
        await services.FollowUps.SaveSettingsAsync(new() { SelfPersonId = self.Id });
        Companion.SaveSettings(new() { AfterMeeting = new(false, 1), Question = new(false, 1) });
        var meeting = CompanionActionsFixture.AddMeeting(services, self, colleague, 1, day.AddHours(14));
        CompanionActionsFixture.AddMeeting(services, self, colleague, 2, day.AddDays(-7).AddHours(14));
        await GenerateLocallyAsync([meeting]);
        var tasks = (await services.FollowUps.GetCenterAsync()).Tasks.Where(task =>
            task.Evidence.Any(source => source.MeetingId == meeting) && task.Direction == FollowUpDirection.Promised).OrderByDescending(task => task.Evidence[0].StartMs).Take(3).ToArray();
        Require(tasks.Length == 3, "Three clearly attributed commitments are required.");
        foreach (var task in tasks)
            await services.FollowUps.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, day.AddDays(1).AddHours(17));
        await services.FollowUps.SetDueAsync(tasks[0].Id, friday.AddHours(12));
        await services.FollowUps.SetDueAsync(tasks[0].Id, friday.AddHours(17));
        await services.FollowUps.SetTaskStateAsync(tasks[1].Id, FollowUpTaskState.Completed);

        diagnosticPhase = "commitment-timeline";
        window.Navigate(AppPage.Assistant);
        await UntilAsync(async () => window.FollowUpsWeb is { IsShown: true } web &&
            await web.EvalAsync($"!!document.querySelector('[data-id={JsString(tasks[0].Id)}] [data-timeline]')") == "true",
            "accepted commitment appeared");
        var timelineButton = $"document.querySelector('[data-id={JsString(tasks[0].Id)}] [data-timeline]')";
        var page = window.FollowUpsWeb!;
        await UiTourRunner.ResizeForTourAsync(window, 96, 1366, 768);
        var point = JsonSerializer.Deserialize<double[]>(await page.EvalAsync($$"""
            (() => { const b = {{timelineButton}}; b.scrollIntoView({ block: 'nearest' });
              const r = b.getBoundingClientRect(); return [r.x + r.width / 2, r.y + r.height / 2]; })()
            """))!;
        await page.MovePointerAsync(point[0], point[1]);
        await UntilAsync(async () => await page.EvalAsync($$"""
            (() => { const b = {{timelineButton}}; return b.closest('.fu').matches(':hover') && b.textContent === '' &&
              b.getAttribute('aria-label') === '承诺时间线' && getComputedStyle(b.parentElement).opacity === '1'; })()
            """) == "true", "commitment timeline icon reveals on hover");
        await CapturePageAsync("followups.png");
        Record("timeline-icon-hover-reveal", true);
        await page.EvalAsync(timelineButton + ".click()");
        await UntilAsync(async () => await page.EvalAsync("""
            document.querySelectorAll('[data-timeline-kind=Rescheduled]').length === 2 &&
            !!document.querySelector('.timeline-quote')
            """) == "true", "commitment source quote and both reschedules");
        await CapturePageAsync("timeline.png");
        Record("timeline-original-and-reschedules", true);
        var origin = tasks[0].Evidence[0];
        var originButton = await page.EvalAsync("$('[data-timeline-kind=Origin] [data-timeline-source]').textContent");
        var player = window.Detail.ReviewPlaybackForChecks;
        var classic = window.Detail.PreviewForChecks;
        var muted = Presentation.AudioPreviewPlayer.MutedForDiagnostics;
        long? playedAt = null;
        void Sample(Presentation.AudioPreviewPlayer.PlaybackSample sample) { if (sample.Stage == "start") playedAt = sample.PositionMs; }
        player.PlaybackSampled += Sample;
        classic.PlaybackSampled += Sample;
        Presentation.AudioPreviewPlayer.MutedForDiagnostics = true;
        try
        {
            await UiTourRunner.ResizeForTourAsync(window, 96, 1366, 768);
            await page.EvalAsync("$('[data-timeline-kind=Origin] [data-timeline-source]').click()");
            await UntilAsync(() => CurrentPage == AppPage.Transcript && window.Detail.Sentences.SelectedItem is ViewModels.UtteranceRow row
                && row.Model.Id == origin.UtteranceId && row.Model.StartMs == origin.StartMs && playedAt.HasValue, "original timeline utterance and playback offset");
            Record("timeline-link-uses-recording-offset", origin.StartMs is >= 1000 and { } ms && originButton.Contains(TimeSpan.FromMilliseconds(ms).ToString(@"mm\:ss"), StringComparison.Ordinal));
            Record("timeline-audio-seeks-to-quote", Math.Abs(playedAt!.Value - origin.StartMs!.Value) <= 80,
                new { origin.StartMs, PlayerMs = playedAt });
            if (window.Detail.ReviewForChecks is { } transcriptReader && window.Detail.TranscriptWeb.IsVisible)
            {
                await UntilAsync(async () => await transcriptReader.EvalAsync($$"""
                    (() => {
                        const el = row(lines.findIndex(l => l.uid === '{{origin.UtteranceId:D}}'));
                        if (!el) return false;
                        const box = el.getBoundingClientRect(), view = list.getBoundingClientRect();
                        return box.height > 0 && box.top >= view.top - 1 && box.bottom <= view.bottom + 1;
                    })()
                    """) == "true", "jumped quote is visible in the transcript reader");
            }
            else
            {
                var list = window.Detail.Sentences;
                await UntilAsync(() => list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem) is FrameworkElement row
                    && row.TranslatePoint(new System.Windows.Point(0, 0), list).Y is >= 0 and var y && y + row.ActualHeight <= list.ActualHeight + 1,
                    "jumped quote is visible in the transcript");
            }
            await CapturePageAsync("timeline-jump.png");
        }
        finally
        {
            player.Stop(); player.PlaybackSampled -= Sample;
            classic.Stop(); classic.PlaybackSampled -= Sample;
            Presentation.AudioPreviewPlayer.MutedForDiagnostics = muted;
        }

        diagnosticPhase = "weekly-review";
        window.Navigate(AppPage.Today);
        clock.Set(friday.AddHours(17).AddMinutes(30));
        await Companion.RefreshAsync();
        var review = Companion.ReadPending().First(card => card.Kind == CompanionKind.WeeklyReview);
        await OpenCardAsync(review.Id);
        await ClickCardAsync("weekly-review");
        await UntilAsync(async () => window.TodayWeb is { IsShown: true } today &&
            await today.EvalAsync("""!document.querySelector('#weeklyReview').hidden && document.querySelectorAll('.week-counts b').length === 3""") == "true",
            "weekly review from the Pip card");
        var today = window.TodayWeb!;
        await CapturePageAsync("weekly-review.png");
        await today.EvalAsync("document.querySelector('#previousWeek').click()");
        await UntilAsync(async () => await today.EvalAsync("""document.querySelector('#weekHeading').textContent === '每周回看' && !document.querySelector('#nextWeek').disabled""") == "true",
            "previous week is rendered");
        await today.EvalAsync("document.querySelector('#nextWeek').click()");
        await UntilAsync(async () => await today.EvalAsync("""document.querySelector('#weekHeading').textContent === '本周回看' && document.querySelector('#nextWeek').disabled""") == "true",
            "current week is rendered again");
        await today.EvalAsync("document.querySelector('#closeWeek').click()");
        Record("weekly-card-and-history", true);

        diagnosticPhase = "weekly-wrap-up";
        clock.Set(friday.AddHours(18));
        await Companion.RefreshAsync();
        var wrap = Companion.ReadPending().First(card => card.Kind == CompanionKind.WrapUp);
        await OpenCardAsync(wrap.Id);
        Require(window.ActiveCompanionCard?.WrapUp?.WeeklyPraise == "这周你答应的 3 件完成了 1 件", "Weekly praise is missing.");
        await CaptureCardAsync("wrapup-week.png");
        Record("weekly-wrap-up-praise", true);

        diagnosticPhase = "command-palette";
        window.OpenCommandPalette();
        var palette = window.ActiveCommandPalette!;
        await window.ViewModel.RefreshAsync();
        palette.Query.Text = "仅本地检索的样例空结果";
        Require(palette.Entries.Any(item => item.Key == "quote-index" && !item.IsActionable),
            "Expected a noninteractive progress row.");
        palette.HandleKey(Key.Enter);
        await UntilAsync(() => palette.Entries.All(entry => entry.Key != "quote-index"), "wait for literal search");
        Record("palette-enter-while-searching-keeps-query", window.ActiveCommandPalette == palette
            && palette.IsVisible && palette.Query.Text == "仅本地检索的样例空结果" && palette.Results.SelectedIndex == -1);
        palette.Query.Text = colleague.Name;
        palette.Results.SelectedItem = palette.Entries.Single(item => item.Group == "人物" && item.Key == colleague.Id.ToString("N"));
        palette.HandleKey(Key.Enter);
        await UntilAsync(async () => window.PersonsWebHost.IsVisible && window.PersonsWebSurface is { IsReady: true } people &&
            await people.EvalAsync($"selected === {JsString(colleague.Id.ToString())}") == "true", "selected person profile");
        Record("palette-person-opens-profile", true);

        window.OpenCommandPalette();
        palette = window.ActiveCommandPalette!;
        palette.Query.Text = tasks[0].DisplayTitle;
        await UntilAsync(() => palette.Entries.Any(item => item.Group == "跟进" && item.Key == tasks[0].Id), "matching stored follow-up");
        palette.Results.SelectedItem = palette.Entries.Single(item => item.Group == "跟进" && item.Key == tasks[0].Id);
        palette.HandleKey(Key.Enter);
        await UntilAsync(async () => window.FollowUpsWeb is { IsShown: true } web &&
            await web.EvalAsync($"!!document.querySelector('.companion-focus[data-id={JsString(tasks[0].Id)}]')") == "true", "selected follow-up row");
        Record("palette-follow-up-highlights-task", true);

        window.OpenCommandPalette();
        palette = window.ActiveCommandPalette!;
        palette.Query.Text = "近30天我的待办";
        Record("palette-local-queries-without-punctuation", palette.Entries[0].Key == "ask-meeting"
            && CommandPaletteWindow.IsMeetingQuestion("6102 PAB 结论变化")
            && !CommandPaletteWindow.IsMeetingQuestion("温度变化"));
        var question = $"谁负责{tasks[0].DisplayTitle}？";
        palette.Query.Text = question;
        Require(palette.Entries.FirstOrDefault()?.Key == "ask-meeting", "Question did not come first.");
        palette.HandleKey(Key.Enter);
        await UntilAsync(() => Descendants<System.Windows.Controls.Button>(palette.QuestionContent)
            .Any(button => Descendants<System.Windows.Controls.TextBlock>(button).Any(block => block.Text == "去设置")), "no service link");
        palette.Close();
        Record("question-first-and-unconfigured", true);

        var calls = 0;
        var cancelled = false;
        var source = tasks[0].Evidence[0];
        var mock = new CommandPaletteWindow(window,
            query => [new CommandPaletteItem("操作", "问会议", "", () => Task.CompletedTask) { Question = query }],
            item => item.Execute(),
            async (_, token) =>
            {
                if (++calls == 1)
                {
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                    finally { cancelled = token.IsCancellationRequested; }
                }
                return new FollowUpAnswer("会议记录里找到以下依据", [new FollowUpInsight($"{source.Speaker}负责{tasks[0].DisplayTitle}。", [source])]);
            }, window.OpenCompanionEvidenceAsync, () => { });
        try
        {
            mock.Show();
            mock.Query.Text = question;
            Require(calls == 0, "Typing should not send a request.");
            mock.HandleKey(Key.Enter);
            Require(calls == 1 && mock.QuestionPanel.IsVisible && Descendants<System.Windows.Controls.Image>(mock.QuestionContent)
                .Any(image => System.Windows.Automation.AutomationProperties.GetAutomationId(image) == "QuestionListenPip"), "Listening state did not start.");
            mock.HandleKey(Key.Escape);
            await UntilAsync(() => cancelled, "Esc cancels the service token");
            mock.HandleKey(Key.Enter);
            await UntilAsync(() => Descendants<System.Windows.Controls.TextBlock>(mock.QuestionContent)
                .Any(block => block.Text.Contains(source.OriginalText)), "answer includes the actual source quote");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            UiTourRunner.Capture(mock, Path.Combine(folder, "palette-ask.png"));
            var label = source.MeetingTitle + " · " + ViewModels.MainViewModel.FormatTime(source.StartMs);
            var link = Descendants<System.Windows.Controls.Button>(mock.QuestionContent).Single(button =>
                button.Content is System.Windows.Controls.TextBlock block && block.Text == label);
            link.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await UntilAsync(() => CurrentPage == AppPage.Transcript && window.Detail.Sentences.SelectedItem is ViewModels.UtteranceRow row
                && row.Model.Id == source.UtteranceId && row.Model.StartMs == source.StartMs, "answer source jumps to original utterance");
            Record("palette-answer-source-opens-timed-utterance", true);
        }
        finally { if (mock.IsVisible) mock.Close(); }
        Record("question-only-on-enter-esc-and-source", calls == 2);
    }

    private async Task CapturePageAsync(string name)
    {
        await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, name));
        screenshots.Add(name);
    }
}
