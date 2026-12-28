using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Data;
using System.Windows.Threading;
using System.Windows.Media.Animation;
using Geometry = System.Windows.Media.Geometry;
using TranslateTransform = System.Windows.Media.TranslateTransform;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using RadioButton = System.Windows.Controls.RadioButton;

namespace MeetingAudioAgent.App;

public enum StatusTone { Info, Success, Warning, Error }
public enum AppPage { Today, Recordings, Minutes, Transcript, Persons, Settings, Assistant, Capture }

public partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }
    internal Task ComponentCheck { get; private set; } = Task.CompletedTask;
    internal Task EngineInitialization { get; private set; } = Task.CompletedTask;
    private readonly bool _noTray;
    private readonly AppServices _services;
    private int _busy;
    private long _statusRevision;
    private bool _allowClose;
    private bool _updatingNavigation;
    private AppPage? _declinedSidebarNavigation;
    private bool _isImporting;
    private bool _queueNeedsAttention;
    private bool _localComponentsNeedAttention;
    private string? _queueActivitySummary = "读取中";
    private readonly HashSet<Guid> _pendingMinutesRegeneration = [];
    private Func<Task>? _statusSecondaryAction;
    private TaskCompletionSource<bool>? _webToastDecision;
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly HashSet<string> _collapsedRecordingDays = new(StringComparer.Ordinal);
    private bool _restoringRecordingDay;
    private readonly Stack<AppPage> _navigationHistory = new();
    private AppPage _contextPage = AppPage.Today;
    private Guid[] _selectedRecordings = [];
    private string _continuationSources = "";
    private IReadOnlyList<RecordingContinuation> _continuationSuggestions = [];
    public MainWindow(AppServices services, bool noTray = false)
    {
        AppearanceResources.Initialize();
        InitializeComponent(); _services = services; _noTray = noTray || services.IsReviewOnly;
        SourceInitialized += (_, _) => ApplyFrameTheme();
        AppearanceResources.Changed += ApplyFrameTheme;
        Closed += (_, _) => AppearanceResources.Changed -= ApplyFrameTheme;
        ProcessingDetails.CustomPopupPlacementCallback = PlaceProcessingDetails;
        StatusPopup.CustomPopupPlacementCallback = (popup, target, _) =>
            [new(new System.Windows.Point((target.Width - popup.Width) / 2, 10), PopupPrimaryAxis.Horizontal)];
        Pages.SizeChanged += (_, _) => { if (StatusPopup.IsOpen) PositionStatusPopup(); };
        StatusPanel.SizeChanged += (_, _) => { if (StatusPopup.IsOpen) PositionStatusPopup(); };
        IsVisibleChanged += (_, _) => UpdateStatusVisibility();
        Today.Visibility = RecordingsClassic.Visibility = App.WebUiEnabled ? Visibility.Collapsed : Visibility.Visible;
        LoadProcessingDismissals();
        ViewModel = new MainViewModel(services.Engine, services.Voice, services.Settings, services.SettingsService, services.Paths, Dispatcher, services.Meetings, services.IsReviewOnly);
        Recordings.ItemsSource = ViewModel.Recordings;
        CollectionViewSource.GetDefaultView(Recordings.ItemsSource).Filter = FilterRecording;
        Detail.Connect(ViewModel, RunAsync, () => services.FollowUps.ConfiguredSelfPersonId, services.Paths.DataRoot);
        Persons.Connect(ViewModel, RunAsync); Settings.Connect(ViewModel, services, RunAsync, RefreshModelAsync);
        ConfigurePersonsWeb();
        ConnectCompanion();
        if (!_noTray)
        {
            services.FollowUps.TaskCompleted += PipTaskCompleted;
            Closed += (_, _) => services.FollowUps.TaskCompleted -= PipTaskCompleted;
        }
        Today.Connect(services, RunAsync, OpenMeetingAsync, () => Navigate(AppPage.Settings), () => _ = RunAsync(ImportFolderAsync));
        ConnectCaptureOverview();
        Minutes.Connect(services, RunAsync, OpenTranscriptAsync);
        ConnectMinutesReader();
        ConnectRecordingLibrary();
        ViewModel.Message += (_, message) => SetStatus(message);
        ViewModel.RefreshStarting += (_, _) => _selectedRecordings = SelectedIds();
        ViewModel.Refreshed += (_, _) =>
        {
            RestoreRecordingSelection(_selectedRecordings);
            UpdatePauseState(); UpdateRecordingPresentation();
            _ = RefreshContinuationSuggestionsAsync();
            RegenerateAfterRetranscription();
        };
        Closing += Window_Closing;
        Closed += (_, _) => { Detail.DisposeReview(); DismissStatus(); StopFollowUpClock(); StopCompanion(); StopFloatingPip(); };
        _statusTimer.Tick += (_, _) =>
        {
            if (_busy > 0 || !StatusPanel.IsVisible || FindResource("Motion.Enabled") is not true) { DismissStatus(); return; }
            _statusTimer.Stop();
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(140));
            var revision = _statusRevision;
            fade.Completed += (_, _) => { if (_statusRevision == revision) DismissStatus(); };
            StatusPanel.BeginAnimation(OpacityProperty, fade);
        };
        ReviewBanner.Visibility = services.IsReviewOnly ? Visibility.Visible : Visibility.Collapsed;
        RecordingRowActions.Visibility = services.IsReviewOnly ? Visibility.Collapsed : Visibility.Visible;
        ImportFolder.IsEnabled = ScanButton.IsEnabled = PauseButton.IsEnabled = !services.IsReviewOnly;
        if (services.IsReviewOnly)
        {
            Title = $"{App.ProductName} · 离线预览";
            CaptureUnavailableHint.Text = "离线预览中，会议录音不可用。";
        }
        ApplyRecordingLayout();
        UpdateAutomaticRunState();
        UpdateRecordingPresentation();
        UpdateNavigation();
        if (!_noTray) CreateTray();
    }
    public Task InitializeAsync() => InitializeAsync(null);

    internal async Task InitializeAsync(Task? meetingInitialization)
    {
        var libraryReady = false;
        async Task<bool> InitializeLibraryAsync()
        {
            await (meetingInitialization ?? Task.Run(() => _services.Meetings.InitializeAsync()));
            if (System.Windows.Application.Current is App { IsExiting: true }) return false;
            StartupTimeline.Mark("meetings-initialized");
            if (!_services.IsReviewOnly)
                await Task.Run(() => ViewModel.Engine.InitializeAsync(startScanner: false));
            StartupTimeline.Mark("engine-initialized");
            return System.Windows.Application.Current is not App { IsExiting: true };
        }
        async Task StartRecorderAsync()
        {
            if (_services.IsReviewOnly) return;
            await InitializeCaptureAsync();
            StartupTimeline.Mark("capture-initialized");
        }
        await RunAsync(async () =>
        {
            StartupTimeline.Mark("window-shown");
            var library = InitializeLibraryAsync();
            if (_services.CaptureStartup is { } startup) library = startup.BindLibraryAsync(library);
            EngineInitialization = Task.WhenAll(library, StartRecorderAsync());
            await EngineInitialization;
            if (System.Windows.Application.Current is App { IsExiting: true }) return;
            ConnectFollowUps();
            await ViewModel.RefreshAsync();
            StartupTimeline.Mark("recordings-loaded");
            if (!App.WebUiEnabled) await Today.RefreshAsync();
            StartupTimeline.Mark("today-loaded");
            if (System.Windows.Application.Current is App { IsExiting: true }) return;
            SetStatus(_services.IsReviewOnly ? "离线预览已就绪；原始资料保持不变，修订保存到临时副本。" : "准备就绪。导入录音文件夹，或打开已有会议继续阅读。");
            StartFollowUpClock();
            libraryReady = true;
        });
        if (System.Windows.Application.Current is App { IsExiting: true }) return;
        Navigate(AppPage.Today);
        ConnectOverviewCalendar();
        // WebView2 finishes initializing only once its host is on screen, so start it after navigation.
        _ = InitializeTodayWebAsync();
        _ = InitializeFollowUpsWebAsync();
        _ = InitializeRecordingsWebAsync();
        // Local component checks (voice model, audio tools) only update status text; keep them off the startup path.
        ComponentCheck = Dispatcher.InvokeAsync(async () =>
        {
            try { await RefreshModelAsync(); }
            catch (Exception ex) { SetLocalComponentStatus("本地组件检查未完成", ex.Message, needsAttention: true); }
            StartupTimeline.Mark("components-checked");
        }, DispatcherPriority.Background).Task.Unwrap();
        if (libraryReady && !_services.IsReviewOnly) ViewModel.Engine.StartScanner();
    }
    public async Task RunAsync(Func<Task> operation)
    {
        _busy++;
        UpdateStatusVisibility();
        try { await operation(); }
        catch (Exception ex)
        {
            AppLog.RecordSupportEvent(Diagnostics.SupportEventSource.Ui, ex);
            SetStatus("操作未完成：" + ex.Message, StatusTone.Error);
            System.Windows.MessageBox.Show(this, ex.Message, "操作未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _busy--; UpdateStatusVisibility(); }
    }
    public void SetStatus(string text, StatusTone tone = StatusTone.Info, Func<Task>? undo = null,
        string? secondaryLabel = null, Func<Task>? secondary = null, TaskCompletionSource<bool>? webDecision = null)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => SetStatus(text, tone, undo, secondaryLabel, secondary, webDecision)); return; }
        if (string.IsNullOrWhiteSpace(text)) { webDecision?.TrySetResult(false); return; }
        _statusRevision++;
        _webToastDecision?.TrySetResult(false);
        _webToastDecision = webDecision;
        var fresh = Status.Visibility != Visibility.Visible;
        StatusPanel.BeginAnimation(OpacityProperty, null);
        Status.Text = text;
        const string circle = "M10,2 A8,8 0 0 1 10,18 A8,8 0 0 1 10,2 Z ";
        var (glyph, brush) = tone switch
        {
            StatusTone.Success => (circle + "M6,10 L9,13 14,7", "Brush.Success.Foreground"),
            StatusTone.Warning => ("M10,2 L18,17 H2 Z M10,7 V11 M10,14 h.1", "Brush.Warning.Foreground"),
            _ => (circle + "M10,9 V14 M10,6 h.1", "Brush.Info.Foreground")
        };
        StatusIcon.Data = Geometry.Parse(glyph);
        StatusIcon.SetResourceReference(System.Windows.Shapes.Path.StrokeProperty, brush);
        StatusIcon.Visibility = tone == StatusTone.Error ? Visibility.Collapsed : Visibility.Visible;
        StatusPip.Visibility = tone == StatusTone.Error ? Visibility.Visible : Visibility.Collapsed;
        Status.Visibility = Visibility.Visible;
        _statusUndoAction = undo;
        _statusSecondaryAction = secondary;
        StatusUndo.Visibility = undo is null && webDecision is null ? Visibility.Collapsed : Visibility.Visible;
        StatusSecondary.Content = secondaryLabel;
        StatusSecondary.Visibility = secondary is null ? Visibility.Collapsed : Visibility.Visible;
        StatusPanel.IsHitTestVisible = StatusUndo.Visibility == Visibility.Visible || secondary is not null;
        _statusTimer.Stop();
        _statusTimer.Start();
        UpdateStatusVisibility();
        if (fresh && IsVisible && FindResource("Motion.Enabled") is true)
        {
            var duration = TimeSpan.FromMilliseconds(180);
            StatusOffset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8, 0, duration) { FillBehavior = FillBehavior.Stop });
            StatusPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { FillBehavior = FillBehavior.Stop });
        }
        System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(Status)?.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
    }
    private void DismissStatus()
    {
        _statusRevision++;
        _statusTimer.Stop();
        StatusPanel.BeginAnimation(OpacityProperty, null);
        StatusOffset.BeginAnimation(TranslateTransform.YProperty, null);
        _webToastDecision?.TrySetResult(false);
        _webToastDecision = null;
        _statusUndoAction = null;
        _statusSecondaryAction = null;
        StatusUndo.Visibility = StatusSecondary.Visibility = Visibility.Collapsed;
        StatusPanel.IsHitTestVisible = false;
        StatusIcon.Visibility = StatusPip.Visibility = Status.Visibility = Visibility.Collapsed;
        Status.Text = "";
        UpdateStatusVisibility();
    }
    private async void StatusSecondary_Click(object sender, RoutedEventArgs e)
    {
        if (_statusSecondaryAction is not { } action) return;
        DismissStatus();
        await RunAsync(action);
    }
    private void UpdateStatusVisibility()
    {
        var hasToast = Status.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(Status.Text);
        var connectionActivity = SettingsWebHost.IsVisible ? _settingsConnectionActivity : null;
        var hasBusyLabel = !hasToast && (connectionActivity is not null || _busy > 0 && !IsScanActive);
        BusyLabel.Text = connectionActivity ?? "处理中…";
        BusyLabel.Visibility = hasBusyLabel ? Visibility.Visible : Visibility.Collapsed;
        if (!IsVisible || !Pages.IsVisible || Pages.ActualWidth <= 0 || !(hasToast || hasBusyLabel))
        {
            StatusPopup.IsOpen = false;
            StatusPanel.Visibility = Visibility.Collapsed;
            return;
        }
        StatusPanel.Visibility = Visibility.Visible;
        PositionStatusPopup();
        StatusPopup.IsOpen = true;
    }

    private void PositionStatusPopup()
    {
        var width = Pages.ActualWidth;
        if (width <= 0) return;
        var margin = StatusPanel.Margin;
        StatusPanel.MaxWidth = Math.Min(540, Math.Max(0, width - margin.Left - margin.Right));
        StatusPanel.Measure(new System.Windows.Size(width, double.PositiveInfinity));
        StatusPopup.Width = StatusPanel.DesiredSize.Width;
        StatusPopup.PlacementRectangle = new Rect(0, 0, width, Pages.ActualHeight);
    }

    public async Task RefreshModelAsync()
    {
        UpdateAutomaticRunState();
        var status = await ViewModel.GetVoiceStatusAsync();
        string? audioIssue = null;
        try { _ = new AudioService(ViewModel.Paths, ViewModel.Settings).ResolveFfmpeg(); }
        catch (FileNotFoundException ex) { audioIssue = ex.Message; }
        var audioStatus = audioIssue is null ? "音频处理已就绪" : "音频处理尚未就绪：" + audioIssue;
        var modelSummary = status.Available ? status.Message : "人物识别未就绪 · 转写仍可使用";
        var componentDetails = status.Available ? audioStatus : $"{status.Message}\n{audioStatus}";
        SetLocalComponentStatus(modelSummary, componentDetails, audioIssue is not null || !status.Available);
        Settings.SetComponentAvailability(audioStatus + "；" + (status.Available ? "人物识别已就绪。" : status.Message));
    }

    private void SetLocalComponentStatus(string summary, string details, bool needsAttention)
    {
        ModelStatus.Text = summary;
        LocalComponentDetails.Text = details;
        _localComponentsNeedAttention = needsAttention;
        ModelStatus.SetResourceReference(TextBlock.ForegroundProperty, needsAttention ? "Brush.Shell.Warning" : "Brush.Shell.Secondary");
        UpdateQueueSummary();
    }

    private void UpdateQueueSummary()
    {
        QueueSummary.Text = _legacyBatchStatus ?? (_queueNeedsAttention ? $"{_queueIssues.Length} 项需要处理" : "后台处理 · " + (_queueActivitySummary ?? "空闲"));
        QueueStatusButton.Tag = _queueNeedsAttention ? "Warning" : null;
        QueueStatusToggle.Visibility = _queueNeedsAttention || _queueActivitySummary is not null ? Visibility.Visible : Visibility.Collapsed;
        QueueStatusButton.ToolTip = _queueIssues.FirstOrDefault() is { } issue ? $"处理 {issue.Title}" : "查看后台处理进度";
        RefreshTrayIcon();
    }

    internal void OpenCompanionSettings()
    {
        Navigate(AppPage.Settings);
        if (App.WebUiEnabled && _settingsSurface is { } surface)
        {
            surface.Push("group", "assistant");
            surface.Focus();
            return;
        }
        Settings.CompanionOptions.IsExpanded = true;
        Settings.CompanionQuietEnabled.BringIntoView();
        Settings.CompanionQuietEnabled.Focus();
    }
    private Guid[] SelectedIds() => Recordings.SelectedItems.Cast<RecordingRow>().Select(x => x.Id).ToArray();
    private void RestoreRecordingSelection(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0) return;
        foreach (var row in Recordings.Items.OfType<RecordingRow>().Where(x => ids.Contains(x.Id)))
            if (!Recordings.SelectedItems.Contains(row)) Recordings.SelectedItems.Add(row);
    }
    private void RecordingLayout_Changed(object sender, SelectionChangedEventArgs e) => ApplyRecordingLayout();
    private void ApplyRecordingLayout()
    {
        if (Recordings?.ItemsSource is null) return;
        var selected = SelectedIds();
        var view = CollectionViewSource.GetDefaultView(Recordings.ItemsSource);
        using (view.DeferRefresh())
        {
            view.GroupDescriptions.Clear();
            if (RecordingLayout.SelectedIndex == 0) view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(RecordingRow.CalendarDay)));
        }
        RestoreRecordingSelection(selected);
    }
    private void RecordingDay_Loaded(object sender, RoutedEventArgs e) => RestoreRecordingDay((Expander)sender);
    private void RecordingDay_ContextChanged(object sender, DependencyPropertyChangedEventArgs e) => RestoreRecordingDay((Expander)sender);
    private void RestoreRecordingDay(Expander group)
    {
        if (group.DataContext is not CollectionViewGroup { Name: string day }) return;
        _restoringRecordingDay = true;
        try { group.IsExpanded = !_collapsedRecordingDays.Contains(day); }
        finally { _restoringRecordingDay = false; }
    }
    private void RecordingDay_Changed(object sender, RoutedEventArgs e)
    {
        if (_restoringRecordingDay || !ReferenceEquals(sender, e.OriginalSource) || sender is not Expander { DataContext: CollectionViewGroup { Name: string day } } group) return;
        if (group.IsExpanded) _collapsedRecordingDays.Remove(day);
        else _collapsedRecordingDays.Add(day);
    }
    private void ExpandRecordingDays(IEnumerable<RecordingRow> rows)
    {
        var changed = false;
        foreach (var row in rows) changed |= _collapsedRecordingDays.Remove(row.CalendarDay);
        if (changed && RecordingLayout.SelectedIndex == 0) Recordings.Items.Refresh();
    }

    private void UpdateAutomaticRunState()
    {
        var status = ViewModel.SettingsService.AutomaticState(ViewModel.Settings, ViewModel.Engine.IsPaused, _services.IsReviewOnly);
        AutomaticRun.IsChecked = status.Enabled;
        AutomaticRun.Content = status.Label;
        AutomaticRun.IsEnabled = !_services.IsReviewOnly && !_isImporting;
        AutomaticRun.ToolTip = status.Details;
    }
    private async void AutomaticRun_Click(object sender, RoutedEventArgs e) => await RunAsync(() =>
    {
        SetAutomaticRun(AutomaticRun.IsChecked == true);
        return Task.CompletedTask;
    });
    internal bool SetAutomaticRun(bool enabled)
    {
        EnsureProcessingAvailable();
        if (_isImporting) return false;
        var service = ViewModel.SettingsService;
        var next = service.Load();
        try
        {
            if (enabled && (!service.SpeechConfigured(next) || !service.TextConfigured(next)))
            {
                SetStatus("在设置中保存语音转写和文字整理的接口配置后，即可开启自动运行。", StatusTone.Warning);
                return false;
            }
            next.AutoProcessNewRecordings = next.AutoGenerateMinutes = enabled;
            service.Save(next);
            ViewModel.Settings.AutoProcessNewRecordings = ViewModel.Settings.AutoGenerateMinutes = enabled;
            Settings.ReconcileAutomaticRunSettings();
            _services.Meetings.NotifySettingsChanged();
            UpdatePauseState();
            SetStatus(enabled ? (ViewModel.Engine.IsPaused ? "自动运行已开启。恢复转写后将继续处理。" : "自动运行已开启。新录音结束后会自动转写并整理纪要。")
                : "自动运行已关闭。已提交的任务会继续完成。", StatusTone.Success);
            return true;
        }
        finally { UpdateAutomaticRunState(); }
    }
    private async void Scan_Click(object sender, RoutedEventArgs e) => await RunAsync(ScanLocalAsync);
    internal async Task ScanLocalAsync()
    {
        EnsureProcessingAvailable();
        if (IsScanActive) return;
        if (ViewModel.Settings.InputDirectories.Count == 0) { await ImportFolderAsync(); return; }
        using var cancellation = BeginScanActivity();
        try
        {
            var scan = await ViewModel.Engine.ScanAsync(CreateScanProgress(cancellation), cancellation.Token);
            if (IsShuttingDown) return;
            ScanActivityText.Text = "正在更新录音列表…";
            await ViewModel.RefreshAsync();
            cancellation.Token.ThrowIfCancellationRequested();
            if (IsShuttingDown) return;
            ScanSummary.Text = $"上次手动扫描发现 {scan.Found} 个音频 · 重复 {scan.Duplicates} 项" +
                (scan.Errors.Count > 0 ? "\n" + string.Join("\n", scan.Errors.Take(4)) : "");
            SetStatus(scan.Errors.Count > 0
                ? $"扫描完成 · 发现 {scan.Found} 个音频，{scan.Errors.Count} 处未能扫描。"
                : $"扫描完成 · 发现 {scan.Found} 个音频。", scan.Errors.Count > 0 ? StatusTone.Warning : StatusTone.Success);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested || IsShuttingDown)
        {
            if (!IsShuttingDown) SetStatus("已取消扫描。已入库的录音仍可查看。");
        }
        finally { EndScanActivity(); }
    }
    private void EnsureProcessingAvailable()
    { if (_services.IsReviewOnly) throw new InvalidOperationException("离线预览不启动音频处理或服务请求。请打开正常版本处理录音。"); }
    private async void Import_Click(object sender, RoutedEventArgs e) => await RunAsync(ImportFolderAsync);
    public async Task ImportFolderAsync()
    {
        EnsureProcessingAvailable();
        if (IsScanActive) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择录音文件夹（只显示子文件夹，确认后扫描音频）", Multiselect = false };
        var previous = ViewModel.Settings.InputDirectories.FirstOrDefault(Directory.Exists);
        if (previous is not null) dialog.InitialDirectory = previous;
        if (dialog.ShowDialog(this) != true) return;
        var folder = PathPolicy.Normalize(dialog.FolderName);
        bool? includeSubdirectories = null;
        if (ViewModel.Settings.Recursive && AppSettings.IsBroadInputDirectory(folder))
        {
            var answer = System.Windows.MessageBox.Show(this,
                "这个文件夹可能包含大量文件。选择“否”只扫描当前层。\n选择“是”将扫描此目录和所有子目录，并记住该选择。",
                "扫描此文件夹的子目录？", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer == MessageBoxResult.Cancel) return;
            includeSubdirectories = answer == MessageBoxResult.Yes;
        }
        await ImportFolderAsync(folder, includeSubdirectories);
    }
    public async Task ImportFolderAsync(string folderPath, bool? includeSubdirectories = null)
    {
        EnsureProcessingAvailable();
        if (IsScanActive) return;
        if (string.IsNullOrWhiteSpace(folderPath)) throw new ArgumentException("请选择包含录音的文件夹。", nameof(folderPath));
        var folder = PathPolicy.Normalize(folderPath);
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("录音文件夹不存在或无法访问，请重新选择：" + folder);
        if (PathPolicy.IsWithin(folder, ViewModel.Paths.DataRoot) || PathPolicy.IsWithin(folder, ViewModel.Settings.OutputDirectory))
            throw new InvalidOperationException("请选择原始录音文件夹。软件数据与导出文件夹不会作为录音来源扫描。");
        using var cancellation = BeginScanActivity();
        var ct = cancellation.Token;
        _isImporting = true; Settings.SetImportInProgress(true);
        UpdateAutomaticRunState();
        var hadSettingsDraft = Settings.HasUnsavedChanges;
        try
        {
            var before = (await Task.Run(() => ViewModel.Engine.GetRecordingsAsync(ct), ct)).Select(x => x.Id).ToHashSet();
            var recursive = includeSubdirectories ?? ViewModel.Settings.IsRecursiveInputDirectory(folder);
            var scan = await ViewModel.Engine.ScanImportedDirectoryAsync(folder, recursive, CreateScanProgress(cancellation), ct);
            if (IsShuttingDown) return;
            ScanActivityText.Text = "正在更新录音列表…";
            var folderRecordings = await Task.Run(async () =>
            {
                var discoveredPaths = scan.Files.ToHashSet(StringComparer.OrdinalIgnoreCase);
                // Content duplicates retain their original primary source. Include every stored source
                // so importing an archive copy still finds and selects the existing recording.
                var snapshots = await ViewModel.Engine.GetMeetingSourceSnapshotsAsync(ct);
                var ids = snapshots.Where(x => x.Recording.Sources.Any(source => discoveredPaths.Contains(source.Path)))
                    .Select(x => x.Recording.Recording.Id).ToHashSet();
                return (await ViewModel.Engine.GetRecordingsAsync(ct)).Where(x => ids.Contains(x.Id)).ToArray();
            }, ct);
            var folderIds = folderRecordings.Select(x => x.Id).ToHashSet();
            var added = folderRecordings.Count(x => !before.Contains(x.Id));
            var existing = folderRecordings.Length - added;
            var ready = folderRecordings.Count(x => CanStart(new RecordingRow(x)));
            var waiting = folderRecordings.Count(x => CanConfirm(new RecordingRow(x)));
            var completed = folderRecordings.Count(x => x.State == RecordingState.Completed);
            if (IsShuttingDown) return;
            await ViewModel.RefreshAsync();
            ct.ThrowIfCancellationRequested();
            if (IsShuttingDown) return;
            RememberImportedDirectory(folder, includeSubdirectories);
            if (!hadSettingsDraft && !Settings.HasUnsavedChanges) Settings.LoadValues();
            else
            {
                var draftDirectories = Settings.InputDirectories.Text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                if (!draftDirectories.Any(x => StringComparer.OrdinalIgnoreCase.Equals(x.TrimEnd('\\', '/'), folder.TrimEnd('\\', '/'))))
                    Settings.InputDirectories.Text = string.Join(Environment.NewLine, draftDirectories.Append(folder));
            }
            RecordingSearch.Clear(); RecordingFilter.SelectedIndex = 0; RefreshRecordingFilter();
            Navigate(AppPage.Recordings);
            Recordings.SelectedItems.Clear();
            var visibleRows = ViewModel.Recordings.Where(x => folderIds.Contains(x.Id)).ToArray();
            ExpandRecordingDays(visibleRows);
            foreach (var row in visibleRows) Recordings.SelectedItems.Add(row);
            if (visibleRows.FirstOrDefault() is { } first)
            {
                Recordings.ScrollIntoView(first); Recordings.UpdateLayout(); Recordings.Focus();
            }
            RecordingsFocusRequested?.Invoke(this, visibleRows.Select(row => row.Id).ToArray());
            var folderSummary = $"所选文件夹找到 {scan.Found} 个音频 · 新增入库 {added} 条 · 已有录音 {existing} 条 · 导入时可开始 {ready} 条、等待 {waiting} 条、转写完成 {completed} 条";
            ScanSummary.Text = folderSummary + SetImportComparison(scan) +
                (scan.Errors.Count > 0 ? "\n" + string.Join("\n", scan.Errors.Take(3)) : "");
            var result = scan.Found == 0
                ? "所选文件夹没有符合当前后缀和扫描范围的音频，请检查文件夹、音频后缀及是否扫描子目录。"
                : folderRecordings.Length == 0
                    ? $"已找到 {scan.Found} 个音频，尚未生成对应录音记录。"
                    : $"已显示并选中此文件夹的 {folderRecordings.Length} 条录音（新增 {added} 条，已有 {existing} 条）。";
            SetStatus(result + (ready > 0 ? "可选择录音开始转写。" : ""),
                scan.Errors.Count == 0 && folderRecordings.Length > 0 ? StatusTone.Success : StatusTone.Warning);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested || IsShuttingDown)
        {
            if (!IsShuttingDown) SetStatus("已取消导入。已入库的录音仍可查看。");
        }
        finally
        {
            _isImporting = false;
            Settings.SetImportInProgress(false);
            UpdateAutomaticRunState();
            UpdatePauseState();
            EndScanActivity();
        }
    }
    private void RememberImportedDirectory(string folder, bool? includeSubdirectories)
    {
        var settings = ViewModel.Settings;
        var directories = settings.InputDirectories.ToList();
        if (!directories.Any(path => StringComparer.OrdinalIgnoreCase.Equals(PathPolicy.Normalize(path), folder))) directories.Add(folder);
        var recursion = new Dictionary<string, bool>(settings.InputDirectoryRecursion, StringComparer.OrdinalIgnoreCase);
        if (includeSubdirectories.HasValue) recursion[folder] = includeSubdirectories.Value;

        var saved = ViewModel.SettingsService.Load();
        saved.InputDirectoryRecursion = recursion;
        saved.InputDirectories = directories;
        ViewModel.SettingsService.Save(saved);
        settings.InputDirectoryRecursion = recursion;
        settings.InputDirectories = directories;
    }
    private static bool CanStart(RecordingRow row) => row.Model.CombinedRecordingId is null
        && (row.Model.State == RecordingState.Ready || row.Model.State == RecordingState.Failed && row.Model.TotalChunks == 0);
    private static bool CanConfirm(RecordingRow row) => row.Model.State is RecordingState.WaitingConfirmation or RecordingState.WaitingStable or RecordingState.SourceChanged or RecordingState.Discovered;
    private async void Start_Click(object sender, RoutedEventArgs e) => await RunAsync(() => StartRecordingsAsync(SelectedIds()));
    /// <summary>Queue the given recordings for transcription (only those that can start).</summary>
    internal async Task StartRecordingsAsync(IReadOnlyCollection<Guid> requested)
    {
        EnsureProcessingAvailable();
        var ids = ViewModel.Recordings.Where(row => requested.Contains(row.Id) && CanStart(row)).Select(x => x.Id).ToArray();
        if (ids.Length == 0) return;
        if (string.IsNullOrWhiteSpace(ViewModel.Settings.ApiBaseUrl) || !ViewModel.SettingsService.HasMatchingSpeechKey(ViewModel.Settings)) { Navigate(AppPage.Settings); SetStatus("请填写转写服务地址与密钥，保存后回到全部录音开始。", StatusTone.Warning); return; }
        await ViewModel.Engine.EnqueueAsync(ids);
        await ViewModel.RefreshAsync();
        SetStatus($"已将 {ids.Length} 项录音加入转写队列。" + (ViewModel.Engine.IsPaused ? "队列已暂停，请恢复转写后继续。" : "处理期间可以继续查看其他会议。"), StatusTone.Success);
    }

    internal async Task<bool> RetryFailedRecordingsAsync(IReadOnlyCollection<Guid> ids)
    {
        if (!CheckAsrRecoveryConfiguration()) return false;
        var queued = await ViewModel.Engine.RetryFailedChunksAsync(ids);
        await ViewModel.RefreshAsync();
        if (queued == 0)
        {
            SetStatus("当前没有可重试的失败片段或录音。", StatusTone.Info);
            return false;
        }
        SetStatus($"已将 {queued} 项录音的失败任务加入转写队列。"
            + (ViewModel.Engine.IsPaused ? "队列已暂停，请恢复转写后继续。" : ""), StatusTone.Success);
        return true;
    }

    internal async Task<bool> RetranscribeSelectedRecordingAsync(Guid recordingId)
    {
        if (!CheckAsrRecoveryConfiguration()) return false;
        if (!await Views.DangerConfirmationDialog.ConfirmAsync(this, "重新转写",
            "将清空当前转写结果并重新转写这条录音，已有手工修改的转写内容不会保留，是否继续？"
            + "\n\n重新转写会再次调用转写服务并可能产生费用。", "重新转写")) return false;
        await ViewModel.Engine.RetranscribeRecordingAsync(recordingId);
        await ViewModel.RefreshAsync();
        SetStatus("已加入重新转写队列。"
            + (ViewModel.Engine.IsPaused ? "队列已暂停，请恢复转写后继续。" : ""), StatusTone.Success);
        return true;
    }

    private bool CheckAsrRecoveryConfiguration()
    {
        EnsureProcessingAvailable();
        try
        {
            if (Uri.TryCreate(ViewModel.Settings.ApiBaseUrl, UriKind.Absolute, out var endpoint)
                && endpoint.Scheme == Uri.UriSchemeHttps && endpoint.UserInfo.Length == 0
                && endpoint.Query.Length == 0 && endpoint.Fragment.Length == 0
                && !string.IsNullOrWhiteSpace(ViewModel.Settings.Model)
                && ViewModel.SettingsService.HasMatchingSpeechKey(ViewModel.Settings)) return true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { }
        Navigate(AppPage.Settings);
        SetStatus("请检查转写服务地址、模型和密钥，保存后再重试。", StatusTone.Warning);
        return false;
    }

    private void Pause_Click(object sender, RoutedEventArgs e) { TogglePause(); }
    public void TogglePause() { if (_services.IsReviewOnly) { SetStatus("离线预览已禁用处理队列。"); return; } if (ViewModel.Engine.IsPaused) ViewModel.Engine.Resume(); else ViewModel.Engine.Pause(); UpdatePauseState(); }
    /// <summary>After a by-channel re-transcription finishes, rebuild the minutes once (the user already confirmed the cost).</summary>
    private void RegenerateAfterRetranscription()
    {
        foreach (var id in _pendingMinutesRegeneration.ToArray())
        {
            var row = ViewModel.Recordings.FirstOrDefault(item => item.Id == id);
            if (row is null) { _pendingMinutesRegeneration.Remove(id); continue; }
            if (row.Model.State != RecordingState.Completed) continue;
            _pendingMinutesRegeneration.Remove(id);
            _ = Task.Run(async () =>
            {
                try { await _services.Meetings.QueueMeetingAsync(id, force: true); }
                catch (Exception ex) when (ex is InvalidOperationException or IOException) { Dispatcher.Invoke(() => SetStatus("重新整理纪要未开始：" + ex.Message)); }
            });
        }
    }

    private void UpdatePauseState()
    {
        UpdateAutomaticRunState();
        var paused = ViewModel.Engine.IsPaused;
        PauseButton.Content = paused ? "恢复转写" : "暂停转写";
        var rows = ViewModel.Recordings;
        var queued = rows.Count(x => x.Model.State == RecordingState.Queued);
        var processing = rows.Count(x => x.Model.State is RecordingState.Preprocessing or RecordingState.Transcribing or RecordingState.Matching);
        _canToggleTranscriptionPause = !_services.IsReviewOnly && (paused || queued > 0 || processing > 0);
        PauseButton.Visibility = _canToggleTranscriptionPause ? Visibility.Visible : Visibility.Collapsed;
        var minutesQueued = rows.Count(x => x.Meeting?.Status == MinutesJobState.Queued);
        var live = _services.Meetings.ActiveJobs;
        var minutesRunning = Math.Max(live.Meetings, rows.Count(x => x.Meeting?.Status == MinutesJobState.Generating));
        var audioProgress = rows.FirstOrDefault(row => row.Model.Progress is not null &&
            row.Model.State is RecordingState.Preprocessing or RecordingState.Transcribing or RecordingState.Matching)?.Model.Progress;
        _pipProcessing = _services.IsReviewOnly ? null
            : processing > 0 && (!paused || audioProgress is not null) ? ("正在转写", audioProgress)
            : minutesRunning > 0 ? ("正在整理纪要", rows.FirstOrDefault(row => row.Meeting?.Status == MinutesJobState.Generating)?.Meeting?.Progress)
            : null;
        var dayRunning = live.Days;
        UpdateProcessingIssues(rows);
        var parts = new List<string>();
        if (_legacyBatchStatus is { } batch) parts.Add(batch);
        if (_services.IsReviewOnly) parts.Add("离线预览 · 处理已禁用");
        else
        {
            if (paused) parts.Add("转写已暂停");
            if (processing > 0) parts.Add($"转写处理中 {processing} 项");
            if (queued > 0) parts.Add($"等待转写 {queued} 项");
            if (minutesRunning > 0) parts.Add($"整理纪要 {minutesRunning} 场");
            if (dayRunning > 0) parts.Add("整理今日重点");
            if (minutesQueued > 0) parts.Add($"等待整理 {minutesQueued} 场");
            if (parts.Count == 0) parts.Add("当前没有后台任务运行");
            if (paused && processing > 0) parts.Add("已发送请求继续保存");
        }
        QueueStatus.Text = string.Join("\n", parts);
        QueueProgress.Estimate = _services.IsReviewOnly ? null : rows.FirstOrDefault(x => x.EstimatedProgress is not null)?.EstimatedProgress;
        _queueActivitySummary = _services.IsReviewOnly ? null
            : _legacyBatchStatus is not null ? _legacyBatchStatus
            : paused ? "转写暂停"
            : processing > 0 ? "正在转写"
            : minutesRunning > 0 ? "正在整理纪要"
            : dayRunning > 0 ? "正在整理今日重点"
            : queued > 0 ? "等待转写"
            : minutesQueued > 0 ? "等待整理"
            : null;
        UpdatePipMinutes();
        UpdateQueueSummary();
    }
    private async void Confirm_Click(object sender, RoutedEventArgs e) => await RunAsync(() => ConfirmRecordingsAsync(SelectedIds()));
    /// <summary>Confirm that the given recordings have finished (asks first; binds the current file version).</summary>
    internal async Task ConfirmRecordingsAsync(IReadOnlyCollection<Guid> requested)
    {
        EnsureProcessingAvailable();
        var ids = ViewModel.Recordings.Where(row => requested.Contains(row.Id) && CanConfirm(row)).Select(x => x.Id).ToArray();
        if (ids.Length == 0) return;
        if (!await Views.DangerConfirmationDialog.ConfirmAsync(this, "确认录音完成",
            $"确认选中的 {ids.Length} 项录音已经完成、后续不会继续追加？此确认绑定当前文件版本。", "确认完成", danger: false)) return;
        foreach (var id in ids)
        {
            var changedSource = ViewModel.Recordings.Any(row => row.Id == id && row.Model.State == RecordingState.SourceChanged);
            await ViewModel.Engine.ConfirmCompletedAsync(id);
            if (changedSource) AcknowledgeRecordingIssue(id);
        }
        await ViewModel.RefreshAsync();
        SetStatus("录制结束状态已确认，可选择可开始的录音进行转写。", StatusTone.Success);
    }
    internal static bool CanStartRow(RecordingRow row) => CanStart(row);
    internal static bool CanConfirmRow(RecordingRow row) => CanConfirm(row);
    internal IReadOnlyList<RecordingContinuation> ContinuationSuggestionList => _continuationSuggestions;
    internal bool HasImportComparison => ImportComparisonDetails.Visibility == Visibility.Visible;
    internal string ScanSummaryText => ScanSummary.Text;
    internal string QueueStatusText => QueueStatus.Text;
    /// <summary>Raised when recordings should be shown and selected (after import or merge).</summary>
    internal event EventHandler<IReadOnlyList<Guid>>? RecordingsFocusRequested;

    private async Task RefreshContinuationSuggestionsAsync()
    {
        if (_services.IsReviewOnly) return;
        var sourceVersion = ViewModel.Settings.MeetingsTimeZoneId + "|" + string.Join("|",
            ViewModel.Recordings.Where(row => row.Model.State is RecordingState.Ready or RecordingState.Completed)
                .Select(row => $"{row.Id:N}:{row.Model.ContentHash}:{row.Model.State}:{row.Model.DurationMs}"));
        if (sourceVersion == _continuationSources) return;
        _continuationSources = sourceVersion;
        try
        {
            var next = await Task.Run(() => ViewModel.Engine.GetContinuationSuggestionsAsync());
            if (sourceVersion != _continuationSources) return;
            _continuationSuggestions = next;
            ContinuationSuggestions.Visibility = next.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (sourceVersion == _continuationSources) _continuationSources = "";
        }
    }

    private async void ContinuationSuggestions_Click(object sender, RoutedEventArgs e) => await ShowContinuationSuggestionsAsync();
    internal async Task<bool> MergeSelectedRecordingsAsync(IReadOnlyCollection<Guid> ids)
    {
        if (_services.IsReviewOnly) return false;
        var selection = ids.Distinct().ToArray();
        var ordered = await Task.Run(() => ViewModel.Engine.GetManualMergeOrder(selection));
        var rows = ViewModel.Recordings.ToDictionary(row => row.Id);
        var titles = ordered.Select((id, index) => rows.TryGetValue(id, out var row)
            ? $"{index + 1}. {row.DisplayTitle}"
            : throw new InvalidOperationException("所选录音已变化，请刷新后重新选择。"));
        if (!RecordingsWebHost.IsVisible || !await Views.DangerConfirmationDialog.ConfirmAsync(this, "合并录音",
            "将按以下顺序创建一场合并会议。原始录音和已有转写都会保留。\n\n" + string.Join("\n", titles), "合并录音", danger: false))
            return false;
        await PresentMergedRecordingAsync(await Task.Run(() => ViewModel.Engine.CombineRecordingsAsync(ordered)));
        return true;
    }

    private async Task PresentMergedRecordingAsync(RecordingSummary combined)
    {
        RecordingSearch.Clear();
        RecordingFilter.SelectedIndex = 0;
        await ViewModel.RefreshAsync();
        if (ViewModel.Recordings.FirstOrDefault(item => item.Id == combined.Id) is { } row)
        {
            ExpandRecordingDays([row]);
            Recordings.SelectedItem = row;
            Recordings.ScrollIntoView(row);
            RecordingsFocusRequested?.Invoke(this, [row.Id]);
        }
        SetStatus(combined.State == RecordingState.Completed
            ? "合并会议已创建，已复用现有转写。打开会议后可生成合并纪要。"
            : "合并会议已创建。选择新会议开始转写时，仅发送仍待转写的片段。", StatusTone.Success);
    }

    internal async Task ShowContinuationSuggestionsAsync()
    {
        if (_services.IsReviewOnly || _continuationSuggestions.Count == 0) return;
        var dialog = new Views.ContinuationDialog(_continuationSuggestions, id => ViewModel.Engine.GetTranscriptPlaybackTracks(id),
            ViewModel.Engine.DecodePlaybackFileAsync) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Selection is not { } selected) return;
        ContinuationSuggestions.IsEnabled = false;
        try
        {
            await RunAsync(async () =>
            {
                var combined = await Task.Run(() => ViewModel.Engine.CombineContinuationAsync(selected));
                await PresentMergedRecordingAsync(combined);
            });
        }
        finally { ContinuationSuggestions.IsEnabled = true; }
    }
    private async void Detail_Click(object sender, RoutedEventArgs e) => await OpenSelectedAsync();
    private async void Recordings_DoubleClick(object sender, MouseButtonEventArgs e) => await OpenSelectedAsync();
    private async Task OpenSelectedAsync() => await RunAsync(async () => { if (ClassicRecordingVisibility != RecordingVisibility.Library || Recordings.SelectedItem is not RecordingRow row) return; if (row.Meeting is not null) await OpenMeetingAsync(row.Id); else await OpenTranscriptAsync(row.Id); });
    public Task OpenMeetingAsync(Guid id) => OpenMinutesReaderAsync(id);
    public async Task OpenTranscriptAsync(Guid id)
    {
        Detail.ClearParticipantLines();
        Detail.LeaveMicrophoneReview();
        if (await Detail.LoadAsync(id)) Navigate(AppPage.Transcript);
    }

    private async Task OpenParticipantTranscriptAsync(Guid meetingId, MeetingParticipant participant)
    {
        Detail.ClearParticipantLines();
        Detail.LeaveMicrophoneReview();
        if (!await Detail.LoadAsync(meetingId)) return;
        if (Detail.ShowParticipantLines(meetingId, participant.Name, participant.LineIds) is not { } first)
            throw new InvalidOperationException("原始转写已更新，请重新打开纪要查看当前发言。");

        Navigate(AppPage.Transcript);
        await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Loaded);
        Detail.SelectParticipantLine(meetingId, first);
    }
    public async Task OpenTranscriptAtAsync(Guid meetingId, string lineId)
    {
        if (!Guid.TryParse(lineId, out var utteranceId)) throw new InvalidOperationException("这条原文引用的标识无效，请从会议的原始转写查看当前内容。");
        var source = await ViewModel.Engine.GetTranscriptAsync(meetingId);
        if (source.Recording.Id != meetingId || !source.Utterances.Any(u => u.Id == utteranceId && u.RecordingId == meetingId))
            throw new InvalidOperationException("这条原文引用已失效或不属于该会议，请从会议的原始转写查看当前内容。");
        await OpenTranscriptAsync(meetingId);
        await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Loaded);
        Detail.SelectUtterance(utteranceId);
        if (Detail.Sentences.SelectedItem is not UtteranceRow selected || selected.Model.Id != utteranceId || selected.Model.RecordingId != meetingId)
            throw new InvalidOperationException("原始转写已更新，未能定位这条引用。请在当前会议中查看最新内容。");
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RunAsync(async () => { await ViewModel.RefreshAsync(); if (!App.WebUiEnabled) await Persons.ReloadAsync(); await RefreshModelAsync(); });
    internal void NotifyUnhandled(Exception error)
    {
        SetStatus("操作未完成：" + error.Message);
        if (!IsVisible) _tray?.ShowUntrackedBalloon(5000, App.ProductName, "操作未完成：" + error.Message, System.Windows.Forms.ToolTipIcon.Error);
    }
    private void ShowFromTray() { Show(); WindowState = WindowState.Normal; Activate(); }
    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose || ((App)System.Windows.Application.Current).IsExiting) return;
        e.Cancel = true;
        if (_noTray) { if (CanExit()) await ((App)System.Windows.Application.Current).ExitApplicationAsync(); return; }
        Hide();
        _floatingPip?.Farewell();
        if (TrayBalloonAvailable && _tray is { } tray)
        {
            tray.ShowBalloon(TrayBalloonKind.Generic, 1800, $"{App.ProductName} 仍在后台", "可从托盘打开。退出会保存进度。", System.Windows.Forms.ToolTipIcon.Info);
        }
    }
    private bool CanExit()
    {
        if (!Detail.HasUnsavedTextEdits && !Settings.HasUnsavedChanges && !_calendarWebDirty && !Minutes.HasUnsavedChanges && !Persons.HasUnsavedNameChanges && !Assistant.HasUnsavedPlanChanges) return true;
        ShowFromTray();
        return Views.DangerConfirmationDialog.Confirm(this, "尚未保存",
            "还有尚未保存的修订或设置。退出会放弃这些草稿，已保存的结果会继续保留。是否退出？", "退出");
    }
    public void PrepareForExit() { _allowClose = true; _ = CancelScanForExitAsync(); StopFollowUpClock(); StopCompanion(); StopFloatingPip(); Detail.StopPlayback(); ClearMinutesEvidence(); DisposeTray(); IsEnabled = false; SetStatus("正在保存进度并退出；未收回结果的请求将保留为结果不确定。"); }
    public void Navigate(AppPage page)
    {
        if (!CanLeaveSettings(page)) { UpdateNavigation(); return; }
        if (Pages.SelectedIndex != (int)page)
        {
            if (Pages.SelectedIndex >= 0) _navigationHistory.Push((AppPage)Pages.SelectedIndex);
            Pages.SelectedIndex = (int)page;
        }
        UpdateNavigation(); UpdateLayout();
    }
    public void NavigateBack()
    {
        if (!_navigationHistory.TryPeek(out var page)) { Navigate(_contextPage); return; }
        if (!CanLeaveSettings(page)) return;
        _navigationHistory.Pop();
        Pages.SelectedIndex = (int)page;
        UpdateNavigation(); UpdateLayout();
    }
    private void Back_Click(object sender, RoutedEventArgs e) => NavigateBack();
    private void Navigation_Invoked(object sender, RoutedEventArgs e)
    {
        if (_updatingNavigation || Pages is null || sender is not RadioButton { Tag: string target }
            || !Enum.TryParse<AppPage>(target, out var page)) return;
        var clicked = e.RoutedEvent == System.Windows.Controls.Primitives.ButtonBase.ClickEvent;
        if (clicked && _declinedSidebarNavigation == page) return;
        if (Pages.SelectedIndex == (int)page)
        {
            if (clicked && page == AppPage.Today) _ = OpenOverviewDateAsync(OverviewToday());
            return;
        }
        Navigate(page);
        if (clicked && page == AppPage.Today && Pages.SelectedIndex == (int)page)
            _ = OpenOverviewDateAsync(OverviewToday());
        if (Pages.SelectedIndex != (int)page && e.RoutedEvent == RadioButton.CheckedEvent)
        {
            _declinedSidebarNavigation = page;
            Dispatcher.BeginInvoke(() => _declinedSidebarNavigation = null, DispatcherPriority.Input);
        }
    }
    private void Pages_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, Pages)) return;
        UpdateNavigation();
        if (App.WebUiEnabled && Pages.SelectedIndex == (int)AppPage.Settings && _services is not null)
            _ = ShowSettingsWebAsync();
    }
    private void UpdateNavigation()
    {
        if (Pages is null || BackButton is null || NavToday is null || NavSettings is null || NavAssistant is null) return;
        var page = (AppPage)Math.Max(0, Pages.SelectedIndex);
        if (page is AppPage.Today or AppPage.Recordings or AppPage.Assistant) _contextPage = page;
        BackButton.Visibility = page is AppPage.Minutes or AppPage.Transcript or AppPage.Capture ? Visibility.Visible : Visibility.Collapsed;
        var primary = page is AppPage.Minutes or AppPage.Transcript ? AppPage.Recordings : page;
        _updatingNavigation = true;
        NavToday.IsChecked = primary == AppPage.Today; NavRecordings.IsChecked = primary == AppPage.Recordings;
        NavPersons.IsChecked = primary == AppPage.Persons; NavSettings.IsChecked = primary is AppPage.Settings or AppPage.Capture;
        NavAssistant.IsChecked = primary == AppPage.Assistant;
        _updatingNavigation = false;
    }
    public void FocusSearch() { Navigate(AppPage.Recordings); RecordingSearch.Focus(); RecordingSearch.SelectAll(); }
    private void PaletteShortcut_Click(object sender, RoutedEventArgs e) => OpenCommandPalette();
    private async void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.F: if (!Detail.ReviewShortcut("search")) FocusSearch(); break;
                case Key.K: if (!e.IsRepeat) OpenCommandPalette(); break;
                case Key.D1: await OpenOverviewDateAsync(OverviewToday()); break;
                case Key.D2: Navigate(AppPage.Recordings); break;
                case Key.D3: Navigate(AppPage.Assistant); break;
                case Key.OemComma: Navigate(AppPage.Settings); break;
                case Key.O: e.Handled = true; await RunAsync(ImportFolderAsync); break;
                case Key.S:
                    e.Handled = true;
                    await RunAsync(async () =>
                    {
                        switch ((AppPage)Pages.SelectedIndex)
                        {
                            case AppPage.Minutes: await Minutes.SaveCurrentAsync(); break;
                            case AppPage.Transcript: if (!Detail.ReviewShortcut("save")) await Detail.SaveEditorAsync(); break;
                            case AppPage.Settings: await Settings.SaveCurrentAsync(); break;
                            case AppPage.Persons when !App.WebUiEnabled: await Persons.SaveNameAsync(); break;
                            default: SetStatus("当前页面没有需要保存的编辑。"); break;
                        }
                    }); break;
                default: return;
            }
            e.Handled = true;
        }
        else if (modifiers == ModifierKeys.Alt && (e.Key == Key.Left || e.SystemKey == Key.Left)) { NavigateBack(); e.Handled = true; }
        else if (e.Key == Key.Escape && ProcessingDetails.IsOpen) { QueueStatusToggle.IsChecked = false; e.Handled = true; }
        else if (e.Key == Key.Escape && RecordingSearch.IsKeyboardFocusWithin) { RecordingSearch.Clear(); Recordings.Focus(); e.Handled = true; }
        else if (e.Key == Key.Enter && Recordings.IsKeyboardFocusWithin && Pages.SelectedIndex == (int)AppPage.Recordings) { e.Handled = true; await OpenSelectedAsync(); }
    }
    // Compatibility for the original four-page smoke and public automation entry point.
    public void SelectPage(int index) => Navigate(index switch { 0 => AppPage.Recordings, 1 => AppPage.Transcript, 2 => AppPage.Persons, 3 => AppPage.Settings, _ => throw new ArgumentOutOfRangeException(nameof(index)) });
    private bool FilterRecording(object item)
    {
        if (item is not RecordingRow row) return false;
        var search = RecordingSearch?.Text.Trim() ?? "";
        if (!MatchesRecordingSearch(row, search)) return false;
        return RecordingFilter?.SelectedIndex switch
        {
            1 => row.Model.State is RecordingState.Discovered or RecordingState.WaitingStable or RecordingState.WaitingConfirmation or RecordingState.Queued
                || row.Model.State == RecordingState.Ready && CanStart(row) || row.Meeting?.Status == MinutesJobState.Queued || row.Model.State == RecordingState.Completed && row.Meeting is { Status: MinutesJobState.NotRequested },
            2 => row.HasProblem,
            3 => row.IsComplete,
            4 => row.Model.State is RecordingState.Preprocessing or RecordingState.Transcribing or RecordingState.Matching || row.Meeting?.Status is MinutesJobState.Queued or MinutesJobState.Generating,
            _ => true
        };
    }
    private void RefreshRecordingFilter()
    {
        if (Recordings?.ItemsSource is null) return;
        CollectionViewSource.GetDefaultView(Recordings.ItemsSource).Refresh();
        UpdateRecordingPresentation();
    }
    private void RecordingSearch_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    { RefreshRecordingFilter(); _recordingsWeb?.SetSearch(RecordingSearch.Text); if (Recordings?.ItemsSource is not null && RecordingSearch.IsKeyboardFocusWithin) Navigate(AppPage.Recordings); }
    private void RecordingFilter_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => ShowClassicRecordingCollection();
    private void Recordings_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => UpdateRecordingPresentation();
    private void UpdateRecordingPresentation()
    {
        if (SelectionSummary is null || Recordings is null || _services is null) return;
        var count = Recordings.SelectedItems.Count;
        SelectionSummary.Text = $"已选 {count} 项";
        SelectionSummary.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var selected = Recordings.SelectedItems.Cast<RecordingRow>().ToArray();
        var library = ClassicRecordingVisibility == RecordingVisibility.Library;
        StartButton.IsEnabled = library && !_services.IsReviewOnly && selected.Any(CanStart);
        ConfirmButton.IsEnabled = library && !_services.IsReviewOnly && selected.Any(CanConfirm);
        DetailButton.IsEnabled = library && count > 0;
        UpdateClassicRecordingActions(selected);
        var filtered = !string.IsNullOrWhiteSpace(RecordingSearch.Text) || RecordingFilter.SelectedIndex > 0;
        EmptyTitle.Text = filtered ? "没有匹配的录音" : "还没有录音";
        EmptyAction.Content = filtered ? "清除搜索与筛选" : "导入录音文件夹";
        EmptyAction.IsEnabled = filtered || !_services.IsReviewOnly;
    }
    private async void EmptyAction_Click(object sender, RoutedEventArgs e)
    { if (!string.IsNullOrWhiteSpace(RecordingSearch.Text) || RecordingFilter.SelectedIndex > 0) { RecordingSearch.Clear(); RecordingFilter.SelectedIndex = 0; } else await RunAsync(ImportFolderAsync); }
}
