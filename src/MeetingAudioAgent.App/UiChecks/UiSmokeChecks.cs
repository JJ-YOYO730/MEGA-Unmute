using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.App.Presentation;
using Button = System.Windows.Controls.Button;
using Control = System.Windows.Controls.Control;
using DataGrid = System.Windows.Controls.DataGrid;
using DataGridCell = System.Windows.Controls.DataGridCell;
using Point = System.Windows.Point;
using SystemColors = System.Windows.SystemColors;
using UserControl = System.Windows.Controls.UserControl;

namespace MeetingAudioAgent.App;

// In-process WPF presentation checks, using only the smoke runner's synthetic fixtures.
// MoveFocus and SelectedItems exercise WPF semantics, not physical input or Narrator.
internal static class UiSmokeChecks
{
    private static readonly (int Width, int Height)[] Sizes = [(960, 640), (1050, 700), (1320, 880)];
    private static readonly string[][] Names =
    [
        ["AutomaticRun", "PauseButton", "RecordingSearch", "RecordingLayout", "RecordingFilter", "Recordings", "ScanSummary"],
        ["Title", "ExportFormat", "Sentences", "Editor", "PersonChoice", "ScopeChoice", "LockIdentity", "AssignButton", "AssignmentFeedback", "NewPersonName", "Chunks", "Notice"],
        ["PersonList", "PersonName", "MergeTarget", "SampleList", "Notice"],
        ["Notice", "SaveSettings", "ComponentStatus", "InputDirectories", "OutputDirectory", "Recursive", "Extensions", "CompletionPolicy", "StableSeconds", "MarkerSuffix", "AutoProcess", "DataDirectory", "ApiBaseUrl", "Workspace", "ApiKey", "KeyStatus", "AsrModel", "Concurrency", "TimeoutSeconds", "RateRetries", "FfmpegPath", "InstallComponent", "CancelInstall", "ModelPath", "MatchThreshold", "MatchMargin", "TextApiBaseUrl", "TextApiModel", "TextApiKey", "TestTextConnection", "AutoGenerateMinutes"]
    ];
    private static readonly string[] BasicSettingsNames = ["SaveSettings", "InputDirectories", "OutputDirectory", "ApiBaseUrl", "AsrModel", "FetchSpeechModels", "ApiKey", "AutoProcess", "AdvancedSettings"];
    private static readonly string[] AdvancedSettingsNames = ["Recursive", "Extensions", "CompletionPolicy", "StableSeconds", "MarkerSuffix", "DataDirectory", "Workspace", "Concurrency", "TimeoutSeconds", "RateRetries", "FfmpegPath", "InstallComponent", "CancelInstall", "ModelPath", "MatchThreshold", "MatchMargin"];
    private static readonly List<object> Observations = [];

    public static async Task VerifyEmptyAsync(App app, MainWindow window, string directory, List<string> checks)
    {
        Observations.Clear();
        Require(window.ViewModel.Recordings.Count == 0 && window.ViewModel.Persons.Count == 0, "空态检查必须位于合成文件扫描前。");
        Require(!window.StartButton.IsEnabled && !window.ConfirmButton.IsEnabled && !window.DetailButton.IsEnabled, "没有选中录音时，需选择的操作按钮应禁用。");
        Require(window.EmptyTitle.Text == "还没有录音", "未扫描空态说明不正确。");
        await CheckPagesAsync(app, window, directory, "empty", checkReachability: true);
        checks.Add("WPF空态：三种窗口目标尺寸下检查四页（受当前屏幕工作区限制）；设置默认折叠高级项，展开后可滚动到达控件与按钮");
        window.Width = 1320; window.Height = 880; window.SelectPage(0);
        await IdleAsync(app, window);
    }

    public static async Task VerifyPopulatedAsync(App app, MainWindow window, string directory, List<string> checks)
    {
        await IdleAsync(app, window);
        await VerifyFilterAndSelectionAsync(app, window);
        await VerifyRecordingLayoutAsync(app, window, directory);
        checks.Add("WPF原生语义：四页切换、每页一对MoveFocus Next/Previous、搜索无结果/清除及状态过滤；Extended多选刷新后按ID保留（非完整键盘遍历或物理按键模拟）");
        checks.Add("录音按开始时间或文件时间倒序；按天分组可收起，切到平铺并切回后保留收起状态");
        await CheckPagesAsync(app, window, directory, "populated", checkReachability: true);
        checks.Add("WPF有数据：三种窗口目标尺寸下检查四页与错误片段展开状态，命名控件和按钮边界及滚动可达性通过");
        await VerifyLongFixturesAsync(app, window, directory);
        checks.Add("WPF合成长内容：三种窗口大小下四页操作可达，人物和样本保留紧凑行高，完整版本号在样本详情可读");
        await VerifyLargeListAsync(app, window, directory);
        checks.Add("WPF千条录音：跳转末条并选择后可见，实际生成的行少于100条；复用虚拟化，不写库或发送请求");
        await VerifyBusyAndErrorPresentationAsync(app, window, directory);
        checks.Add("WPF 受控等待期间正文可编辑，顶部浮动提示约 3 秒后隐藏");
        await VerifyAppearanceAsync(app, window, directory);
        checks.Add("WPF四页普通正文/按钮字重正常；进程内高对比选中多行的单元格/来源正文使用系统选中前景色；减少动态隐藏进度动画并保留处理中提示，覆盖可恢复（非系统/Narrator实测）");
        await File.WriteAllTextAsync(Path.Combine(directory, "ui-checks.json"), JsonSerializer.Serialize(new
        {
            success = true,
            utc = DateTimeOffset.UtcNow,
            layer = "real WPF process; native layout, focus and selection APIs",
            requestedWindowSizesDip = Sizes.Select(x => new { x.Width, x.Height }),
            physicalKeyboard = false,
            focusCoverage = "one native MoveFocus Next/Previous pair from an input on each of four pages; not exhaustive traversal",
            narratorOrExternalUiAutomation = false,
            windowsDpiOrSystemThemeChanged = false,
            errorState = "presentation injected through SetStatus; real failure/catch path not exercised",
            reducedMotion = "process-only Motion.Enabled override verifies hidden progress animation plus visible busy text; Windows preference is not changed",
            observations = Observations
        }, new JsonSerializerOptions { WriteIndented = true }));
        window.Width = 1320; window.Height = 880; window.SelectPage(1);
        await IdleAsync(app, window);
    }

