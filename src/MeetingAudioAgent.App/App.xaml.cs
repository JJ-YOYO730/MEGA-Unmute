using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.App;

public partial class App : System.Windows.Application
{
    public const string ProductName = "Unmute";
    private Mutex? _instance;
    private AppServices? _services;
    private Task _meetingInitialization = Task.CompletedTask;
    public bool NoTray { get; private set; }
    public bool IsExiting { get; private set; }
    /// <summary>The web pages are used by the normal app; smoke runners keep the native views.</summary>
    internal static bool WebUiEnabled { get; private set; }
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        StartupTimeline.Mark("wpf-startup");
        DispatcherUnhandledException += (_, args) => {
            AppLog.Write("UI", args.Exception); args.Handled = true;
            if (MainWindow is MainWindow main) main.NotifyUnhandled(args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => AppLog.Write("Domain", args.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, args) => { AppLog.Write("Task", args.Exception); args.SetObserved(); };
#if UI_TESTS
        if (e.Args.Contains("--minutes-smoke-test"))
        {
            var code = await MinutesSmokeRunner.RunAsync(this); Shutdown(code); return;
        }
        var scanSmoke = e.Args.Contains("--scan-smoke-test");
        if (scanSmoke || e.Args.Contains("--smoke-test"))
        {
            var code = await SmokeTestRunner.RunAsync(this, e.Args.Contains("--require-bundled-audio"), scanSmoke); Shutdown(code); return;
        }
#endif
        var actionsIndex = Array.IndexOf(e.Args, "--ui-actions");
        var timingIndex = Array.IndexOf(e.Args, "--startup-timing");
        var tourIndex = Array.IndexOf(e.Args, "--ui-tour");
        var actions = actionsIndex >= 0;
        var timing = timingIndex >= 0;
        var tour = tourIndex >= 0;
#if !UI_TESTS
        // Release builds ship without the UI check harness; its switches are ignored.
        actions = false; tour = false;
#endif
        try
        {
            WebUiEnabled = !e.Args.Contains("--classic-ui");
            var reviewOnly = e.Args.Contains("--review-only");
            NoTray = e.Args.Contains("--no-tray") || reviewOnly;
            var dataIndex = Array.IndexOf(e.Args, "--data-dir");
            if ((actions || timing || tour) && (dataIndex < 0 || dataIndex + 1 >= e.Args.Length
                || actions && (reviewOnly || actionsIndex + 1 >= e.Args.Length)
                || timing && (!reviewOnly || timingIndex + 1 >= e.Args.Length)
                || tour && tourIndex + 1 >= e.Args.Length))
            {
                Shutdown(2); return;
            }
            var paths = AppPaths.CreateDefault(dataIndex >= 0 && dataIndex + 1 < e.Args.Length ? e.Args[dataIndex + 1] : null);
            paths = new AppPaths(NormalizeDataDirectory(paths.DataRoot));
            if (e.Args.Contains("--calendar-unschedule"))
            {
                Shutdown(reviewOnly || actions || timing || tour ? 2 : CalendarIntegration.RemoveInstalledTasks());
                return;
            }
            if (e.Args.Contains("--calendar-sync"))
            {
                Shutdown(reviewOnly || actions || timing || tour ? 2 : await CalendarIntegration.RunScheduledAsync(paths.DataRoot));
                return;
            }
            if (actions || timing || tour)
            {
                var defaultRoot = NormalizeDataDirectory(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeetingAudioAgent"));
                if (paths.DataRoot.Equals(defaultRoot, StringComparison.OrdinalIgnoreCase)
                    || paths.DataRoot.StartsWith(defaultRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    Shutdown(2); return;
                }
            }
#if UI_TESTS
            var transcriptReview = actions && e.Args.Contains("--transcript-review-only");
            if (transcriptReview && (!WebUiEnabled || !NoTray || timing || tour || e.Args.Contains("--settings-connection-only")
                || !TranscriptReviewActionsCheck.Prepare(paths.DataRoot, e.Args[actionsIndex + 1])))
            { Shutdown(2); return; }
#endif
            if (actions && !File.Exists(Path.Combine(paths.DataRoot, ".unmute-test-copy")))
            { Shutdown(2); return; }
            if (reviewOnly) paths = ReviewSession.Capture(paths);
            AppLog.PathName = Path.Combine(paths.DataRoot, "app-errors.log");
            var identity = GetInstanceIdentity(paths.DataRoot);
            _instance = new Mutex(true, "Local\\MeetingAudioAgent-" + identity, out var created);
            if (!created) { System.Windows.MessageBox.Show($"{ProductName} 已在运行，请从任务栏右下角托盘打开。", ProductName); Shutdown(); return; }
            var offlineDiagnostics = actions || tour;
            MeetingAudioAgent.Core.Asr.IAsrClient? diagnosticAsr = offlineDiagnostics ? new OfflineAsrClient() : null;
            MeetingAudioAgent.Core.TextProcessing.ITextCompletionClient? diagnosticText = offlineDiagnostics ? new OfflineTextClient() : null;
            AppSettings? diagnosticSettings = null;
#if UI_TESTS
            var connections = actions && e.Args.Contains("--settings-connection-only") ? new SettingsConnectionActionsCheck(paths) : null;
            if (connections is not null) { diagnosticAsr = connections; diagnosticText = connections; diagnosticSettings = connections.Settings; }
            var companionClock = actions ? new CompanionActionsCheck.Clock() : null;
            var fixtureGenerator = actions ? new CompanionActionsFixture.FixtureMinutesGenerator() : null;
#else
            TimeProvider? companionClock = null;
            MeetingAudioAgent.Core.Meetings.IMinutesGenerator? fixtureGenerator = null;
#endif
            var voiceWorkReady = 0;
            var services = new AppServices(paths, settings: diagnosticSettings, reviewOnly: reviewOnly, enableCapture: !reviewOnly && !actions,
                allowLegacyCaptureMigration: dataIndex < 0, asr: diagnosticAsr,
                textClient: diagnosticText, companionClock: companionClock,
                minutesGenerator: fixtureGenerator, followUpClock: companionClock,
                isVoiceWorkReady: () => Volatile.Read(ref voiceWorkReady) != 0,
                calendarOffline: reviewOnly || offlineDiagnostics || timing,
                enableCalendarScheduling: !reviewOnly && !offlineDiagnostics && !timing);
            _services = services;
            StartupTimeline.Mark("services-created");
            if (services.CanWarmUpCapture(diagnostics: offlineDiagnostics || timing)) services.CaptureStartup?.WarmUp();
            // Prepare the meeting database while WPF builds the shell. Engine recovery and page
            // data loading still wait for the meeting coordinator to finish.
            _meetingInitialization = Task.Run(() => services.Meetings.InitializeAsync());
            var window = new MainWindow(services, NoTray);
            MainWindow = window;
#if UI_TESTS
            if (connections is not null || actions && e.Args.Contains("--ui-background"))
            {
                window.ShowActivated = false;
                window.ShowInTaskbar = false;
            }
            if (actions && e.Args.Contains("--perf-only") && e.Args.Contains("--perf-minimized"))
                window.WindowState = System.Windows.WindowState.Minimized;
            if (transcriptReview || actions && e.Args.Contains("--ui-background") && connections is null
                && !e.Args.Contains("--library-only") && !e.Args.Contains("--perf-only"))
            {
                window.ShowActivated = false;
                window.ShowInTaskbar = false;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Top = SystemParameters.VirtualScreenTop;
                window.Left = SystemParameters.VirtualScreenLeft - 2400;
            }
#endif
            window.Show();
            await window.InitializeAsync(_meetingInitialization);
            if (IsExiting) return;
            StartupTimeline.Mark("startup-to-ready");
            _ = StartupTimeline.WriteIfEnabledAsync(paths.CacheDirectory);
            Volatile.Write(ref voiceWorkReady, 1);
            services.Calendar.StartInteractive();
            if (!reviewOnly && !actions && !tour) window.EnableCompanion();
            if (timing)
            {
                object? reader = null;
                var meeting = e.Args.Contains("--diag-open-minutes")
                    ? window.ViewModel.Recordings.FirstOrDefault(item => item.Meeting?.HasMinutes == true) : null;
                if (meeting is not null)
                {
                    await window.OpenMeetingAsync(meeting.Id);
                    reader = new
                    {
                        meetingOpened = window.Minutes.MeetingId == meeting.Id,
                        webReader = window.MinutesUsesWebReader, nativeReader = window.Minutes.IsVisible
                    };
                }
                var path = Path.GetFullPath(e.Args[timingIndex + 1]);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
                {
                    version = typeof(App).Assembly.GetName().Version?.ToString(),
                    reviewOnly, web = WebUiEnabled, recordings = window.ViewModel.Recordings.Count, reader,
                    timings = StartupTimeline.Marks.Select(mark => new { mark.Name, mark.Ms })
                }, new JsonSerializerOptions { WriteIndented = true }));
                await ExitApplicationAsync();
                return;
            }
            if (e.Args.Contains("--diag-open-minutes"))
            {
                // Diagnostics: load the reader once, then return to the overview and stay idle.
                var row = window.ViewModel.Recordings.FirstOrDefault(item => item.Meeting?.HasMinutes == true);
                if (row is not null) { await window.OpenMeetingAsync(row.Id); await Task.Delay(3000); if (!e.Args.Contains("--diag-stay")) window.Navigate(AppPage.Today); }
            }
#if UI_TESTS
            if (actions)
            {
                var folder = e.Args[actionsIndex + 1];
                if (transcriptReview)
                {
                    await ExitApplicationAsync(await TranscriptReviewActionsCheck.RunAsync(window, services, folder) ? 0 : 1);
                    return;
                }
                if (connections is not null)
                {
                    await ExitApplicationAsync(await connections.RunAsync(window, folder) ? 0 : 1);
                    return;
                }
                if (e.Args.Contains("--perf-only"))
                {
                    await ExitApplicationAsync(await WorkspacePerformanceCheck.RunAsync(window, services, folder, companionClock!, fixtureGenerator,
                        e.Args.Contains("--perf-minimized")) ? 0 : 1);
                    return;
                }
                if (e.Args.Contains("--window-only"))
                {
                    await ExitApplicationAsync(await WindowBoundsActionsCheck.RunAsync(window, folder) ? 0 : 1);
                    return;
                }
                if (e.Args.Contains("--capture-ui-only"))
                {
                    if (e.Args.Contains("--ui-background") && (await services.Meetings.GetMeetingSummariesAsync()).Count == 0)
                        await CompanionActionsCheck.PrepareCaptureFollowUpAsync(window, services, folder, companionClock!, fixtureGenerator);
                    await ExitApplicationAsync(await CaptureUiActionsCheck.RunAsync(window, services, folder) ? 0 : 1);
                    return;
                }
                if (e.Args.Contains("--today-only"))
                {
                    await ExitApplicationAsync(await CompanionActionsCheck.RunTodayAsync(window, services, folder, companionClock!, fixtureGenerator) ? 0 : 1);
                    return;
                }
                if (e.Args.Contains("--weekly-only"))
                {
                    await ExitApplicationAsync(await CompanionActionsCheck.RunWeeklyAsync(window, services, folder, companionClock!, fixtureGenerator) ? 0 : 1);
                    return;
                }
                if (e.Args.Contains("--pip-only"))
                {
                    await ExitApplicationAsync(await CompanionActionsCheck.RunPipAsync(window, services, folder, companionClock!, fixtureGenerator) ? 0 : 1);
                    return;
                }
                if (e.Args.Contains("--voice-identity-only"))
                {
                    await ExitApplicationAsync(await VoiceIdentityActionsCheck.RunAsync(window, services, folder) ? 0 : 1);
                    return;
                }
                if (e.Args.Contains("--companion-resume"))
                {
                    await ExitApplicationAsync(await CompanionActionsCheck.VerifyReloadAsync(window, services, folder, companionClock!) ? 0 : 1);
                    return;
                }
                if (e.Args.Contains("--companion-only"))
                {
                    await ExitApplicationAsync(await CompanionActionsCheck.RunAsync(window, services, folder, companionClock!, fixtureGenerator) ? 0 : 1);
                    return;
                }
                if (e.Args.Contains("--library-only"))
                {
                    await ExitApplicationAsync(await RecordingLibraryActionsCheck.RunAsync(window, services, folder) ? 0 : 1);
                    return;
                }
                if (e.Args.Contains("--processing-only"))
                {
                    await ExitApplicationAsync(await ProcessingActionsCheck.RunAsync(window, folder) ? 0 : 1);
                    return;
                }
                if (e.Args.Contains("--settings-only"))
                {
                    await ExitApplicationAsync(await SettingsActionsCheck.RunAsync(window, services, folder) ? 0 : 1);
                    return;
                }
                if (e.Args.Contains("--queue-footer-only"))
                {
                    await ExitApplicationAsync(await ShellActionsCheck.RunAsync(window, folder, processingOnly: true) ? 0 : 1);
                    return;
                }
                var passed = await MinutesActionsCheck.RunAsync(window, _services, folder);
                await FollowUpActionsCheck.RunAsync(window, folder);
                await RecordingsActionsCheck.RunAsync(window, folder);
                passed &= ActionsPassed(folder, "ui-actions.json") && ActionsPassed(folder, "ui-actions-recordings.json");
                // Keep the minutes first-paint probe ahead of the shell check, which visits the reader.
                passed &= await ShellActionsCheck.RunAsync(window, folder);
                passed &= await CompanionActionsCheck.RunAsync(window, services, folder, companionClock!, fixtureGenerator);
                passed &= await RecordingLibraryActionsCheck.RunAsync(window, services, folder);
                passed &= await ProcessingActionsCheck.RunAsync(window, folder);
                passed &= await SettingsActionsCheck.RunAsync(window, services, folder);
                await ExitApplicationAsync(passed ? 0 : 1);
                return;
            }
            if (tour)
            {
                var elapsed = DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime;
                await UiTourRunner.RunAsync(window, e.Args[tourIndex + 1], elapsed);
                await ExitApplicationAsync();
            }
#endif
        }
        catch (Exception ex)
        {
            _ = _services?.CaptureStartup?.Abort();
            if (actions || timing || tour)
            {
                var index = actions ? actionsIndex : timing ? timingIndex : tourIndex;
                if (index + 1 < e.Args.Length)
                {
                    var output = Path.GetFullPath(e.Args[index + 1]);
                    var folder = timing && !actions ? Path.GetDirectoryName(output)! : output;
                    Directory.CreateDirectory(folder);
                    var errorFile = actions ? "ui-actions-error.txt" : timing ? "startup-error.txt" : "ui-tour-error.txt";
                    await File.WriteAllTextAsync(Path.Combine(folder, errorFile), ex.ToString());
                }
                await ExitApplicationAsync(1);
                return;
            }
            System.Windows.MessageBox.Show("启动未完成：" + ex.Message, ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
            await ExitApplicationAsync();
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        IsExiting = true;
        var closing = _services?.CaptureStartup?.Abort() ?? Task.CompletedTask;
        PrepareSessionExit(() => { if (MainWindow is MainWindow main) main.PrepareForExit(); },
            () => closing, TimeSpan.FromSeconds(4));
        base.OnSessionEnding(e);
        e.Cancel = false;
    }

    internal static void PrepareSessionExit(Action prepare, Func<Task> stop, TimeSpan timeout)
    {
        try { prepare(); }
        catch (Exception error) { AppLog.Write("SessionEnding.Prepare", error); }
        try { if (!stop().Wait(timeout)) AppLog.Write("SessionEnding.Stop", "Timed out"); }
        catch (Exception error) { AppLog.Write("SessionEnding.Stop", error); }
    }

    private static bool ActionsPassed(string folder, string name)
    {
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, name)));
        if (!report.RootElement.TryGetProperty("results", out var results)) return false;
        var checks = results.EnumerateArray().Where(result => result.TryGetProperty("pass", out _)).ToArray();
        return checks.Length > 0 && checks.All(result => result.GetProperty("pass").ValueKind == JsonValueKind.True);
    }
    internal static string NormalizeDataDirectory(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    internal static string GetInstanceIdentity(string dataDirectory) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserName + "|" + NormalizeDataDirectory(dataDirectory).ToUpperInvariant())))[..24];
    public async Task ExitApplicationAsync(int exitCode = 0)
    {
        if (IsExiting) return; IsExiting = true;
        // Normal UI exits reach here only after CanExit succeeds. Stop recording before
        // dismissing the tray or waiting for work unrelated to capture.
        var closing = _services?.CaptureStartup?.Abort() ?? Task.CompletedTask;
        try
        {
            var main = MainWindow as MainWindow;
            try { main?.PrepareForExit(); }
            catch (Exception error) { AppLog.Write("Exit.Prepare", error); }
            try { await closing; }
            catch (Exception error) { AppLog.Write("Exit.Capture", error); }
            if (main is not null)
            {
                await main.WaitForFollowUpRemindersAsync();
                await main.WaitForCompanionAsync();
                try { await main.EngineInitialization; }
                catch (Exception error) { System.Diagnostics.Debug.WriteLine(error); }
            }
            try { await _meetingInitialization; }
            catch (Exception error) { System.Diagnostics.Debug.WriteLine(error); }
            if (_services is not null) await _services.DisposeAsync();
        }
        finally { _instance?.Dispose(); _instance = null; Shutdown(exitCode); }
    }
}
