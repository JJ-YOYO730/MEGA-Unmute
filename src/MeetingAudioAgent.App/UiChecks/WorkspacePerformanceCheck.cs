using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using MeetingAudioAgent.App.Presentation;

namespace MeetingAudioAgent.App;

/// <summary>Offline WebView navigation checks on a fresh synthetic account. Times include WPF
/// navigation, the ready document with actual content and one render pass, not physical paint.</summary>
internal static class WorkspacePerformanceCheck
{
    internal static async Task<bool> RunAsync(MainWindow window, AppServices services, string folder,
        CompanionActionsCheck.Clock clock, CompanionActionsFixture.FixtureMinutesGenerator? generator, bool minimizedLaunch = false)
    {
        var measurements = new List<object>();
        var memory = new List<object>();
        var layouts = new List<object>();
        var background = new Dictionary<string, bool>();
        var passed = true;
        string? failure = null;
        AppPage[] pages = [AppPage.Recordings, AppPage.Assistant, AppPage.Settings, AppPage.Today];
        try
        {
            if (services.IsReviewOnly || services.SettingsService.HasApiKey || services.SettingsService.HasTextApiKey ||
                services.Settings.AutoGenerateMinutes || services.Settings.AutoProcessNewRecordings ||
                (await services.Meetings.GetMeetingSummariesAsync()).Count != 0)
                throw new InvalidOperationException("Requires a fresh, uncredentialed offline test copy.");
            if (minimizedLaunch)
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                background["no-initial-browser"] = window.WindowState == System.Windows.WindowState.Minimized &&
                    window.TodayWeb is { IsShown: false, BrowserEnvironment: null } && window.TodayWebHost.Children.Count == 0;
                var day = window.TodayWeb!.Day;
                window.TodayWeb.SelectDay(day, openOverview: true);
                window.TodayWeb.OpenWeeklyReview(day);
                window.WindowState = System.Windows.WindowState.Normal;
            }
            await CompanionActionsCheck.PrepareCaptureFollowUpAsync(window, services, folder, clock, generator);
            await window.ViewModel.RefreshAsync();
            await UiTourRunner.ResizeForTourAsync(window, 96, 1366, 768);
            await WaitForPage(AppPage.Today);
            if (minimizedLaunch)
            {
                var overview = window.TodayWeb!;
                background["loaded-on-restore"] = overview.IsShown && overview.BrowserEnvironment is not null;
                const string weeklyVisible = "!$('#weeklyReview').hidden && $('#page').hidden && !!$('#weeklyReview .week-counts')";
                for (var i = 0; i < 160 && await Evaluate(AppPage.Today, weeklyVisible) != "true"; ++i)
                    await Task.Delay(50);
                background["week-request-before-browser"] = await Evaluate(AppPage.Today, weeklyVisible) == "true";
                var original = overview.Day;
                var other = original.AddDays(-1);
                var originalKey = JsonSerializer.Serialize(original);
                var otherKey = JsonSerializer.Serialize(other);
                window.WindowState = System.Windows.WindowState.Minimized;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                overview.OpenWeeklyReview(original);
                overview.SelectDay(other, openOverview: true);
                await Task.Delay(600);
                background["held-while-minimized"] = !overview.IsShown &&
                    await overview.EvalAsync($"state.day.key === {originalKey}") == "true";
                window.WindowState = System.Windows.WindowState.Normal;
                for (var i = 0; i < 120 && await Evaluate(AppPage.Today, $"state.day.key === {otherKey}") != "true"; ++i)
                    await Task.Delay(50);
                background["refreshed-on-restore"] = overview.IsShown &&
                    await Evaluate(AppPage.Today, $"state.day.key === {otherKey}") == "true";
                background["later-day-request-wins"] =
                    await Evaluate(AppPage.Today, "$('#weeklyReview').hidden && !$('#page').hidden") == "true";
                overview.SelectDay(original);
                for (var i = 0; i < 120 && await Evaluate(AppPage.Today, $"state.day.key === {originalKey}") != "true"; ++i)
                    await Task.Delay(50);
                await WaitForPage(AppPage.Today);
                background["returned-to-selected-day"] = await Evaluate(AppPage.Today, $"state.day.key === {originalKey}") == "true";
                passed &= background.Values.All(value => value);
            }
            using var process = Process.GetCurrentProcess();
            for (var round = 0; round < 7; ++round)
            {
                foreach (var page in pages)
                {
                    var start = Stopwatch.GetTimestamp();
                    window.Navigate(page);
                    await WaitForPage(page);
                    await Dispatcher.Yield(DispatcherPriority.Render);
                    var elapsed = Stopwatch.GetElapsedTime(start);
                    measurements.Add(new { round, page = page.ToString(), ms = Math.Round(elapsed.TotalMilliseconds, 2) });
                    await Task.Delay(150);
                }
                process.Refresh();
                memory.Add(new { round, process.PrivateMemorySize64, managed = GC.GetTotalMemory(false),
                    process.HandleCount, process.Threads.Count });
            }
            foreach (var (dpi, width, height, dark) in new[] { (96, 1180, 720, false), (144, 1080, 690, true) })
            {
                using var theme = AppearanceResources.OverrideDarkForTesting(dark);
                await UiTourRunner.ResizeForTourAsync(window, dpi, width, height);
                foreach (var page in pages)
                {
                    window.Navigate(page);
                    await WaitForPage(page);
                    await Task.Delay(350);
                    var layout = await Evaluate(page, """
                        (() => { const root=document.documentElement;
                         return {width:root.clientWidth, height:root.clientHeight, scroll:root.scrollWidth,
                          visible:document.body.getBoundingClientRect().width>0, dark:matchMedia("(prefers-color-scheme: dark)").matches,
                          background:getComputedStyle(document.body).backgroundColor};
                        })()
                        """);
                    using var doc = JsonDocument.Parse(layout);
                    var fields = doc.RootElement;
                    var fit = fields.GetProperty("visible").GetBoolean() && fields.GetProperty("dark").GetBoolean() == dark &&
                        fields.GetProperty("scroll").GetInt32() <= fields.GetProperty("width").GetInt32() + 1;
                    passed &= fit;
                    layouts.Add(new { page = page.ToString(), dpi, dark, layout = fields.Clone(), fit });
                    await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, $"page-{dpi}-{page}.png"));
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { failure = ex.ToString(); passed = false; }
        await File.WriteAllTextAsync(Path.Combine(folder, "ui-actions-perf.json"), JsonSerializer.Serialize(new
        {
            passed, failure, timings = StartupTimeline.Marks.Select(m => new { m.Name, m.Ms }),
            measurements, memory, layouts, background
        }, new JsonSerializerOptions { WriteIndented = true }));
        return passed;

        async Task WaitForPage(AppPage target)
        {
            var condition = target switch
            {
                AppPage.Today => "typeof state !== 'undefined' && !!state?.day && !!state?.follow?.items?.length",
                AppPage.Recordings => "typeof state !== 'undefined' && !!state?.rows?.length",
                AppPage.Settings => "!!document.querySelector('#RecordingMinimumSeconds')?.value",
                AppPage.Assistant => "typeof state !== 'undefined' && !!state && !!document.querySelector('.fu')",
                _ => "false"
            };
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromSeconds(20))
            {
                if (window.Pages.SelectedIndex == (int)target && await Evaluate(target,
                        "document.readyState === 'complete' && (" + condition + ")") == "true") return;
                await Task.Delay(12);
            }
            throw new TimeoutException("No content in " + target);
        }

        Task<string> Evaluate(AppPage page, string code) => page switch
        {
            AppPage.Today when window.TodayWeb is { IsShown: true } today => today.EvalAsync(code),
            AppPage.Recordings when window.RecordingsWeb is { IsShown: true } records => records.EvalAsync(code),
            AppPage.Assistant when window.FollowUpsWeb is { IsShown: true } follow => follow.EvalAsync(code),
            AppPage.Settings when window.SettingsWebHost.IsVisible && window.SettingsSurface is { IsReady: true } settings => settings.EvalAsync(code),
            _ => Task.FromResult("false")
        };
    }
}
