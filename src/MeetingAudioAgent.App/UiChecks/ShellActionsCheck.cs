using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.App.Views;

namespace MeetingAudioAgent.App;

/// <summary>Drives the WPF shell and the real WebView2 bridge on the writable diagnostics fixture.</summary>
internal sealed class ShellActionsCheck(MainWindow window, string folder)
{
    private sealed record Check(string Name, bool Pass, object? Detail = null);
    private const string NoClassicSwitch = """
        !document.documentElement.textContent.includes('切回旧版') &&
        !document.querySelector('[data-call="use-classic"], [data-action="classic"], [data-person-action="classic"]')
        """;
    private readonly List<Check> _checks = [];

    public static async Task<bool> RunAsync(MainWindow window, string folder, bool processingOnly = false)
    {
        Directory.CreateDirectory(folder);
        var runner = new ShellActionsCheck(window, folder);
        try
        {
            if (processingOnly) await runner.CheckProcessingAsync();
            else await runner.RunAsync();
        }
        catch (Exception error) { runner._checks.Add(new("runner", false, error.ToString())); }
        finally { window.ActiveCommandPalette?.Close(); }
        var success = runner._checks.Count > 0 && runner._checks.All(result => result.Pass);
        await File.WriteAllTextAsync(Path.Combine(folder, "ui-actions-shell.json"), JsonSerializer.Serialize(new
        {
            success,
            version = typeof(App).Assembly.GetName().Version?.ToString(),
            nativeInput = "WPF routed PreviewKeyDown with thread-local modifier state",
            webInput = "WebView2 DevTools Input.dispatchKeyEvent",
            paletteCapture = "WPF RenderTargetBitmap with the owned window's transparent corners",
            results = runner._checks
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return success;
    }

    private async Task RunAsync()
    {
        var meetings = window.ViewModel.Recordings.Where(row => row.Meeting?.HasMinutes == true)
            .OrderByDescending(row => row.Meeting!.StartUtc).ToArray();
        Require(meetings.Length >= 6, "The fixture needs six distinct meetings with minutes to verify the recent limit.");
        window.WindowState = WindowState.Normal;
        window.Width = 1180;
        window.Height = 760;
        await IdleAsync();
        await CheckNavigationAsync();
        await CheckProcessingAsync();
        await CheckNativeShortcutAsync();
        await CheckOverviewAndFollowUpsShortcutsAsync();
        var namedMeeting = meetings.Skip(1).FirstOrDefault(row => !string.IsNullOrWhiteSpace(row.DisplayTitle))
            ?? throw new InvalidOperationException("No searchable fixture meeting.");
        await CheckMeetingSearchAsync(namedMeeting);
        await CheckPageAndOperationsAsync(meetings[0].Id);
        await CheckTranscriptAndSearchSyncAsync(namedMeeting);
        await CheckRecentAsync(meetings.Take(6).ToArray());
    }

    private async Task CheckNavigationAsync()
    {
        foreach (var (item, page, heading) in new[]
        {
            (window.NavRecordings, AppPage.Recordings, "全部录音"),
            (window.NavAssistant, AppPage.Assistant, "我的跟进"),
            (window.NavPersons, AppPage.Persons, "人物"),
            (window.NavSettings, AppPage.Settings, "设置"),
            (window.NavToday, AppPage.Today, "今天")
        })
        {
            SelectNavigation(item);
            await IdleAsync();
            var visible = window.Pages.SelectedContent is FrameworkElement { IsVisible: true };
            Record($"nav-{page}", CurrentPage == page && item.IsChecked == true && System.Windows.Automation.AutomationProperties.GetName(item).StartsWith(heading) && visible);
            if (page == AppPage.Recordings)
            {
                await WaitForAsync(() => window.RecordingsWeb?.IsShown == true, "recordings page ready");
                Record("recordings-web-no-classic-switch", !window.RecordingsClassic.IsVisible
                    && await window.RecordingsWeb!.EvalAsync(NoClassicSwitch) == "true");
            }
            if (page == AppPage.Assistant)
            {
                await WaitForAsync(() => window.FollowUpsWeb?.IsShown == true, "follow-ups page ready");
                Record("followups-web-no-classic-switch", !window.Assistant.IsVisible
                    && await window.FollowUpsWeb!.EvalAsync(NoClassicSwitch) == "true");
            }
            if (page == AppPage.Persons)
            {
                // CapturePreview requires content from the first navigation, not just an initialized controller.
                await WaitForAsync(() => window.PersonsWebSurface is { IsReady: true }, "persons page ready for capture");
                Record("persons-web-no-classic-switch", !window.Persons.IsVisible
                    && await window.PersonsWebSurface!.EvalAsync(NoClassicSwitch) == "true");
                await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, "shell-persons.png"));
            }
        }
        await WaitForAsync(async () => window.TodayWeb is { IsShown: true } today
            && await today.EvalAsync("document.querySelector('#dayDate')?.textContent.length > 0") == "true", "overview render");
        Record("today-web-no-classic-switch", !window.Today.IsVisible && await window.TodayWeb!.EvalAsync(NoClassicSwitch) == "true");
        Record("product-brand", window.Title == "Unmute" && window.BrandName.IsVisible && window.BrandName.Text == "Unmute"
            && window.BrandName.Parent is StackPanel brand && brand.Children.Count == 2 && brand.Children[0] is System.Windows.Controls.Image
            && window.Settings.ProductVersion.Text == $"版本 {typeof(App).Assembly.GetName().Version?.ToString(3)}");
        await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, "shell-today.png"));
        Record("top-search-and-import-entry", window.RecordingSearch.IsVisible && window.RecordingSearch.IsEnabled
            && window.ImportFolder.IsVisible && window.ImportFolder.IsEnabled && window.PaletteShortcut.IsVisible);
    }

    private async Task CheckProcessingAsync()
    {
        var summary = window.QueueSummary;
        var toggle = window.QueueStatusToggle;
        var originalText = summary.Text;
        var originalVisibility = toggle.Visibility;
        var originalWidth = window.Width;
        var originalToggle = toggle.IsChecked;
        try
        {
            toggle.IsChecked = false;
            window.Width = window.MinWidth;
            toggle.Visibility = Visibility.Visible;
            summary.Text = "后台处理 · 空闲";
            window.UpdateLayout();
            var singleLineHeight = summary.ActualHeight;

            summary.Text = "后台处理 · 正在整理今日重点";
            window.UpdateLayout();
            var bar = window.QueueStatusBar;
            var textBounds = summary.TransformToAncestor(bar).TransformBounds(new Rect(summary.RenderSize));
            var toggleLeft = toggle.TranslatePoint(new System.Windows.Point(), bar).X;
            Record("processing-summary-wraps-without-overlapping-toggle",
                summary.IsVisible && toggle.IsVisible && toggle.IsEnabled &&
                singleLineHeight > 0 && summary.ActualHeight > singleLineHeight &&
                textBounds.Right <= toggleLeft && textBounds.Bottom <= bar.ActualHeight,
                new { singleLineHeight, wrappedHeight = summary.ActualHeight, textRight = textBounds.Right, toggleLeft });
            CaptureVisual(bar, "queue-footer.png", bar.TryFindResource("Brush.Shell.Sidebar") as System.Windows.Media.Brush);

            var peer = new ToggleButtonAutomationPeer(toggle);
            var provider = (IToggleProvider)peer.GetPattern(PatternInterface.Toggle);
            provider.Toggle();
            await IdleAsync();
            Record("processing-summary-opens-details", !string.IsNullOrWhiteSpace(summary.Text)
                && !summary.Text.Contains('\n') && window.ProcessingDetails.IsOpen
                && window.QueueStatus.IsVisible && !string.IsNullOrWhiteSpace(window.QueueStatus.Text)
                && window.ModelStatus.IsVisible && !string.IsNullOrWhiteSpace(window.ModelStatus.Text));
            provider.Toggle();
            await IdleAsync();
            Record("processing-details-close", !window.ProcessingDetails.IsOpen);
        }
        finally
        {
            summary.Text = originalText;
            toggle.Visibility = originalVisibility;
            toggle.IsChecked = originalToggle;
            window.Width = originalWidth;
            window.UpdateLayout();
        }
    }

    private async Task CheckNativeShortcutAsync()
    {
        SelectNavigation(window.NavSettings);
        await IdleAsync();
        window.Activate();
        FocusManager.SetFocusedElement(window, window.NavSettings);
        Keyboard.Focus(window.NavSettings);
        bool HasSettingsFocus() => window.NavSettings.IsKeyboardFocused || FocusManager.GetFocusedElement(window) == window.NavSettings;
        await WaitForAsync(HasSettingsFocus, "settings navigation ready for Ctrl+K");
        var handled = PressKey(window.NavSettings, Key.K, control: true);
        var palette = await ActivePaletteAsync();
        Record("native-ctrl-k", handled && palette.IsVisible && palette.Owner == window);
        Record("palette-focus", palette.Query.IsKeyboardFocused || FocusManager.GetFocusedElement(palette) == palette.Query);
        var start = palette.Results.SelectedIndex;
        var down = PressKey(palette.Query, Key.Down);
        var next = palette.Results.SelectedIndex;
        var up = PressKey(palette.Query, Key.Up);
        Record("palette-arrow-selection", down && up && start >= 0 && next == start + 1 && palette.Results.SelectedIndex == start);
        var escape = PressKey(palette.Query, Key.Escape);
        await UntilClosedAsync();
        Record("palette-escape", escape && !palette.IsVisible);
        await WaitForAsync(HasSettingsFocus, "focus restored to settings navigation");
        Record("native-focus-restored", true);
    }

    private async Task CheckOverviewAndFollowUpsShortcutsAsync()
    {
        SelectNavigation(window.NavToday);
        await WaitForAsync(() => window.TodayWeb?.IsShown == true, "overview web host");
        var today = window.TodayWeb!;
        today.Focus();
        await today.EvalAsync("document.getElementById('todayBtn').focus()");
        await CheckWebShortcutAsync(AppPage.Today, today.PressControlKAsync);

        SelectNavigation(window.NavAssistant);
        await WaitForAsync(() => window.FollowUpsWeb?.IsShown == true, "follow-ups web host");
        await CheckWebShortcutAsync(AppPage.Assistant, window.FollowUpsWeb!.PressControlKAsync);
    }

    private async Task CheckWebShortcutAsync(AppPage page, Func<Task> press)
    {
        await press().WaitAsync(TimeSpan.FromSeconds(8));
        var palette = await ActivePaletteAsync();
        Record($"web-ctrl-k-{page}", CurrentPage == page && palette.IsVisible && palette.Owner == window);
        var escape = PressKey(palette.Query, Key.Escape);
        await UntilClosedAsync();
        Record($"web-palette-escape-{page}", escape && !palette.IsVisible && CurrentPage == page);
    }

    private async Task CheckMeetingSearchAsync(RecordingRow meeting)
    {
        var palette = await OpenFromNativePageAsync();
        var title = new StringInfo(meeting.DisplayTitle.Trim());
        var query = title.SubstringByTextElements(0, Math.Min(10, title.LengthInTextElements));
        await QueryAsync(palette, query);
        var matching = window.ViewModel.Recordings.Where(row => row.Meeting is not null
            && row.SearchText.Contains(query, StringComparison.OrdinalIgnoreCase)).Select(row => row.Id).ToHashSet();
        var entries = MeetingIds(palette);
        Record("meeting-search", entries.Contains(meeting.Id) && entries.All(matching.Contains),
            new { matches = entries.Length, meetingId = meeting.Id });
        Choose(palette, item => item.MeetingId == meeting.Id);
        await IdleAsync();
        Record("meeting-search-emphasizes-match",
            TextBlocks(palette.Results).SelectMany(block => block.Inlines.OfType<Bold>())
                .Any(bold => new TextRange(bold.ContentStart, bold.ContentEnd).Text.Contains(query, StringComparison.OrdinalIgnoreCase)));
        CaptureVisual(palette, "palette-search.png");
        var enter = PressKey(palette.Query, Key.Enter);
        await WaitForAsync(() => IsMeetingOpen(meeting.Id), "meeting selected by Enter");
        await UntilClosedAsync();
        Record("meeting-enter-opens-minutes", enter && IsMeetingOpen(meeting.Id), new { meetingId = meeting.Id });
        await WaitForAsync(() => window.MinutesWeb?.IsShown == true, "minutes web host");
        Record("minutes-web-no-classic-switch", !window.Minutes.IsVisible && await window.MinutesWeb!.EvalAsync(NoClassicSwitch) == "true");
        await CheckWebShortcutAsync(AppPage.Minutes, window.MinutesWeb!.PressControlKAsync);
    }

    private async Task CheckPageAndOperationsAsync(Guid latest)
    {
        var palette = await OpenFromNativePageAsync();
        Record("palette-operations-available", new[] { "import", "scan", "latest-minutes" }
            .All(key => palette.Entries.Any(item => item.Group == "常用操作" && item.Key == key))
            && !palette.Entries.Any(item => item.Key is "start-recording" or "stop-recording"));
        var pagesFound = true;
        foreach (var (page, title) in new[] { (AppPage.Today, "今日概览"), (AppPage.Recordings, "全部录音"),
            (AppPage.Assistant, "我的跟进"), (AppPage.Persons, "人物"), (AppPage.Settings, "设置"), (AppPage.Capture, "会议录音") })
        {
            await QueryAsync(palette, title);
            pagesFound &= palette.Entries.Any(item => item.Group == "操作" && item.Page == page);
        }
        Record("palette-pages", pagesFound);
        await QueryAsync(palette, "录音");
        Record("palette-group-limit-and-keys", palette.Entries.Count(item => item.Group == "操作") == 3
            && palette.Entries.GroupBy(item => item.Group).All(group => group.Count() <= 3)
            && palette.KeyboardHints.Text == "↑↓ 选择  ·  Enter 打开  ·  Esc 关闭");
        await QueryAsync(palette, "设置");
        Choose(palette, item => item.Page == AppPage.Settings);
        var enter = PressKey(palette.Query, Key.Enter);
        await UntilClosedAsync();
        await IdleAsync();
        await WaitForAsync(() => window.SettingsSurface is { IsReady: true }, "settings web host");
        Record("page-enter-navigates", enter && CurrentPage == AppPage.Settings && !window.Settings.IsVisible);

        palette = await OpenFromNativePageAsync();
        await QueryAsync(palette, "打开最新纪要");
        Choose(palette, item => item.Key == "latest-minutes");
        enter = PressKey(palette.Query, Key.Enter);
        await WaitForAsync(() => IsMeetingOpen(latest), "latest minutes operation");
        await UntilClosedAsync();
        Record("operation-latest-minutes", enter && IsMeetingOpen(latest), new { meetingId = latest });

        var scanInput = Path.Combine(window.ViewModel.Paths.DataRoot, "scan-inbox");
        var inputs = window.ViewModel.Settings.InputDirectories;
        Require(inputs.Count == 1 && Path.GetFullPath(inputs[0]).Equals(scanInput, StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(scanInput)
            && (File.GetAttributes(scanInput) & FileAttributes.ReparsePoint) == 0
            && !Directory.EnumerateFileSystemEntries(scanInput).Any(),
            "The scan check requires an empty scan-inbox inside the isolated profile.");
        palette = await OpenFromNativePageAsync();
        await QueryAsync(palette, "扫描更新");
        Choose(palette, item => item.Key == "scan");
        enter = PressKey(palette.Query, Key.Enter);
        await WaitForAsync(() => window.ScanSummaryText.StartsWith("上次手动扫描发现", StringComparison.Ordinal), "isolated scan completed");
        await UntilClosedAsync();
        Record("operation-scan-update", enter && window.Status.Text.Contains("扫描完成", StringComparison.Ordinal), window.ScanSummaryText);
    }

    private async Task CheckTranscriptAndSearchSyncAsync(RecordingRow meeting)
    {
        SelectNavigation(window.NavRecordings);
        await WaitForAsync(() => window.RecordingsWeb?.IsShown == true, "recordings web host");
        var recordings = window.RecordingsWeb!;
        await CheckWebShortcutAsync(AppPage.Recordings, recordings.PressControlKAsync);
        var term = meeting.DisplayTitle.Trim();
        window.RecordingSearch.Text = term;
        await WaitForAsync(async () => await recordings.EvalAsync(
            $"document.querySelector('#filterInput').value === {JsonSerializer.Serialize(term)}"
            + $" && !!document.querySelector('.rec[data-id=\"{meeting.Id}\"]')") == "true", "recordings search synchronization");
        Record("top-search-sync", CurrentPage == AppPage.Recordings);
        var clicked = await recordings.EvalAsync(
            $"(() => {{ const b = document.querySelector('.rec[data-id=\"{meeting.Id}\"] [data-act=transcript]'); b?.click(); return !!b; }})()");
        Require(clicked == "true", "The recordings fixture must expose the native transcript link.");
        await WaitForAsync(() => CurrentPage == AppPage.Transcript && window.Detail.IsVisible
            && window.Detail.Sentences.Items.OfType<UtteranceRow>().Any(item => item.Model.RecordingId == meeting.Id), "native transcript link");
        Record("contextual-native-transcript", CurrentPage == AppPage.Transcript && window.BackButton.IsVisible && ReferenceEquals(window.BackButton.Parent, window.Pages.Parent));
        var back = new ButtonAutomationPeer(window.BackButton);
        ((IInvokeProvider)back.GetPattern(PatternInterface.Invoke)).Invoke();
        await WaitForAsync(() => CurrentPage == AppPage.Recordings, "back to recordings");
        Record("back-to-origin", window.NavRecordings.IsChecked == true);
        await recordings.EvalAsync("""
            (() => {
                const input = document.querySelector('#filterInput');
                input.value = '';
                input.dispatchEvent(new Event('input', { bubbles: true }));
            })()
            """);
        await WaitForAsync(() => window.RecordingSearch.Text.Length == 0, "recordings filter synchronized to top search");
        Record("recordings-filter-sync-to-top-search", CurrentPage == AppPage.Recordings);
    }

    private async Task CheckRecentAsync(RecordingRow[] meetings)
    {
        foreach (var meeting in meetings)
        {
            await window.OpenMeetingAsync(meeting.Id);
            Require(IsMeetingOpen(meeting.Id), "Opening a fixture meeting did not load the expected minutes.");
        }
        await window.OpenMeetingAsync(meetings[1].Id);
        var expected = new[] { meetings[1].Id }.Concat(meetings.Skip(2).Reverse().Select(meeting => meeting.Id)).ToArray();
        var palette = await OpenFromNativePageAsync();
        var actual = MeetingIds(palette);
        Record("blank-query-recent-five-in-order", palette.Query.Text.Length == 0 && actual.SequenceEqual(expected),
            new { expected, actual });
        await IdleAsync();
        CaptureVisual(palette, "palette-empty.png");
        PressKey(palette.Query, Key.Escape);
        await UntilClosedAsync();
        foreach (var query in new[] { "Fixture 1", "Fixture 2", "Fixture 3", "Fixture 4", "Fixture 5", "Fixture 6", "fixture 2" })
        {
            palette = await OpenFromNativePageAsync();
            await QueryAsync(palette, query);
            PressKey(palette.Query, Key.Escape);
            await UntilClosedAsync();
        }
        palette = await OpenFromNativePageAsync();
        var expectedSearches = new[] { "fixture 2", "Fixture 6", "Fixture 5", "Fixture 4", "Fixture 3" };
        var recentSearches = palette.Entries.Where(item => item.Group == "最近搜索").Select(item => item.Title);
        var stored = JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(window.ViewModel.Paths.DataRoot, "recent-searches.json")));
        Choose(palette, item => item.Recall == "Fixture 4");
        PressKey(palette.Query, Key.Enter);
        Record("palette-five-recent-searches-and-replay", recentSearches.SequenceEqual(expectedSearches)
            && stored?.SequenceEqual(expectedSearches) == true && palette.IsVisible && palette.Query.Text == "Fixture 4");
        PressKey(palette.Query, Key.Escape);
        await UntilClosedAsync();
        var screenshots = new[] { "shell-today.png", "shell-persons.png", "palette-empty.png", "palette-search.png" };
        Record("four-screenshots", screenshots.All(name => new FileInfo(Path.Combine(folder, name)) is { Exists: true, Length: > 1000 }), screenshots);
    }

    private async Task<CommandPaletteWindow> OpenFromNativePageAsync()
    {
        SelectNavigation(window.NavSettings);
        await IdleAsync();
        Require(PressKey(window.NavSettings, Key.K, control: true), "The native Ctrl+K gesture was not handled.");
        return await ActivePaletteAsync();
    }

    private async Task<CommandPaletteWindow> ActivePaletteAsync()
    {
        await WaitForAsync(() => window.ActiveCommandPalette is { IsVisible: true }, "visible command palette");
        await IdleAsync();
        return window.ActiveCommandPalette!;
    }

    private Task UntilClosedAsync() =>
        WaitForAsync(() => window.ActiveCommandPalette is null, "command palette closed");

    private Task IdleAsync() => window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;

    private static Task QueryAsync(CommandPaletteWindow palette, string text)
    {
        palette.Query.Text = text;
        return palette.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;
    }

    private static Guid[] MeetingIds(CommandPaletteWindow palette) => palette.Entries
        .Where(item => item.MeetingId.HasValue).Select(item => item.MeetingId!.Value).ToArray();

    private static void Choose(CommandPaletteWindow palette, Func<CommandPaletteItem, bool> matches)
    {
        var expected = palette.Entries.FirstOrDefault(matches) ?? throw new InvalidOperationException("Expected palette result is missing.");
        var expectedIndex = palette.Results.Items.IndexOf(expected);
        for (var i = 0; i < palette.Entries.Count && !Equals(palette.Results.SelectedItem, expected); i++)
        {
            var key = palette.Results.SelectedIndex < expectedIndex ? Key.Down : Key.Up;
            Require(PressKey(palette.Query, key), $"The palette did not handle {key}.");
        }
        Require(Equals(palette.Results.SelectedItem, expected), "Keyboard could not select the expected palette result.");
    }

    private static IEnumerable<TextBlock> TextBlocks(DependencyObject visual)
    {
        if (visual is TextBlock block) yield return block;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            foreach (var child in TextBlocks(VisualTreeHelper.GetChild(visual, i)))
                yield return child;
    }

    private void CaptureVisual(FrameworkElement visual, string name, System.Windows.Media.Brush? background = null)
    {
        var dpi = VisualTreeHelper.GetDpi(visual);
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(visual.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(visual.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        if (background is not null)
        {
            var surface = new DrawingVisual();
            using (var drawing = surface.RenderOpen())
                drawing.DrawRectangle(background, null, new Rect(visual.RenderSize));
            bitmap.Render(surface);
        }
        bitmap.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name));
        png.Save(stream);
    }

    private AppPage CurrentPage => (AppPage)window.Pages.SelectedIndex;
    private bool IsMeetingOpen(Guid id) => CurrentPage == AppPage.Minutes && window.Minutes.MeetingId == id
        && window.Minutes.ReaderDetail?.Meeting.Id == id;
    private void Record(string name, bool pass, object? detail = null) => _checks.Add(new(name, pass, detail));

    private static void SelectNavigation(System.Windows.Controls.RadioButton item)
    {
        var peer = new RadioButtonAutomationPeer(item);
        ((ISelectionItemProvider)peer.GetPattern(PatternInterface.SelectionItem)).Select();
    }

    private static Task WaitForAsync(Func<bool> check, string description) =>
        WaitForAsync(() => Task.FromResult(check()), description);

    private static async Task WaitForAsync(Func<Task<bool>> check, string description)
    {
        var timeout = TimeSpan.FromSeconds(10);
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            if (await check().WaitAsync(timeout - clock.Elapsed)) return;
            await Task.Delay(60);
        }
        throw new TimeoutException($"Timed out waiting for {description}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // Set only this diagnostics dispatcher's input state. The routed event exercises the actual shell/owned
    // window handlers without typing into the user's foreground application.
    private static bool PressKey(UIElement target, Key key, bool control = false)
    {
        var source = PresentationSource.FromVisual(target) ?? throw new InvalidOperationException("Keyboard target is detached.");
        var input = new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        if (!control)
        {
            target.RaiseEvent(input);
            return input.Handled;
        }
        var previous = new byte[256];
        if (!GetKeyboardState(previous)) throw new Win32Exception();
        var modified = (byte[])previous.Clone();
        modified[0x11] |= 0x80; // VK_CONTROL
        modified[0xA2] |= 0x80; // VK_LCONTROL
        if (!SetKeyboardState(modified)) throw new Win32Exception();
        try { target.RaiseEvent(input); }
        finally { if (!SetKeyboardState(previous)) throw new Win32Exception(); }
        return input.Handled;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKeyboardState([Out] byte[] keyState);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKeyboardState(byte[] keyState);
}