    private static FrameworkElement PageRoot(MainWindow window, int page) => page switch
    {
        0 => window,
        1 => window.Detail,
        2 => window.Persons,
        _ => window.Settings
    };

    private static FrameworkElement Named(MainWindow window, int page, string name) =>
        PageRoot(window, page).FindName(name) as FrameworkElement ?? throw new InvalidOperationException($"第{page}页缺少命名控件：{name}");

    private static async Task CheckPagesAsync(App app, MainWindow window, string directory, string state, bool checkReachability)
    {
        foreach (var size in Sizes)
        {
            window.WindowState = WindowState.Normal;
            window.Width = size.Width; window.Height = size.Height;
            for (var page = 0; page < 4; page++)
            {
                window.SelectPage(page);
                await IdleAsync(app, window);
                var scale = VisualTreeHelper.GetDpi(window);
                var expected = MainWindow.TryGetWindowWorkArea(new WindowInteropHelper(window).Handle, out var workArea)
                    ? MainWindow.FitWindowMinimum(workArea.Size, scale, size) : size;
                Require(window.WindowState == WindowState.Normal && Math.Abs(window.ActualWidth - expected.Width) < 2 && Math.Abs(window.ActualHeight - expected.Height) < 2,
                    $"窗口实际尺寸与工作区可用尺寸不符：{state} {expected.Width}×{expected.Height}，实际{window.ActualWidth}×{window.ActualHeight} / {window.WindowState}。");
                Observations.Add(new { viewport = true, state, page, requestedWidth = size.Width, requestedHeight = size.Height, actualWidth = window.ActualWidth, actualHeight = window.ActualHeight, dpiScale = VisualTreeHelper.GetDpi(window).DpiScaleX });
                VerifyPageAutomation(window, page switch { 0 => "PauseButton", 1 => "Editor", 2 => "PersonName", _ => "SaveSettings" });
                foreach (var scroll in Descendants<ScrollViewer>(PageRoot(window, page))) scroll.ScrollToTop();
                await IdleAsync(app, window);
                if (page == 3 && size.Width == 1320 && state == "empty")
                {
                    // The two service groups are intentionally scrollable; location and save stay discoverable.
                    foreach (var name in new[] { "InputDirectories", "OutputDirectory", "SaveSettings" })
                    {
                        var element = Named(window, page, name);
                        var bounds = element.TransformToAncestor(window).TransformBounds(new Rect(element.RenderSize));
                        var visible = VisibleBounds(element, window);
                        Require(visible.Width + 1.5 >= bounds.Width && visible.Height + 1.5 >= bounds.Height, $"设置首屏应显示文件位置和固定保存栏：{name}。");
                    }
                    Observations.Add(new { settingsInitialViewport = true, size.Width, size.Height, controlsChecked = 3, remainingFields = "verified by scroll reachability" });
                }
                Capture(window, Path.Combine(directory, $"ui-{state}-{size.Width}x{size.Height}-page-{page}.png"));
                if (checkReachability) await VerifyReachabilityAsync(app, window, page, state, size);
                if (page == 1)
                {
                    foreach (var expander in Descendants<Expander>(window.Detail)) expander.IsExpanded = true;
                    await IdleAsync(app, window);
                    await VerifyReachabilityAsync(app, window, page, state + "-expanded", size);
                    Capture(window, Path.Combine(directory, $"ui-{state}-{size.Width}x{size.Height}-chunks-expanded.png"));
                    foreach (var expander in Descendants<Expander>(window.Detail)) expander.IsExpanded = false;
                }
                if (page == 3)
                {
                    VerifySettingsDisclosure(window, state, size);
                    window.Settings.AdvancedSettings.IsExpanded = true;
                    await IdleAsync(app, window);
                    await VerifyReachabilityAsync(app, window, page, state + "-advanced-expanded", size);
                    Require(AdvancedSettingsNames.All(name => Named(window, page, name).IsVisible), "设置高级区展开后有原字段不可见。");
                    Capture(window, Path.Combine(directory, $"ui-{state}-{size.Width}x{size.Height}-settings-advanced-expanded.png"));
                    window.Settings.AdvancedSettings.IsExpanded = false;
                    await IdleAsync(app, window);
                }
                if (page == 2)
                {
                    foreach (var expander in Descendants<Expander>(window.Persons)) expander.IsExpanded = true;
                    await IdleAsync(app, window);
                    await VerifyReachabilityAsync(app, window, page, state + "-person-tools-expanded", size);
                    foreach (var expander in Descendants<Expander>(window.Persons)) expander.IsExpanded = false;
                }
            }
        }
    }

