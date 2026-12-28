using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Ellipse = System.Windows.Shapes.Ellipse;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Storage;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App;

internal sealed partial class CompanionActionsCheck
{
    internal static async Task<bool> RunTodayAsync(MainWindow window, AppServices services, string folder, Clock clock,
        CompanionActionsFixture.FixtureMinutesGenerator? generator)
    {
        Directory.CreateDirectory(folder);
        var run = new CompanionActionsCheck(window, services, folder, clock, generator);
        try { await run.CheckTodayAsync(); }
        catch (Exception error) { run.Record("today-runner", false, error.ToString()); }
        await SaveAsync(Path.Combine(folder, "ui-actions-today.json"), new { results = run.checks, externalModelRequests = 0 });
        return run.checks.Count > 0 && run.checks.All(check => check.Pass);
    }

    internal static async Task PrepareCaptureFollowUpAsync(MainWindow window, AppServices services,
        string folder, Clock clock, CompanionActionsFixture.FixtureMinutesGenerator? generator)
    {
        Require(!services.SettingsService.HasTextApiKey && !services.Settings.AutoGenerateMinutes, "Offline fixture required.");
        var now = DateTimeOffset.UtcNow;
        clock.Set(now);
        var run = new CompanionActionsCheck(window, services, folder, clock, generator);
        var self = await services.Voice.CreatePersonAsync("录音界面验收本人");
        var colleague = await services.Voice.CreatePersonAsync("录音界面验收同事");
        await services.FollowUps.SaveSettingsAsync(new() { SelfPersonId = self.Id, DesktopNotificationsEnabled = false });
        var meeting = CompanionActionsFixture.AddMeeting(services, self, colleague, 2, now.AddMinutes(-10));
        await run.GenerateLocallyAsync([meeting]);
        var task = (await services.FollowUps.GetCenterAsync()).Tasks.First(t => t.Direction == FollowUpDirection.Promised);
        await services.FollowUps.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, now.AddMinutes(45));
        window.TodayWeb?.FollowUpsChanged();
    }

    private async Task CheckTodayAsync()
    {
        Require(!services.SettingsService.HasTextApiKey && !services.Settings.AutoGenerateMinutes, "Offline fixture required.");
        var now = DateTimeOffset.UtcNow;
        clock.Set(now);
        var root = Path.Combine(services.Paths.DataRoot, "today-capture");
        await using var capture = new Capture.RecordingCaptureController(() => new() { ArchiveRoot = root, AutoRecordMeetings = false }, _ => { },
            (_, _) => Task.CompletedTask, root, false, CaptureUiActionsCheck.SyntheticPlatform(root));
        window.CaptureForCheck = capture;
        await window.InitializeCaptureAsync();
        var self = await services.Voice.CreatePersonAsync("今日验收本人");
        var colleague = await services.Voice.CreatePersonAsync("今日验收同事");
        await services.FollowUps.SaveSettingsAsync(new() { SelfPersonId = self.Id, DesktopNotificationsEnabled = false });
        foreach (var suggestion in (await services.FollowUps.GetCenterAsync()).Tasks.Where(t => t.State == FollowUpTaskState.Suggested))
            await services.FollowUps.SetTaskStateAsync(suggestion.Id, FollowUpTaskState.Dismissed);
        window.Navigate(AppPage.Today);
        await UntilAsync(() => window.TodayWeb is { IsShown: true }, "today ready");
        var web = window.TodayWeb!;
        web.FollowUpsChanged();
        async Task Wait(string expression) => await UntilAsync(async () => await web.EvalAsync(expression) == "true", expression);
        await Wait("state?.day.isToday && state.follow.hasSelf && !state.follow.items.length && !state.follow.hint && !state.meetings.length && $('#followCard').hidden && $('#timeline .empty-pip')?.complete && $('#pipActivity').hidden");
        Record("today-no-agenda", await web.EvalAsync("!$('#agendaCard') && !('agenda' in state)") == "true");
        await UiTourRunner.ResizeForTourAsync(window, 96, 1366, 768);
        await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, "today-empty.png"));
        var previous = CompanionActionsFixture.AddMeeting(services, self, colleague, 1, now.AddDays(-1));
        var meeting = CompanionActionsFixture.AddMeeting(services, self, colleague, 2, now.AddMinutes(-10));
        var earlier = CompanionActionsFixture.AddMeeting(services, self, colleague, 3, now.AddMinutes(-45));
        await GenerateLocallyAsync([previous, meeting, earlier]);
        web.FollowUpsChanged();
        await Wait($"state.personal?.meetingId === '{meeting}' && state.personal.share > 0 && $('#metricLabel').textContent === '估算发言占比'");
        var fromMeeting = (await services.FollowUps.GetCenterAsync()).Tasks.Where(t => t.Evidence.Any(e => e.MeetingId == meeting)).ToArray();
        var tasks = fromMeeting.Where(t => t.Direction == FollowUpDirection.Promised).ToArray();
        await services.FollowUps.AcceptTaskAsync(fromMeeting.First(t => t.Direction == FollowUpDirection.Waiting).Id, FollowUpDirection.Waiting, now.AddDays(1));
        await services.FollowUps.AcceptTaskAsync(tasks[0].Id, FollowUpDirection.Promised, now.AddHours(1));
        await services.FollowUps.AcceptTaskAsync(tasks[1].Id, FollowUpDirection.Promised, now);
        await services.FollowUps.SetTaskStateAsync(tasks[1].Id, FollowUpTaskState.Completed);
        var center = await services.FollowUps.GetCenterAsync();
        var pending = center.Tasks.First(t => t.State == FollowUpTaskState.Suggested && t.ProposedDeadline?.DueUtc <= now);
        foreach (var task in center.Tasks.Where(t => t.State == FollowUpTaskState.Suggested && t.Id != pending.Id))
            await services.FollowUps.SetTaskStateAsync(task.Id, FollowUpTaskState.Dismissed);
        foreach (var card in Companion.ReadPending()) Companion.Ignore(card.Id);
        await window.EvaluateCompanionAsync();
        window.Navigate(AppPage.Today);
        await UntilAsync(() => window.TodayWeb is { IsShown: true }, "today ready");
        web.FollowUpsChanged();
        async Task Check(string name, string expression) => Record(name, await web.EvalAsync(expression) == "true");
        await UntilAsync(async () => await web.EvalAsync("state?.day.missingService && state.follow.items.some(t => t.kind === 'suggested') && state.follow.items.some(t => t.kind === 'open') && state.personal?.completed === 1") == "true", "real fixture with pending and open follow-ups");
        await Check("today-borderless-follow", "!$('#page .card') && !$('#followCard').hidden && $('#followCard.section h2').textContent === '需要我跟进' && !!$('.check[data-op=accept]') && !!$('.task .pill:not(.warn)')");
        await Check("today-empty-follow-with-meetings", """
            (() => {
              renderFollow({ ...state.follow, items: [], hint: '有未排期建议' }, state.readOnly);
              const hidden = state.meetings.length > 0 && $('#followCard').hidden && !$('#followCard').getClientRects().length;
              renderFollow(state.follow, state.readOnly);
              return hidden && !$('#followCard').hidden && !!$('#followList .task');
            })()
            """);
        await Check("today-single-service-notice", "document.querySelectorAll('#page').length === 1 && document.querySelector('#serviceNotice').innerText.includes('去设置') && !document.querySelector('#timeline').innerText.includes('配置文字') && document.querySelector('#highlights').hidden && document.querySelector('#pipeline').hidden");
        await Check("today-notice-before-summary", "!!$('#page .head + #serviceNotice:not([hidden]) + #legacyNotice + #moreNotices + #pipActivity + #live') && $('#retryDay').hidden && $$('#page .service-notice').length === 1");
        await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, "today-unconfigured.png"));
        await web.EvalAsync("document.querySelector('#serviceNotice button').click()");
        await UntilAsync(() => window.Pages.SelectedIndex == (int)AppPage.Settings, "service settings link");
        Record("today-service-settings-link", window.NavSettings.IsChecked == true);
        var url = services.Settings.TextApiBaseUrl;
        var model = services.Settings.TextApiModel;
        try
        {
            services.Settings.TextApiBaseUrl = "https://today-fixture.invalid/v1";
            services.Settings.TextApiModel = "offline-fixture";
            services.SettingsService.SaveTextApiKey("local-fixture-never-sent", services.Settings.TextApiBaseUrl);
            window.Navigate(AppPage.Today);
            web.RequestRefresh(immediate: true);
            await UntilAsync(async () => await web.EvalAsync("state?.day.missingService === false && state.meetings.some(m => m.id === '" + meeting + "')") == "true", "configured local state");
            await Wait("state?.day.requiresReview && !$('#retryDay').hidden && $('#retryDay').textContent === '核对后重新整理'");
            Record("today-changed-service-needs-review", generator?.DayCalls == 0);
            // Return to the same offline service that created the pending digest.
            services.Settings.TextApiBaseUrl = "https://companion-fixture.invalid/v1";
            services.Settings.TextApiModel = "local-fixture";
            services.SettingsService.SaveTextApiKey("local-companion-fixture-never-sent", services.Settings.TextApiBaseUrl);
            web.RequestRefresh(immediate: true);
            var zone = MeetingTime.GetTimeZone(services.Settings.MeetingsTimeZoneId);
            await CheckRetryDayAsync(web, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime), now);
            await Check("today-personal-facts", "$('#pipActivityFacts').textContent === '这周答应的 2 件做完了 1 件' && $('#digits').dataset.value === '50' && $('#pipActivity img').naturalWidth > 0");
            await Check("today-summary-and-no-manual-refresh", "!$('#hlTitle') && $('#retryDay').hidden && !$('#updateDay') && $('#metricLabel').textContent === '已完成 1 / 2 件'");
            await Check("today-task-keyboard-reveal", "(() => { const b = $('.acts button'); b.focus(); return b.closest('.task').matches(':focus-within') && getComputedStyle(b.parentNode).pointerEvents === 'auto'; })()");
            await web.EvalAsync("document.activeElement.blur()");
            await Check("today-short-meeting-one-time", "document.querySelector('[data-meeting=\"" + meeting + "\"].tl-item .t2') === null");
            await UiTourRunner.ResizeForTourAsync(window, 96, 1050, 700); // Force a native repaint before the first large capture.
            foreach (var (width, height, dpi) in new[] { (1366, 768, 96), (1536, 864, 120), (900, 620, 96) })
            {
                await UiTourRunner.ResizeForTourAsync(window, dpi, width, height);
                if (window.ShowActivated) window.Activate();
                await Task.Delay(250); // Let the native shell and page transition finish before capturing.
                var layout = JsonSerializer.Deserialize<JsonElement>(await web.EvalAsync("""
                    (() => {
                      const page = $('#page'), decoration = $('.aurora', page);
                      const previous = decoration.style.display;
                      decoration.style.display = 'none';
                      const contentWidth = page.scrollWidth;
                      decoration.style.display = previous;
                      return { contentWidth, clientWidth: page.clientWidth, overflowX: getComputedStyle(page).overflowX,
                               timelineShadow: getComputedStyle($('[aria-labelledby=timelineTitle]')).boxShadow,
                               liveParent: $('#live').parentElement.id };
                    })()
                    """));
                Record("today-layout-" + width, layout.GetProperty("contentWidth").GetInt32() <= layout.GetProperty("clientWidth").GetInt32()
                    && layout.GetProperty("overflowX").GetString() == "hidden"
                    && layout.GetProperty("timelineShadow").GetString() == "none" && layout.GetProperty("liveParent").GetString() == "page", layout);
                await Check("today-ready-link-" + width, "$('.ready .live-link')?.textContent === '阅读纪要' && $('#liveSub').textContent === '纪要已就绪' && $('#live').getBoundingClientRect().right - $('.live-link').getBoundingClientRect().right < 10");
                await Check("today-date-and-measure-" + width, "$('#todayBtn').textContent === '今天' && $('#dayDate').offsetWidth > 90 && $('#page .head').offsetWidth <= 1201 && $$('.route-node.recent').length === 1");
                await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, $"today-{width * dpi / 96}.png"));
            }
            await UiTourRunner.ResizeForTourAsync(window, 96, 1366, 768);
            await CheckReadyMinutesAsync(web, now);
            var browser = window.TodayWebHost.Children.OfType<Microsoft.Web.WebView2.Wpf.WebView2>().Single().CoreWebView2;
            using (Presentation.AppearanceResources.OverrideDarkForTesting(true))
            {
                await browser.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", """{"features":[{"name":"prefers-color-scheme","value":"dark"},{"name":"prefers-reduced-motion","value":"reduce"}]}""");
                await Wait("getComputedStyle(document.body).backgroundColor === 'rgb(24, 28, 35)' && getComputedStyle($('.meter i')).animationName === 'none'");
                await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, "today-dark.png"));
            }
            await browser.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", "{}");
            await web.EvalAsync("$('.check[data-op=complete]').click()");
            await Wait("state.personal?.completed === 2 && !$('#followList .completing')");
            await UntilAsync(() => window.StatusUndo.IsVisible, "完成跟进可撤销");
            Click(window.StatusUndo);
            await Wait("state.personal?.completed === 1 && !!$('.check[data-op=complete]')");
            await web.EvalAsync("renderHighlights([], state.day); renderLive({...state.live, mode:'working', stage:2});");
            await Check("today-empty-and-processing", "$('#highlights').hidden && !$('#pipeline').hidden");
            await web.EvalAsync("renderPipActivity(null)");
            await Check("today-unknown-facts", "$('#pipActivity').hidden && !$('.metric').getClientRects().length");
            await web.EvalAsync("render(state)");
            await web.EvalAsync("call('day', {offset:30})");
            await Wait("!state.day.isToday && $('#followCard').hidden && $('#highlights').hidden && !!$('#timeline .empty-pip')");
            await Wait("$('#timeline .empty-pip').naturalWidth > 0");
            Record("today-real-empty-day", true);
            await Check("today-no-retry-without-today-minutes", "document.querySelector('#retryDay').hidden");
            await web.EvalAsync("call('day', {offset:0})");
            await CheckOverviewCalendarAsync(web, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime), previous);
            await UiTourRunner.ResizeForTourAsync(window, 96, 1320, 880);
            foreach (var origin in new[] { AppPage.Today, AppPage.Assistant, AppPage.Persons, AppPage.Recordings })
            {
                window.Navigate(origin);
                await window.OpenMeetingAsync(meeting);
                await UntilAsync(() => window.MinutesWeb is { IsShown: true }, "minutes reader");
                Record("meeting-nav-from-" + origin, window.NavRecordings.IsChecked == true && window.NavToday.IsChecked == false && window.NavAssistant.IsChecked == false);
            }
            await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, "meeting-detail-nav.png"));
            var generic = CompanionActionsFixture.AddMeeting(services, self, colleague, 4, now, captureTitle: "DingTalk 会议");
            await CheckBatchUpdateAsync(web, meeting, earlier, generic, now);
        }
        finally
        {
            services.SettingsService.DeleteTextApiKey();
            services.Settings.TextApiBaseUrl = url;
            services.Settings.TextApiModel = model;
        }
    }

    private async Task CheckOverviewCalendarAsync(TodayWebPage web, DateOnly today, Guid previousMeeting)
    {
        var previous = today.AddDays(-1);
        var blank = today.AddDays(1);
        var calendar = window.OverviewCalendar;
        const string previousMonth = "OverviewCalendarPreviousMonth";
        const string nextMonth = "OverviewCalendarNextMonth";

        Button? DayButton(DateOnly date) => FindVisibleButtons(calendar).SingleOrDefault(button => Equals(button.Tag, date));
        Button MonthButton(string id) => FindVisibleButtons(calendar).Single(button => AutomationProperties.GetAutomationId(button) == id);
        string DayIs(DateOnly date) => $"state?.day.key === {JsString(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}";
        Task WaitForWeb(string expression) => UntilAsync(async () => await web.EvalAsync(expression) == "true", expression);
        static bool IsMarked(Button button) => button.Content is Grid content
            && content.Children.OfType<Ellipse>().Any(dot => dot.IsVisible);
        static bool IsSelected(Button button) => AutomationProperties.GetItemStatus(button).Contains("已选中", StringComparison.Ordinal);

        await WaitForWeb(DayIs(today));
        await UntilAsync(() => DayButton(today) is { } button && IsMarked(button), "今天在月历中显示录音打点");
        Record("calendar-marks-today", true);

        await web.EvalAsync("$('#openWeek').click()");
        await WaitForWeb("!$('#weeklyReview').hidden && $('#page').hidden");
        if (previous.Month != today.Month) Click(MonthButton(previousMonth));
        await UntilAsync(() => DayButton(previous) is { } button && IsMarked(button), "历史录音在月历中显示打点");
        Click(DayButton(previous)!);
        await WaitForWeb($"{DayIs(previous)} && !$('#page').hidden && $('#weeklyReview').hidden && state.meetings.some(m => m.id === '{previousMeeting}')");
        Require(IsSelected(DayButton(previous)!), "月历应选中打开的历史日期。");
        Record("calendar-marked-day-opens-from-weekly-review", true);
        await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, "today-calendar-history.png"));

        await web.EvalAsync("$('#nextDay').click()");
        await WaitForWeb(DayIs(today));
        await UntilAsync(() => DayButton(today) is { } button && IsSelected(button), "右侧日期切换后月历选中今天");

        window.Navigate(AppPage.Assistant);
        if (blank.Month != today.Month) Click(MonthButton(nextMonth));
        await UntilAsync(() => DayButton(blank) is not null, "日历中的空白日期可选");
        Require(!IsMarked(DayButton(blank)!), "没有录音的日期不应打点。");
        Click(DayButton(blank)!);
        await UntilAsync(() => CurrentPage == AppPage.Today && window.NavToday.IsChecked == true, "从其他页面点选日期返回概览");
        await WaitForWeb($"{DayIs(blank)} && $('#timeline .empty b')?.textContent === '这一天没有会议'");
        Record("calendar-unmarked-day-opens-empty-overview-from-another-page", true);

        Click(MonthButton(previousMonth));
        var monthBeforeBlank = new DateOnly(blank.Year, blank.Month, 1).AddMonths(-1);
        var endOfPreviousMonth = new DateOnly(monthBeforeBlank.Year, monthBeforeBlank.Month,
            DateTime.DaysInMonth(monthBeforeBlank.Year, monthBeforeBlank.Month));
        await UntilAsync(() => DayButton(endOfPreviousMonth) is not null, "月历切到上一月");
        Record("calendar-month-browsing-keeps-overview-date", await web.EvalAsync(DayIs(blank)) == "true");
        Click(DayButton(endOfPreviousMonth)!);
        await WaitForWeb(DayIs(endOfPreviousMonth));

        await web.EvalAsync("$('#nextDay').click()");
        var firstOfNextMonth = endOfPreviousMonth.AddDays(1);
        await WaitForWeb(DayIs(firstOfNextMonth));
        await UntilAsync(() => DayButton(firstOfNextMonth) is { } button && IsSelected(button) && DayButton(endOfPreviousMonth) is null,
            "右侧后一天跨月时月历同步换月");
        Record("calendar-syncs-with-overview-stepper-across-months", true);

        await web.EvalAsync("$('#todayBtn').click()");
        await WaitForWeb($"{DayIs(today)} && state.day.isToday");
        await UntilAsync(() => DayButton(today) is { } button && IsMarked(button) && IsSelected(button), "回到今天使右侧与月历同步");
        Record("calendar-syncs-with-return-today", true);

        if (previous.Month != today.Month) Click(MonthButton(previousMonth));
        Click(DayButton(previous)!);
        await WaitForWeb(DayIs(previous));
        await web.EvalAsync("$('#legacyDialog').showModal()");
        window.NavToday.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, window.NavToday));
        await WaitForWeb($"{DayIs(today)} && state.day.isToday && !$('#legacyDialog').open");
        Record("calendar-sidebar-today-returns-from-history", DayButton(today) is { } current && IsSelected(current));
    }

    private async Task CheckRetryDayAsync(TodayWebPage web, DateOnly today, DateTimeOffset now)
    {
        var fixture = generator ?? throw new InvalidOperationException("需要离线生成器。");
        Task Wait(string condition) => UntilAsync(async () => await web.EvalAsync(condition) == "true", condition);
        await Wait("$('#retryDay').hidden && $('#dayFeedback').textContent.includes('将在后台更新')");
        Record("today-pending-update-has-no-manual-button", true);

        var initialCalls = fixture.DayCalls;
        fixture.DayHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await services.Meetings.RetryDayAsync(today);
            await Wait("$('#dayFeedback').textContent.includes('正在整理') && $('#retryDay').hidden");
            fixture.DayHold.TrySetException(new InvalidOperationException("离线测试整理失败"));
            await Wait("!$('#retryDay').hidden && $('#dayFeedback').textContent.includes('离线测试整理失败')");
        }
        finally { fixture.DayHold.TrySetResult(); fixture.DayHold = null; }

        fixture.DayHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await web.EvalAsync("$('#retryDay').click()");
            await UntilAsync(() => fixture.DayCalls == initialCalls + 2, "今日页重试按钮发起一次新整理");
            await Wait("$('#dayFeedback').textContent.includes('正在整理') && $('#retryDay').hidden");
        }
        finally { fixture.DayHold.TrySetResult(); fixture.DayHold = null; }
        await Wait("$('#dayFeedback').textContent === '当日重点已更新。' && $('#retryDay').hidden");
        clock.Set(now.AddSeconds(5));
        web.RequestRefresh(immediate: true);
        await Wait("state.day.status === 'Completed' && $('#dayFeedback').textContent === '' && $('#retryDay').hidden");
        Record("today-digest-failure-retry-and-temporary-completion", fixture.DayCalls == initialCalls + 2);
    }

    private async Task CheckReadyMinutesAsync(TodayWebPage web, DateTimeOffset now)
    {
        Task Wait(string condition) => UntilAsync(async () => await web.EvalAsync(condition) == "true", condition);
        await Wait("state.live.mode === 'ready' && !!$('.ready .live-link')");
        clock.Set(now.AddMinutes(2));
        web.RequestRefresh(immediate: true);
        await Wait("state.live.mode !== 'ready' && $('#live').hidden");
        Record("today-ready-expires-from-version-completion", true);

        clock.Set(now.AddSeconds(5));
        web.RequestRefresh(immediate: true);
        await Wait("state.live.mode === 'ready' && !!$('.ready .live-link')");
        var version = JsonSerializer.Deserialize<Guid>(await web.EvalAsync("state.live.actions[0].args.version"));
        await web.EvalAsync("$('.ready .live-link').click()");
        await UntilAsync(() => window.MinutesWeb is { IsShown: true }, "阅读就绪纪要");
        window.Navigate(AppPage.Today);
        web.RequestRefresh(immediate: true);
        await Wait("state.live.mode !== 'ready' && $('#live').hidden && $$('#timeline [data-meeting]').length >= 2");
        var dismissed = Path.Combine(services.Paths.DataRoot, "today-read-minutes.json");
        Record("today-ready-read-dismissal-is-persisted", File.Exists(dismissed)
            && JsonSerializer.Deserialize<Guid[]>(File.ReadAllText(dismissed))?.Contains(version) == true);
    }

    private async Task CheckBatchUpdateAsync(TodayWebPage web, Guid first, Guid second, Guid untitled, DateTimeOffset now)
    {
        var fixture = generator ?? throw new InvalidOperationException("需要离线生成器。");
        var zone = MeetingTime.GetTimeZone(services.Settings.MeetingsTimeZoneId);
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var today = DateOnly.FromDateTime(local.DateTime);
        services.Meetings.NotifySettingsChanged();
        await UntilAsync(async () => (await services.Meetings.GetDayAsync(today)).Meetings.Any(m => m.Id == untitled), "通用标题录音已登记");
        await services.Meetings.RetryDayAsync(today);
        await UntilAsync(async () => await services.Meetings.GetDayAsync(today) is { Status: MinutesJobState.Completed, NeedsUpdate: false }, "当天重点已稳定");
        using (var db = SqliteDatabase.Open(services.Paths.MeetingsDatabasePath))
        using (var sql = db.CreateCommand())
        {
            sql.CommandText = """
                UPDATE jobs SET state=4, payload=json_set(payload,'$.State',4,'$.TemplateVersion','fixture-legacy')
                WHERE kind=0 AND target IN ($first,$second)
                """;
            sql.Parameters.AddWithValue("$first", first.ToString());
            sql.Parameters.AddWithValue("$second", second.ToString());
            Require(sql.ExecuteNonQuery() >= 2, "两场旧版会议已建立");
        }
        services.Meetings.NotifySettingsChanged();
        window.Navigate(AppPage.Today);
        Task Wait(string condition) => UntilAsync(async () => await web.EvalAsync(condition) == "true", condition);
        const string twoLegacyRows = "$$('#timeline .tl-item.warn').filter(row => row.textContent.includes('可重新整理')).length === 2";
        var model = services.Settings.TextApiModel;
        services.Settings.TextApiModel = "";
        web.RequestRefresh(immediate: true);
        try
        {
            await Wait($"state?.day.missingService && {twoLegacyRows}");
            Record("legacy-warning-hidden-without-service",
                await web.EvalAsync("!$('#serviceNotice').hidden && $('#legacyNotice').hidden") == "true");
        }
        finally
        {
            services.Settings.TextApiModel = model;
            web.RequestRefresh(immediate: true);
        }
        await Wait($"state?.day.legacy.length === 2 && state.meetings.some(m => m.id === '{untitled}')");
        Record("generic-title-uses-local-start-without-minutes", await web.EvalAsync(
            $"state.meetings.find(m => m.id === '{untitled}').title === {JsString(local.ToString("yyyy-MM-dd HH:mm") + " 会议")}") == "true"
            && new SqliteRepository(services.Paths).GetRecording(untitled).Capture?.Title == "DingTalk 会议");
        Record("legacy-warning-is-merged", await web.EvalAsync("""
            !$('#legacyNotice').hidden && $('#legacyCount').textContent.startsWith('2 场') &&
            $$('#timeline .tl-item.warn').filter(row => row.textContent.includes('可重新整理')).length === 2 &&
            !$('#timeline').textContent.includes('上一轮整理在旧版未完成')
            """) == "true");
        var calls = 0;
        var dayCalls = Volatile.Read(ref fixture.DayCalls);
        var started = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforeMeeting = async (id, ct) =>
        {
            if (id != first && id != second) return;
            Interlocked.Increment(ref calls);
            if (started.TrySetResult(id)) await release.Task.WaitAsync(ct);
        };
        try
        {
            await web.EvalAsync("$('#reorganizeAll').click()");
            await Wait("$('#legacyDialog').open && $('#legacyConfirmText').textContent.includes('2 场') && $('#legacyConfirmText').textContent.includes('token 明细')");
            await UiTourRunner.ResizeForTourAsync(window, 96, 1366, 768);
            await CapturePageAsync("batch-update.png");
            await web.EvalAsync("$('#legacyDialog [value=cancel]').click()");
            await Wait("!$('#legacyDialog').open && state.day.legacy.length === 2");
            var dayCallsBeforeConfirmation = Volatile.Read(ref fixture.DayCalls) - dayCalls;
            Record("legacy-confirmation-gate", calls == 0 && dayCallsBeforeConfirmation == 0,
                new { meetingCalls = calls, dayCalls = dayCallsBeforeConfirmation });
            const string confirm = "$('#reorganizeAll').click(); $('#legacyDialog [value=confirm]').click()";
            await web.EvalAsync(confirm);
            var submitted = await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Require(window.QueueStatusText.Contains("重整进度 0/2"), "后台状态显示批量进度");
            window.QueueStatusToggle.IsChecked = true;
            Click(window.QueueCancelLegacy);
            await UntilAsync(() => window.QueueCancelLegacy.Visibility == Visibility.Collapsed, "已取消后续排队");
            window.QueueStatusToggle.IsChecked = false;
            release.TrySetResult();
            await UntilAsync(async () => (await services.Meetings.GetMeetingAsync(submitted)).Status == MinutesJobState.Completed, "已提交的会议完成");
            Record("legacy-cancel-stops-later-items", calls == 1);
            await Wait("state.day.legacy.length === 1 && !$('#reorganizeAll').disabled");
            await web.EvalAsync(confirm);
            await Wait("$('#legacyNotice').hidden && $('#retryDay').hidden && !$('#reorganizeAll').disabled");
            Record("legacy-batch-completes-and-clears", calls == 2);
            Record("legacy-batch-does-not-request-manual-day-refresh", await web.EvalAsync("!$('#updateDay')") == "true");
        }
        finally { release.TrySetResult(); fixture.BeforeMeeting = null; }
    }
}