    private static void VerifySettingsDisclosure(MainWindow window, string state, (int Width, int Height) size)
    {
        Require(!window.Settings.AdvancedSettings.IsExpanded, "设置高级区必须默认折叠。");
        Require(BasicSettingsNames.All(name => Named(window, 3, name).IsVisible), "设置基础页缺少必要字段、保存操作或高级入口。");
        Require(AdvancedSettingsNames.All(name => !Named(window, 3, name).IsVisible), "设置基础页直接显示了高级参数。");
        var advancedContent = window.Settings.AdvancedSettings.Content as DependencyObject ?? throw new InvalidOperationException("设置高级区缺少内容。");
        Require(Descendants<Button>(advancedContent).All(button => !button.IsVisible), "设置基础页直接显示了高级操作按钮。");
        Require(Descendants<ToggleButton>(window.Settings.AdvancedSettings).Any(x => ReferenceEquals(x.TemplatedParent, window.Settings.AdvancedSettings)), "设置高级区缺少可操作的原生展开入口。");
        var settings = window.ViewModel.Settings;
        Require(window.Settings.Workspace.Text == settings.Workspace && window.Settings.AsrModel.Text == settings.Model &&
                window.Settings.Concurrency.Text == settings.AsrInFlightLimit.ToString() && window.Settings.TimeoutSeconds.Text == settings.RequestTimeoutSeconds.ToString() &&
                window.Settings.RateRetries.Text == settings.MaxRateLimitRetries.ToString() && window.Settings.StableSeconds.Text == settings.StableSeconds.ToString() &&
                window.Settings.MarkerSuffix.Text == settings.CompletionMarkerSuffix && window.Settings.Recursive.IsChecked == settings.Recursive,
                "设置高级区折叠时没有加载原有服务与完成规则值。");
        if (state == "empty")
            Require(window.Settings.FfmpegPath.Text == (settings.FfmpegPath ?? "") && window.Settings.ModelPath.Text == (settings.ModelPath ?? "") &&
                    window.Settings.Extensions.Text == string.Join(", ", settings.AudioExtensions) &&
                    window.Settings.MatchThreshold.Text == settings.VoiceSimilarityThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture) &&
                    window.Settings.MatchMargin.Text == settings.VoiceMarginThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture) &&
                    window.Settings.CompletionPolicy.SelectedIndex == (settings.CompletionPolicy == MeetingAudioAgent.Core.Domain.CompletionPolicy.Stable ? 0 : 1),
                    "设置高级区首次折叠时没有加载原有组件、后缀、阈值或完成策略。");
        Observations.Add(new { settingsDisclosure = true, state, size.Width, size.Height, advancedCollapsed = true, basicControlsVisible = BasicSettingsNames.Length, advancedFieldsHidden = AdvancedSettingsNames.Length, hiddenValuesLoaded = true });
    }

    private static async Task VerifyReachabilityAsync(App app, MainWindow window, int page, string state, (int Width, int Height) size)
    {
        var root = PageRoot(window, page);
        var named = Names[page].Select(name => Named(window, page, name)).ToArray();
        var controls = named.OfType<Control>().Where(x => x is not UserControl)
            .Concat(Descendants<Button>(root).Where(x => x.Content is not null && !HasAncestor<DataGrid>(x)))
            .Concat(page == 3 ? Descendants<ToggleButton>(window.Settings.AdvancedSettings).Where(x => ReferenceEquals(x.TemplatedParent, window.Settings.AdvancedSettings)).Cast<Control>() : Enumerable.Empty<Control>())
            .Distinct().Where(x => x.IsVisible).ToArray();
        // Invisible collapsed-expander descendants are checked in the explicit expanded pass.
        foreach (var control in controls)
        {
            control.BringIntoView();
            await IdleAsync(app, window);
            var bounds = control.TransformToAncestor(window).TransformBounds(new Rect(control.RenderSize));
            var visible = VisibleBounds(control, window);
            var tolerance = 1.5;
            var fits = control.ActualWidth > 0 && control.ActualHeight > 0 &&
                       visible.Width + tolerance >= bounds.Width && visible.Height + tolerance >= bounds.Height;
            Observations.Add(new { state, page, size.Width, size.Height, control = ControlLabel(control), enabled = control.IsEnabled, bounds = RectValue(bounds), visible = RectValue(visible), fits });
            Require(fits, $"{state} {size.Width}×{size.Height} 第{page}页控件无法完整滚动到视区：{ControlLabel(control)}；bounds={bounds} visible={visible}");
        }
    }

    private static Rect VisibleBounds(FrameworkElement control, Window window)
    {
        var bounds = control.TransformToAncestor(window).TransformBounds(new Rect(control.RenderSize));
        bounds.Intersect(new Rect(new Point(), window.RenderSize));
        for (DependencyObject? current = VisualTreeHelper.GetParent(control); current is not null && current != window; current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement ancestor && (ancestor.ClipToBounds || ancestor is ScrollContentPresenter))
            {
                var clip = ancestor.TransformToAncestor(window).TransformBounds(new Rect(ancestor.RenderSize));
                bounds.Intersect(clip);
                if (bounds.IsEmpty) return Rect.Empty;
            }
        }
        return bounds;
    }

    private static async Task VerifyFilterAndSelectionAsync(App app, MainWindow window)
    {
        window.SelectPage(0); window.RecordingFilter.SelectedIndex = 0; window.RecordingSearch.Clear();
        await IdleAsync(app, window);
        var total = window.Recordings.Items.Count;
        Require(total == 2, "交互测试应复用原冒烟的两条合成录音，不额外发送转写请求。");
        window.RecordingSearch.Text = "第二条合成测试音";
        Require(window.Recordings.Items.Count == 1, "录音名称搜索未过滤为第二条合成录音。");
        window.RecordingSearch.Text = "ui-smoke-no-matching-recording";
        Require(window.Recordings.Items.Count == 0, "无结果搜索未显示空列表。");
        Require(window.EmptyTitle.Text == "没有匹配的录音", "搜索无结果没有切换专用空态说明。");
        window.RecordingSearch.Clear();
        Require(window.Recordings.Items.Count == total, "清除搜索未恢复全部录音。");
        window.RecordingFilter.SelectedIndex = 2;
        Require(window.Recordings.Items.Count == 0, "完成录音不应进入问题筛选。");
        window.RecordingFilter.SelectedIndex = 3;
        Require(window.Recordings.Items.Count == total, "已完成筛选遗漏合成录音。");
        window.RecordingFilter.SelectedIndex = 0;
        Require(window.Recordings.SelectionMode == DataGridSelectionMode.Extended, "录音必须保留Extended多选模式。");
        window.Recordings.SelectedItems.Clear();
        foreach (var row in window.Recordings.Items.Cast<RecordingRow>()) window.Recordings.SelectedItems.Add(row);
        Require(!window.StartButton.IsEnabled && !window.ConfirmButton.IsEnabled && window.DetailButton.IsEnabled, "完成录音应可查看，但不应再次启用开始/完成确认。");
        var selected = window.Recordings.SelectedItems.Cast<RecordingRow>().Select(x => x.Id).Order().ToArray();
        await window.ViewModel.RefreshAsync(); await IdleAsync(app, window);
        Require(selected.SequenceEqual(window.Recordings.SelectedItems.Cast<RecordingRow>().Select(x => x.Id).Order()), "后台刷新丢失录音多选。");
        Require(!window.StartButton.IsEnabled && !window.ConfirmButton.IsEnabled && window.DetailButton.IsEnabled, "刷新后完成录音的操作状态不正确。");
        for (var page = 0; page < 4; page++)
        {
            var nativePage = new[] { AppPage.Recordings, AppPage.Transcript, AppPage.Persons, AppPage.Settings }[page];
            var tab = (TabItem)window.Pages.Items[(int)nativePage]; tab.IsSelected = true;
            await IdleAsync(app, window);
            Require(window.Pages.SelectedIndex == (int)nativePage, "原生页签选中未切换页面。");
            var first = page switch
            {
                0 => window.RecordingSearch,
                1 => window.Detail.Editor,
                2 => window.Persons.PersonName,
                _ => window.Settings.InputDirectories
            };
            first.BringIntoView(); await IdleAsync(app, window); window.Activate();
            Require(first.Focus(), $"第{page}页输入框无法获取WPF焦点。");
            var before = Keyboard.FocusedElement;
            Require(before is not null, $"第{page}页未建立键盘焦点。");
            Require(first.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)), $"第{page}页MoveFocus Next失败。");
            var next = Keyboard.FocusedElement as UIElement;
            Require(next is not null && !ReferenceEquals(before, next), $"第{page}页前向焦点没有移动。");
            Require(next!.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous)), $"第{page}页MoveFocus Previous失败。");
            Require(ReferenceEquals(before, Keyboard.FocusedElement), $"第{page}页反向焦点未回到原输入框。");
        }
    }

    private static async Task VerifyLongFixturesAsync(App app, MainWindow window, string directory)
    {
        var recordingItems = window.Recordings.ItemsSource;
        var sentenceItems = window.Detail.Sentences.ItemsSource;
        var personItems = window.Persons.PersonList.ItemsSource;
        var sampleItems = window.Persons.SampleList.ItemsSource;
        var selectedSample = window.Persons.SampleList.SelectedItem;
        var sampleDetailsExpanded = window.Persons.SampleDetails.IsExpanded;
        var selectedSentence = (window.Detail.Sentences.SelectedItem as UtteranceRow)?.Model.Id;
        var selectedRecordings = window.Recordings.SelectedItems.Cast<RecordingRow>().Select(x => x.Id).ToHashSet();
        var selectedSentences = window.Detail.Sentences.SelectedItems.Cast<UtteranceRow>().Select(x => x.Model.Id).ToHashSet();
        var selectedPerson = (window.Persons.PersonList.SelectedItem as PersonProfile)?.Id;
        var mergeTarget = window.Persons.MergeTargetId;
        var editorDraft = window.Detail.EditedText;
        var assignmentScope = window.Detail.ScopeChoice.SelectedIndex; var assignmentLocked = window.Detail.LockIdentity.IsChecked;
        var nameDraft = window.Persons.NameDraft;
        var title = window.Detail.Title.Text;
        var pathDraft = window.Settings.OutputDirectory.Text;
        var ffmpegDraft = window.Settings.FfmpegPath.Text;
        var modelDraft = window.Settings.ModelPath.Text;
        var longName = string.Concat(Enumerable.Repeat("合成会议名称与长标题_", 14)) + ".wav";
        var longPerson = string.Concat(Enumerable.Repeat("合成长人物姓名", 12));
        var longPath = "C:\\合成测试目录\\" + string.Join("\\", Enumerable.Repeat("部门与多层归档文件夹", 16)) + "\\" + longName;
        var longText = string.Concat(Enumerable.Repeat("这是本机生成的长正文，只用于验证换行、滚动与控件边界，不是任何真实录音内容。", 35));
        var modelVersion = "campplus-zh-cn-16k-" + new string('a', 64) + "-sherpa2.0.1";
        var recordingId = Guid.NewGuid(); var personId = Guid.NewGuid();
        try
        {
            window.Recordings.ItemsSource = new[] { new RecordingRow(new RecordingSummary(recordingId, longName, RecordingState.Completed, longPath, null, 7_200_000, 30, 30, null)) };
            var syntheticSentence = new Utterance(Guid.NewGuid(), recordingId, Guid.NewGuid(), 0, longText, null, "0", 0, 4_000, 0, 4_000);
            window.Detail.Sentences.ItemsSource = new[] { new UtteranceRow(syntheticSentence, longPerson) };
            window.Detail.Sentences.SelectedItem = window.Detail.Sentences.Items[0];
            window.Detail.EditedText = longText; window.Detail.Title.Text = longName;
            window.Persons.PersonList.ItemsSource = new[] { new PersonProfile(personId, longPerson, 1, modelVersion) };
            window.Persons.NameDraft = longPerson;
            window.Persons.SampleList.ItemsSource = new[] { new { CreatedAt = DateTimeOffset.UtcNow, Source = longPath + " · 0—4 秒（片内）", ModelVersion = modelVersion } };
            window.Settings.OutputDirectory.Text = longPath;
            window.Settings.FfmpegPath.Text = longPath + ".exe";
            window.Settings.ModelPath.Text = longPath + ".onnx";
            await CheckPagesAsync(app, window, directory, "long-fixture", checkReachability: true);
            Require(((RecordingRow)window.Recordings.Items[0]).Name == longName && window.Detail.EditedText == longText && window.Persons.NameDraft == longPerson && window.Settings.OutputDirectory.Text == longPath &&
                    window.Settings.FfmpegPath.Text == longPath + ".exe" && window.Settings.ModelPath.Text == longPath + ".onnx", "长内容fixture被截断写回或修改。");
            window.SelectPage(2);
            await IdleAsync(app, window);
            foreach (var (table, columns) in new[] { (window.Persons.PersonList, 1), (window.Persons.SampleList, 2) })
            {
                table.ScrollIntoView(table.Items[0]);
                await IdleAsync(app, window);
                Require(table.Columns.Count == columns && table.ItemContainerGenerator.ContainerFromIndex(0) is DataGridRow { ActualHeight: <= 45 },
                    "人物或样本长内容使列表行增高");
            }
            window.Persons.SampleList.SelectedItem = window.Persons.SampleList.Items[0];
            window.Persons.SampleDetails.IsExpanded = true;
            window.Persons.SampleDetails.BringIntoView();
            await IdleAsync(app, window);
            Require(Descendants<TextBlock>(window.Persons.SampleDetails).Any(text => text.Text == modelVersion && text.IsVisible),
                "样本详情应可读取完整模型版本");
            Capture(window, Path.Combine(directory, "persons-sample-details.png"));
        }
        finally
        {
            window.Recordings.ItemsSource = recordingItems;
            foreach (var row in window.Recordings.Items.Cast<RecordingRow>().Where(x => selectedRecordings.Contains(x.Id))) window.Recordings.SelectedItems.Add(row);
            window.Detail.Sentences.ItemsSource = sentenceItems;
            if (selectedSentence.HasValue) window.Detail.SelectUtterance(selectedSentence.Value);
            foreach (var row in window.Detail.Sentences.Items.Cast<UtteranceRow>().Where(x => selectedSentences.Contains(x.Model.Id) && !window.Detail.Sentences.SelectedItems.Contains(x))) window.Detail.Sentences.SelectedItems.Add(row);
            window.Detail.EditedText = editorDraft; window.Detail.Title.Text = title;
            window.Detail.ScopeChoice.SelectedIndex = assignmentScope; window.Detail.LockIdentity.IsChecked = assignmentLocked;
            window.Persons.PersonList.ItemsSource = personItems;
            if (selectedPerson.HasValue) window.Persons.SelectPerson(selectedPerson.Value);
            window.Persons.MergeTargetId = mergeTarget;
            window.Persons.NameDraft = nameDraft; window.Persons.SampleList.ItemsSource = sampleItems;
            window.Persons.SampleList.SelectedItem = selectedSample;
            window.Persons.SampleDetails.IsExpanded = sampleDetailsExpanded;
            window.Settings.OutputDirectory.Text = pathDraft;
            window.Settings.FfmpegPath.Text = ffmpegDraft;
            window.Settings.ModelPath.Text = modelDraft;
            await IdleAsync(app, window);
        }
    }

    private static async Task VerifyRecordingLayoutAsync(App app, MainWindow window, string directory)
    {
        window.SelectPage(0);
        window.RecordingLayout.SelectedIndex = 0;
        await IdleAsync(app, window);
        var items = window.Recordings.Items.Cast<RecordingRow>().ToArray();
        Require(items.Length == 2 && items.All(row => row.LocalRecordingTime.HasValue) && items[0].LocalRecordingTime > items[1].LocalRecordingTime,
            "录音列表没有按真实文件日期倒序排列。");
        var view = CollectionViewSource.GetDefaultView(window.Recordings.ItemsSource);
        Require(view.Groups?.Count == 2 && view.Groups[0] is CollectionViewGroup { Name: string newest } && newest == items[0].CalendarDay,
            "按天分组没有把最新日期排在第一组。");
        Expander NewestDay() => Descendants<Expander>(window.Recordings).First(group =>
            group.DataContext is CollectionViewGroup { Name: string day } && day == items[0].CalendarDay);
        NewestDay().IsExpanded = false;
        await IdleAsync(app, window);
        window.RecordingLayout.SelectedIndex = 1;
        await IdleAsync(app, window);
        Require(view.GroupDescriptions.Count == 0 && window.Recordings.Items.Cast<RecordingRow>().Select(row => row.Id).SequenceEqual(items.Select(row => row.Id)),
            "平铺丢失录音或改变倒序。");
        window.RecordingLayout.SelectedIndex = 0;
        await IdleAsync(app, window);
        Require(!NewestDay().IsExpanded, "返回按天分组后丢失收起状态。");
        NewestDay().IsExpanded = true;
        await IdleAsync(app, window);
        Capture(window, Path.Combine(directory, "recordings-grouped.png"));
    }

    private static async Task VerifyLargeListAsync(App app, MainWindow window, string directory)
    {
        window.SelectPage(0); window.WindowState = WindowState.Normal; window.Width = 1050; window.Height = 700;
        var original = window.Recordings.ItemsSource;
        var selectedIds = window.Recordings.SelectedItems.Cast<RecordingRow>().Select(x => x.Id).ToHashSet();
        try
        {
            var items = Enumerable.Range(1, 1000).Select(index => new RecordingRow(new RecordingSummary(
                Guid.NewGuid(), $"合成列表验证 {index:D4} · 项目例会.wav", RecordingState.Completed,
                $"C:\\合成验证\\会议{index:D4}.wav", null, 3_600_000, 15, 15, null))).ToArray();
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            window.Recordings.ItemsSource = items;
            await IdleAsync(app, window);
            window.Recordings.SelectedItem = items[^1]; window.Recordings.ScrollIntoView(items[^1]);
            await IdleAsync(app, window);
            var last = window.Recordings.ItemContainerGenerator.ContainerFromItem(items[^1]) as DataGridRow;
            Require(last is not null && VisibleBounds(last, window).Height > 0 && last.IsSelected, "千条录音末项无法滚动到达并选中。");
            var realized = Descendants<DataGridRow>(window.Recordings).Count();
            Require(realized < 100, $"千条列表未有效虚拟化，实际生成{realized}行。");
            Observations.Add(new { largeList = true, itemCount = items.Length, realizedRows = realized, reachLastItemMs = elapsed.ElapsedMilliseconds });
            Capture(window, Path.Combine(directory, "ui-1000-recordings.png"));
        }
        finally
        {
            window.Recordings.ItemsSource = original;
            foreach (var row in window.Recordings.Items.Cast<RecordingRow>().Where(x => selectedIds.Contains(x.Id))) window.Recordings.SelectedItems.Add(row);
            await IdleAsync(app, window);
        }
    }

    private static async Task VerifyBusyAndErrorPresentationAsync(App app, MainWindow window, string directory)
    {
        using var motion = AppearanceResources.OverrideMotionForTesting(true);
        window.Width = 1050; window.Height = 700; window.SelectPage(1);
        await IdleAsync(app, window);
        var original = window.Detail.EditedText;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = window.RunAsync(async () => { entered.TrySetResult(); await release.Task; });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); await IdleAsync(app, window);
            var busy = window.FindName("BusyLabel") as TextBlock ?? throw new InvalidOperationException("缺少BusyLabel，无法核对可控等待状态。");
            Require(window.Activity.IsVisible && window.Activity.IsIndeterminate && busy.IsVisible && busy.Text.Contains("处理", StringComparison.Ordinal), "启用动态效果的异步等待期间没有不定进度/处理中提示。");
            Require(window.Detail.Editor.IsEnabled && window.Detail.Editor.IsReadOnly == false, "等待期间编辑器被阻断。");
            window.Detail.EditedText = "受控等待期间可继续输入的合成草稿。";
            Require(window.Detail.EditedText.Contains("继续输入", StringComparison.Ordinal), "等待期间新输入未保留。");
            Capture(window, Path.Combine(directory, "ui-controlled-busy.png"));
        }
        finally { release.TrySetResult(); await pending.WaitAsync(TimeSpan.FromSeconds(5)); window.Detail.EditedText = original; }
        await IdleAsync(app, window);
        Require(!window.Activity.IsVisible && (window.FindName("BusyLabel") as TextBlock)?.IsVisible == false, "异步完成后忙碌指示未隐藏。");
        const string error = "演示错误：这是一条仅用于UI呈现的合成提示。可修改设置后重试；本检查未触发真实网络失败。";
        window.SetStatus(error, StatusTone.Error); await IdleAsync(app, window);
        Require(window.Status.IsVisible && window.Status.Text == error, "错误呈现注入未保留完整提示。");
        Capture(window, Path.Combine(directory, "ui-error-presentation-injected.png"));
        await Task.Delay(3200);
        await IdleAsync(app, window);
        Require(!window.StatusPanel.IsVisible, "浮动提示未在约 3 秒后隐藏。");
    }

    private static async Task VerifyAppearanceAsync(App app, MainWindow window, string directory)
    {
        await VerifyTypographyAsync(app, window);
        var previous = AppearanceResources.IsHighContrastActive;
        var previousMotion = window.FindResource("Motion.Enabled");
        using (AppearanceResources.OverrideHighContrastForTesting(true))
        {
            await IdleAsync(app, window);
            Require(AppearanceResources.IsHighContrastActive && window.FindResource("Appearance.IsHighContrast") is true, "进程内高对比覆盖没有启用。");
            Require(ReferenceEquals(window.FindResource("Brush.Background.Window"), SystemColors.WindowBrush) &&
                    ReferenceEquals(window.FindResource("Brush.Text.Primary"), SystemColors.WindowTextBrush) &&
                    ReferenceEquals(window.FindResource("Brush.Selection.Background"), SystemColors.HighlightBrush) &&
                    ReferenceEquals(window.FindResource("Brush.Selection.Foreground"), SystemColors.HighlightTextBrush), "高对比语义色没有映射到Windows系统颜色。");
            for (var page = 0; page < 4; page++)
            {
                window.SelectPage(page); await IdleAsync(app, window);
                if (page == 0) await VerifySelectedRecordingForegroundAsync(app, window);
                Capture(window, Path.Combine(directory, $"ui-high-contrast-override-page-{page}.png"));
            }
        }
        await IdleAsync(app, window);
        Require(AppearanceResources.IsHighContrastActive == previous, "进程内高对比覆盖未恢复先前状态。");
        using (AppearanceResources.OverrideMotionForTesting(false))
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = window.RunAsync(() => release.Task);
            try
            {
                await IdleAsync(app, window);
                Require(window.FindResource("Motion.Enabled") is false && !window.Activity.IsIndeterminate && window.Activity.Visibility == Visibility.Collapsed && window.BusyLabel.Visibility == Visibility.Visible, "减少动态模式没有隐藏进度动画并保留处理中反馈。");
                Capture(window, Path.Combine(directory, "ui-reduced-motion-override.png"));
            }
            finally { release.TrySetResult(); await pending.WaitAsync(TimeSpan.FromSeconds(5)); }
        }
        await IdleAsync(app, window);
        Require(Equals(window.FindResource("Motion.Enabled"), previousMotion), "进程内减少动态覆盖未恢复先前状态。");
    }

    private static async Task VerifyTypographyAsync(App app, MainWindow window)
    {
        using var normalAppearance = AppearanceResources.OverrideHighContrastForTesting(false);
        await IdleAsync(app, window);
        var bodySize = (double)window.FindResource("FontSize.Body");
        var uiFont = (System.Windows.Media.FontFamily)window.FindResource("FontFamily.Ui");
        Require(bodySize == 14 && window.FontSize == bodySize, "主窗口没有实际应用14 DIP正文根样式。");
        Require(window.FontFamily.Source == uiFont.Source, "主窗口实际字体没有跟随FontFamily.Ui。");
        var expected = AppearanceResources.WebBackground;
        Require(window.Background is SolidColorBrush background && background.Color == System.Windows.Media.Color.FromRgb(expected.R, expected.G, expected.B), "主窗口实际背景没有应用统一的 v3 外观。");
        Require(window.Detail.FontSize == bodySize && window.Persons.FontSize == bodySize && window.Settings.FontSize == bodySize, "三个派生UserControl没有实际应用14 DIP正文根样式。");
        Observations.Add(new { rootTypography = true, windowFontSize = window.FontSize, windowFontFamily = window.FontFamily.Source, detailFontSize = window.Detail.FontSize, personsFontSize = window.Persons.FontSize, settingsFontSize = window.Settings.FontSize, background = $"#{expected.R:X2}{expected.G:X2}{expected.B:X2}" });
        var ordinaryButtons = new[] { "扫描更新", "试听选中句", "刷新档案", "添加文件夹…" };
        for (var page = 0; page < 4; page++)
        {
            window.SelectPage(page); await IdleAsync(app, window);
            var root = PageRoot(window, page);
            var ordinary = Descendants<Button>(root).FirstOrDefault(x => x.Content?.ToString() == ordinaryButtons[page]);
            Require(ordinary is not null && ordinary.FontWeight == FontWeights.Normal, $"第{page}页普通按钮继承了非Normal字重。");
            var hint = (TextBlock)Named(window, page, page == 0 ? "ScanSummary" : "Notice");
            Require(hint.FontWeight == FontWeights.Normal, $"第{page}页普通说明继承了非Normal字重。");
            var primary = Descendants<Button>(root).Where(x => ReferenceEquals(x.Style, window.FindResource("Primary"))).ToArray();
            Require(primary.All(x => x.FontWeight == FontWeights.SemiBold), $"第{page}页Primary按钮没有保留局部SemiBold字重。");
            var grid = page switch { 0 => window.Recordings, 1 => window.Detail.Sentences, 2 => window.Persons.PersonList, _ => null };
            if (grid is not null && grid.Items.Count > 0)
            {
                grid.ScrollIntoView(grid.Items[0]); await IdleAsync(app, window);
                var row = grid.ItemContainerGenerator.ContainerFromItem(grid.Items[0]) as DataGridRow;
                Require(row is not null && row.FontWeight == FontWeights.Normal, $"第{page}页DataGrid正文行继承了非Normal字重。");
            }
            Observations.Add(new { typography = true, page, ordinaryButton = ordinaryButtons[page], ordinaryWeight = ordinary!.FontWeight.ToString(), bodyWeight = hint.FontWeight.ToString(), primaryButtonsChecked = primary.Length });
        }
        Require(window.Detail.Title.FontWeight == FontWeights.SemiBold, "详情标题没有保留局部SemiBold字重。");
    }

    private static async Task VerifySelectedRecordingForegroundAsync(App app, MainWindow window)
    {
        var grid = window.Recordings;
        Require(grid.Items.Count >= 2, "高对比选中态检查需要原冒烟的两条合成录音。");
        grid.SelectedItems.Clear();
        foreach (var item in grid.Items) grid.SelectedItems.Add(item);
        Require(grid.SelectedItems.Count >= 2, "高对比截图没有选中多条录音。");
        var expected = (System.Windows.Media.Brush)window.FindResource("Brush.Selection.Foreground");
        var sourceColumn = grid.Columns.First(x => x.Header?.ToString() == "来源 / 说明");
        foreach (var item in grid.Items)
        {
            grid.ScrollIntoView(item, sourceColumn); await IdleAsync(app, window);
            var row = grid.ItemContainerGenerator.ContainerFromItem(item) as DataGridRow;
            Require(row is not null && row.IsSelected, "高对比选中录音没有实现对应的选中行。");
            var cells = Descendants<DataGridCell>(row!).Where(x => x.IsVisible).ToArray();
            Require(cells.Length > 0 && cells.All(x => x.IsSelected && SameBrush(x.Foreground, expected)), "高对比选中DataGridCell的实际前景色没有跟随Brush.Selection.Foreground。");
            var sourceText = sourceColumn.GetCellContent(row!) as TextBlock;
            Require(sourceText is not null && SameBrush(sourceText.Foreground, expected), "高对比选中来源说明正文的实际前景色被局部样式覆盖。");
            Observations.Add(new { highContrastSelectedForeground = true, realizedCellCount = cells.Length, sourceTextMatchesSelectionForeground = true, selectedRows = grid.SelectedItems.Count });
        }
    }

    internal static void VerifyPageAutomation(MainWindow window, string expectedControlId)
    {
        var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(window.Pages);
        Require(peer is not null, "页面没有提供辅助技术入口。");
        peer!.InvalidatePeer();
        var pending = new Queue<System.Windows.Automation.Peers.AutomationPeer>(); pending.Enqueue(peer);
        var visited = new HashSet<System.Windows.Automation.Peers.AutomationPeer>();
        var names = new HashSet<string>();
        while (pending.TryDequeue(out var current) && visited.Count < 4000)
        {
            if (!visited.Add(current)) continue;
            names.Add(current.GetAutomationId());
            foreach (var child in current.GetChildren() ?? []) pending.Enqueue(child);
        }
        Require(names.Contains(expectedControlId), $"当前页面的辅助技术树无法访问 {expectedControlId}。");
        var otherPages = new[] { "SelectedDay", "PauseButton", "MeetingTitle", "Editor", "PersonName", "SaveSettings" }.Where(x => x != expectedControlId);
        Require(!otherPages.Any(names.Contains), "页面切换后辅助技术树仍有已隐藏页面的正文。");
        Observations.Add(new { automation = true, expectedControlId, reachablePeers = visited.Count });
    }

    private static bool SameBrush(System.Windows.Media.Brush actual, System.Windows.Media.Brush expected) =>
        actual is SolidColorBrush actualSolid && expected is SolidColorBrush expectedSolid
            ? actualSolid.Color == expectedSolid.Color && actualSolid.Opacity == expectedSolid.Opacity
            : ReferenceEquals(actual, expected);

    private static async Task IdleAsync(App app, Window window)
    {
        await app.Dispatcher.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.Loaded);
        await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) yield return typed;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
    private static bool HasAncestor<T>(DependencyObject child) where T : DependencyObject
    {
        for (var current = VisualTreeHelper.GetParent(child); current is not null; current = VisualTreeHelper.GetParent(current)) if (current is T) return true;
        return false;
    }
    private static string ControlLabel(FrameworkElement element) => element.Name.Length > 0 ? element.Name : element is ContentControl content ? content.Content?.ToString() ?? element.GetType().Name : element.GetType().Name;
    private static object RectValue(Rect value) => value.IsEmpty ? new { empty = true } : (object)new { x = Math.Round(value.X, 2), y = Math.Round(value.Y, 2), width = Math.Round(value.Width, 2), height = Math.Round(value.Height, 2) };
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Capture(Window window, string path)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path); encoder.Save(file);
    }
}
