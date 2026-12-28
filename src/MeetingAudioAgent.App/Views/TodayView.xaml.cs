using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Text.Json.Nodes;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using Button = System.Windows.Controls.Button;
using Panel = System.Windows.Controls.Panel;

namespace MeetingAudioAgent.App.Views;

public partial class TodayView : System.Windows.Controls.UserControl
{
    private AppServices? _services;
    private Func<Func<Task>, Task> _run = null!;
    private Func<Guid, Task> _open = null!;
    private Action _settings = null!;
    private Action? _import;
    private DayDashboard? _dashboard;
    private IReadOnlyList<DayAction> _actions = [];
    private PersonalMinutesFocus _personalFocus = PersonalMinutesFocus.Empty;
    private CancellationTokenSource? _personalFocusLoading;
    private readonly Dictionary<Guid, (Guid Version, string? PresentationVersion, IReadOnlyList<DayAction> Items)> _actionCache = [];
    private bool _showAllActions;
    private readonly Dictionary<DateOnly, double> _scrollOffsets = [];
    private DateOnly _day = DateOnly.FromDateTime(DateTime.Today);
    private long _revision;
    private long _calendarAgendaRevision;
    private bool _settingDate;
    private bool _refreshQueued;
    private bool _refreshRequested;
    private DateOnly? _renderedDay;
    private bool? _narrowLayout;
    private double _timelineShare = 6d / 11;
    private string? _paneRatioPath;
    private readonly Dictionary<string, System.Windows.Controls.Control> _focusTargets = [];
    public DateOnly Day => _day;
    internal event Action<DateOnly>? DaySelected;
    public TodayView()
    {
        InitializeComponent();
    }
    public void Connect(AppServices services, Func<Func<Task>, Task> run, Func<Guid, Task> open, Action settings, Action? import = null)
    {
        _services = services; _run = run; _open = open; _settings = settings; _import = import;
        if (!services.IsReviewOnly)
        {
            _paneRatioPath = Path.Combine(services.Paths.DataRoot, "today-pane-ratio.txt");
            LoadPaneRatio();
        }
        ImportAudio.Visibility = Visibility.Collapsed; // The shell owns the stable import action.
        EmptyImport.Visibility = import is null ? Visibility.Collapsed : Visibility.Visible;
        ImportAudio.IsEnabled = EmptyImport.IsEnabled = !services.IsReviewOnly;
        _day = CurrentDay(); _settingDate = true; SelectedDay.SelectedDate = _day.ToDateTime(TimeOnly.MinValue); _settingDate = false;
        IsVisibleChanged += async (_, _) =>
        {
            if (IsVisible)
            {
                await RefreshVisibleAsync();
                return;
            }
            _revision++;
            _refreshRequested = true;
            _personalFocusLoading?.Cancel();
            _personalFocusLoading = null;
            if (_personalFocus == PersonalMinutesFocus.Empty) return;
            _personalFocus = PersonalMinutesFocus.Empty;
            if (_dashboard is { } dashboard) RenderHighlights(dashboard, dashboard.Meetings.ToDictionary(meeting => meeting.Id));
        };
        services.Meetings.Changed += (_, _) => Dispatcher.BeginInvoke(async () =>
        {
            _refreshRequested = true;
            await RefreshVisibleAsync();
        }, System.Windows.Threading.DispatcherPriority.Background);
        if (!App.WebUiEnabled)
            services.Calendar.Changed += (_, _) => Dispatcher.BeginInvoke(async () =>
            {
                if (IsVisible) await RefreshCalendarAgendaAsync();
            }, DispatcherPriority.Background);
    }
    private async Task RefreshVisibleAsync()
    {
        if (!IsVisible || _refreshQueued || !_refreshRequested) return;
        _refreshQueued = true;
        try { do { _refreshRequested = false; await RefreshAsync(); } while (IsVisible && _refreshRequested); }
        catch (InvalidOperationException) { /* Initialization owns the first refresh. */ }
        catch (Exception ex) { UiFeedback.Show(DayNotice, "会议概览刷新未完成：" + ex.Message, StatusTone.Error); }
        finally { _refreshQueued = false; }
    }
    private DateOnly CurrentDay() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, MeetingTime.GetTimeZone(_services?.Settings.MeetingsTimeZoneId)).DateTime);
    public async Task RefreshAsync()
    {
        if (_services is not { } services) return;
        var revision = ++_revision; var day = _day;
        var dashboard = await Task.Run(() => services.Meetings.GetDayAsync(day));
        if (revision != _revision || day != _day) return;
        var actions = await ResolveDayActionsAsync(dashboard, revision);
        if (revision != _revision || day != _day) return;
        _actions = actions;
        var offset = DayScroll.VerticalOffset;
        Render(dashboard);
        if (!App.WebUiEnabled && (services.Calendar.IsOverviewEnabled || CalendarAgendaPanel.Visibility == Visibility.Visible))
            _ = RefreshCalendarAgendaAsync();
        RequestFollowUpRefresh();
        if (IsVisible && dashboard.Highlights.Count > 0 && _personalFocusLoading is null)
            _ = LoadPersonalFocusAsync(services.Profiles);
        await Dispatcher.InvokeAsync(() =>
        {
            if (revision == _revision && day == _day) DayScroll.ScrollToVerticalOffset(offset);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private async Task RefreshCalendarAgendaAsync()
    {
        if (_services is not { } services) return;
        var revision = ++_calendarAgendaRevision;
        var day = _day;
        var calendar = services.Calendar;
        if (!calendar.IsOverviewEnabled)
        {
            if (CalendarAgendaPanel.Visibility != Visibility.Collapsed)
            {
                CalendarAgendaRows.ItemsSource = null;
                CalendarAgendaPanel.Visibility = Visibility.Collapsed;
            }
            return;
        }

        var zone = MeetingTime.GetTimeZone(services.Settings.MeetingsTimeZoneId);
        var now = services.FollowUps.UtcNow;
        var agenda = await Task.Run(() => CalendarOverview.Read(calendar, day, zone, now));
        if (agenda is null || revision != _calendarAgendaRevision || day != _day || !IsVisible || !calendar.IsOverviewEnabled) return;
        CalendarAgendaRows.ItemsSource = agenda.Rows;
        CalendarAgendaEmpty.Text = agenda.Notice is not null ? "暂无可显示的日程。"
            : day == CurrentDay() ? "今天没有日程。" : "这一天没有日程。";
        CalendarAgendaEmpty.Visibility = agenda.Rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        CalendarAgendaPanel.Visibility = Visibility.Visible;
    }
    private async Task LoadPersonalFocusAsync(ProfileService profile)
    {
        var loading = _personalFocusLoading = new CancellationTokenSource();
        try
        {
            var focus = await Task.Run(() => profile.GetMinutesFocusAsync(loading.Token), loading.Token);
            if (ReferenceEquals(_personalFocusLoading, loading) && IsVisible && _dashboard is { } dashboard && _personalFocus != focus)
            {
                _personalFocus = focus;
                RenderHighlights(dashboard, dashboard.Meetings.ToDictionary(meeting => meeting.Id));
            }
        }
        catch (OperationCanceledException) when (loading.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException
            or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            if (ReferenceEquals(_personalFocusLoading, loading) && IsVisible && _dashboard is { } dashboard
                && _personalFocus != PersonalMinutesFocus.Empty)
            {
                _personalFocus = PersonalMinutesFocus.Empty;
                RenderHighlights(dashboard, dashboard.Meetings.ToDictionary(meeting => meeting.Id));
            }
        }
        finally
        {
            if (ReferenceEquals(_personalFocusLoading, loading)) _personalFocusLoading = null;
            loading.Dispose();
        }
    }
    public async Task SelectDayAsync(DateOnly day)
    {
        if (_day != day)
        {
            _showAllActions = false;
            if (CalendarAgendaPanel.Visibility == Visibility.Visible) CalendarAgendaPanel.Visibility = Visibility.Collapsed;
        }
        _scrollOffsets[_day] = DayScroll.VerticalOffset; _day = day;
        _settingDate = true; SelectedDay.SelectedDate = day.ToDateTime(TimeOnly.MinValue); _settingDate = false;
        DaySelected?.Invoke(day);
        await RefreshAsync();
        if (_day == day) DayScroll.ScrollToVerticalOffset(_scrollOffsets.GetValueOrDefault(day));
    }
    private async Task<IReadOnlyList<DayAction>> ResolveDayActionsAsync(DayDashboard dashboard, long revision)
    {
        var actions = new List<DayAction>();
        if (_services is null) return actions;
        foreach (var summary in dashboard.Meetings.Where(m => m.HasMinutes).OrderByDescending(m => m.StartUtc))
        {
            if (revision != _revision) break;
            var meetingId = summary.Id;
            if (_actionCache.TryGetValue(meetingId, out var cached) && cached.Version == summary.CurrentVersionId
                && cached.PresentationVersion == summary.MinutesPresentationVersion)
            {
                actions.AddRange(cached.Items);
                continue;
            }
            MeetingDetail detail;
            try { detail = await Task.Run(() => _services.Meetings.GetMeetingAsync(meetingId)); }
            catch (KeyNotFoundException) { continue; }
            if (detail.Source.MeetingId == meetingId && detail.CurrentVersion is { } version)
            {
                var data = ApprovedMinutesTemplate.ParseData(version.Artifact.DataJson);
                var meetingActions = new List<DayAction>();
                if (data["actions"] is JsonArray entries)
                {
                    foreach (var entry in entries.OfType<JsonObject>())
                    {
                        var task = entry["task"]?.GetValue<string>() ?? "";
                        if (string.IsNullOrWhiteSpace(task)) continue;
                        meetingActions.Add(new DayAction(meetingId, task, entry["owner"]?.GetValue<string>() ?? "", entry["due"]?.GetValue<string>() ?? ""));
                    }
                }
                _actionCache[meetingId] = (version.Id, detail.Meeting.MinutesPresentationVersion, meetingActions);
                actions.AddRange(meetingActions);
            }
        }
        return actions;
    }
    private void Render(DayDashboard dashboard)
    {
        _dashboard = dashboard;
        var focusKey = IsVisible && IsKeyboardFocusWithin && _renderedDay == dashboard.Day
            ? _focusTargets.FirstOrDefault(pair => pair.Value.IsKeyboardFocused).Key
                ?? _focusTargets.FirstOrDefault(pair => pair.Value.IsKeyboardFocusWithin).Key : null;
        var previousFocus = Keyboard.FocusedElement;
        _focusTargets.Clear(); _renderedDay = dashboard.Day;
        DayTitle.Text = _day == CurrentDay() ? "今日会议" : $"{_day:M月d日}的会议";
        var zone = dashboard.TimeZoneId is "China Standard Time" or "Asia/Shanghai" ? "北京时间" : dashboard.TimeZoneId;
        DayZone.Text = $"{_day:yyyy年M月d日} · {_day.ToString("dddd", System.Globalization.CultureInfo.GetCultureInfo("zh-CN"))} · {zone}";
        RenderDayNotice(dashboard);
        DayProgress.Estimate = dashboard.Progress;
        var meetings = dashboard.Meetings.OrderByDescending(item => item.StartUtc).ToArray();
        var unknownMeetings = dashboard.UnknownTimeMeetings;
        Timeline.Children.Clear(); foreach (var meeting in meetings) Timeline.Children.Add(MeetingItem(meeting, dashboard.TimeZoneId, false));
        UnknownMeetings.Children.Clear(); foreach (var meeting in unknownMeetings) UnknownMeetings.Children.Add(MeetingItem(meeting, dashboard.TimeZoneId, true));
        DayEmptyPanel.Visibility = meetings.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        DayEmptyPipAvatar.Visibility = _day == CurrentDay() && unknownMeetings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyImport.Visibility = _import is not null ? Visibility.Visible : Visibility.Collapsed;
        UnknownSection.Visibility = dashboard.UnknownTimeMeetings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var meetingsById = dashboard.Meetings.ToDictionary(meeting => meeting.Id);
        RenderHighlights(dashboard, meetingsById);
        Actions.Children.Clear();
        foreach (var meetingActions in _actions.Take(_showAllActions ? int.MaxValue : 5).GroupBy(action => action.MeetingId))
        {
            var group = AddSummaryGroup(Actions, [meetingActions.Key], meetingsById, "action");
            foreach (var action in meetingActions)
            {
                var context = string.Join(" · ", new[]
                {
                    action.Owner.Length > 0 ? "负责人：" + action.Owner : "",
                    action.Due.Length > 0 ? "期限：" + action.Due : ""
                }.Where(value => value.Length > 0));
                group.Children.Add(SummaryBullet(action.Task, context));
            }
        }
        ShowAllActions.Visibility = _actions.Count > 5 ? Visibility.Visible : Visibility.Collapsed;
        ShowAllActions.Content = _showAllActions ? "收起事项" : "显示全部事项";
        if (focusKey is not null && _focusTargets.TryGetValue(focusKey, out var target) && IsVisible)
        {
            // Reattach the same semantic target while this render still owns the original focus.
            // Never activate the window or move focus from another page/date.
            UpdateLayout();
            if (Keyboard.FocusedElement is null || ReferenceEquals(Keyboard.FocusedElement, previousFocus))
            {
                if (target is Expander expander
                    && expander.Template?.FindName("HeaderSite", expander) is System.Windows.Controls.Primitives.ToggleButton header)
                    header.Focus();
                else target.Focus();
            }
        }
    }

    private void RenderHighlights(DayDashboard dashboard, IReadOnlyDictionary<Guid, MeetingSummary> meetings)
    {
        var focused = IsVisible && Highlights.IsKeyboardFocusWithin
            ? _focusTargets.FirstOrDefault(pair => pair.Key.StartsWith("highlight:", StringComparison.Ordinal)
                && pair.Value.IsKeyboardFocusWithin) : default;
        foreach (var key in _focusTargets.Keys.Where(key => key.StartsWith("highlight:", StringComparison.Ordinal)).ToArray())
            _focusTargets.Remove(key);
        Highlights.Children.Clear();
        StackPanel? group = null;
        Guid[] sources = [];
        foreach (var (point, relevant) in dashboard.Highlights
            .Select(point => (Point: point, Relevant: _personalFocus.MatchesWork(point.Text))).OrderByDescending(item => item.Relevant))
        {
            var ids = point.MeetingIds.Distinct().Order().ToArray();
            if (group is null || !ids.SequenceEqual(sources))
            {
                sources = ids;
                group = AddSummaryGroup(Highlights, point.MeetingIds.Distinct().ToArray(), meetings, "highlight:" + point.Id);
            }
            group.Children.Add(SummaryBullet(point.Text, relevant ? "与我的职责相关" : null));
        }
        if (focused.Key is null) return;
        var restored = _focusTargets.GetValueOrDefault(focused.Key);
        if (restored is null && focused.Value.Tag is Guid meeting)
            restored = _focusTargets.FirstOrDefault(pair => pair.Key.StartsWith("highlight:", StringComparison.Ordinal)
                && pair.Value.Tag is Guid id && id == meeting).Value;
        restored?.Focus();
    }

    private StackPanel AddSummaryGroup(Panel section, IReadOnlyList<Guid> sourceIds,
        IReadOnlyDictionary<Guid, MeetingSummary> meetings, string key)
    {
        var group = new StackPanel();
        if (section.Children.Count > 0) group.Children.Add(new Separator { Margin = new Thickness(0, 6, 0, 6) });
        foreach (var id in sourceIds)
        {
            var title = meetings.GetValueOrDefault(id)?.Title;
            var button = SummaryButton(title is null ? "查看来源会议" : "来源 · " + title, $"{key}:source:{id:N}");
            button.Tag = id;
            if (title is not null)
            {
                button.ToolTip = Text(title, caption: true);
                System.Windows.Automation.AutomationProperties.SetName(button, "查看来源会议：" + title);
            }
            button.Click += async (_, _) => await _run(() => _open(id));
            group.Children.Add(button);
        }
        var entries = new StackPanel { Margin = new Thickness(6, 4, 0, 0) };
        group.Children.Add(entries);
        section.Children.Add(group);
        return entries;
    }

    private Grid SummaryBullet(string value, string? context = null)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var bullet = Text("•", caption: true);
        bullet.Margin = new Thickness(0);
        row.Children.Add(bullet);
        var body = new StackPanel();
        Grid.SetColumn(body, 1);
        var text = Text(value);
        text.Margin = new Thickness(0);
        body.Children.Add(text);
        if (!string.IsNullOrWhiteSpace(context))
        {
            var details = Text(context, caption: true);
            details.Margin = new Thickness(0, 2, 0, 0);
            body.Children.Add(details);
        }
        row.Children.Add(body);
        return row;
    }

    private Button SummaryButton(string label, string key)
    {
        var button = new Button { Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis } };
        button.SetResourceReference(StyleProperty, "DaySourceButton");
        _focusTargets[key] = button;
        return button;
    }

    private FrameworkElement MeetingItem(MeetingSummary meeting, string zoneId, bool unknown)
    {
        var group = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var time = meeting.StartUtc is { } start ? TimeZoneInfo.ConvertTime(start, MeetingTime.GetTimeZone(zoneId)).ToString("HH:mm") : "待确认";
        var timeStack = new StackPanel { Margin = new Thickness(0, 2, 10, 0) };
        timeStack.Children.Add(new TextBlock { Text = time, FontSize = 15, FontWeight = FontWeights.SemiBold });
        if (meeting.EndUtc is { } end) timeStack.Children.Add(Text(TimeZoneInfo.ConvertTime(end, MeetingTime.GetTimeZone(zoneId)).ToString("HH:mm"), caption: true));
        content.Children.Add(timeStack);
        var body = new StackPanel(); Grid.SetColumn(body, 1); content.Children.Add(body);
        var heading = new TextBlock { Text = meeting.Title, TextWrapping = TextWrapping.Wrap, FontSize = 16, FontWeight = FontWeights.SemiBold, LineHeight = 25 };
        if (meeting.SourceLabel is { } source)
        {
            var label = new TextBlock { Text = source, FontSize = 13, FontWeight = FontWeights.Normal };
            label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Secondary");
            var tag = new Border { Child = label, Padding = new Thickness(7, 1, 7, 1), Margin = new Thickness(8, 0, 0, 0), CornerRadius = new CornerRadius(6) };
            tag.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Hover");
            heading.Inlines.Add(new System.Windows.Documents.InlineUIContainer(tag) { BaselineAlignment = BaselineAlignment.Center });
        }
        body.Children.Add(heading);
        body.Children.Add(Text(MinutesStateText(meeting), caption: true));
        if (meeting.ShortSummary is { Length: > 0 } summary) body.Children.Add(Text(summary));
        if (meeting.ProcessingStage is { Length: > 0 } stage && meeting.Status == MinutesJobState.Generating) body.Children.Add(Text(stage, caption: true));
        if (meeting.Progress is { } progress)
            body.Children.Add(new EstimatedProgressView { Estimate = progress, Margin = new Thickness(0, 6, 0, 4) });
        if (unknown && meeting.TimeCandidate is { Length: > 0 } candidate) body.Children.Add(Text(candidate, caption: true));
        var open = OpenButton(meeting.Title, meeting.Id, $"meeting:{meeting.Id:N}");
        open.Content = content; open.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch; open.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch;
        open.Padding = new Thickness(12); open.MaxWidth = double.PositiveInfinity;
        open.SetValue(System.Windows.Automation.AutomationProperties.NameProperty,
            $"打开会议：{time}，{meeting.Title}，{(meeting.SourceLabel is { } sourceLabel ? sourceLabel + "，" : "")}{MinutesStateText(meeting)}");
        group.Children.Add(open);
        if (meeting.Error is { Length: > 0 } error)
        {
            var details = new Expander { Header = "查看处理问题", Margin = new Thickness(86, 2, 0, 6), Content = Text(error, caption: true) };
            _focusTargets[$"error:{meeting.Id:N}"] = details; group.Children.Add(details);
        }
        if (unknown)
        {
            var confirm = OpenButton("补充会议时间", meeting.Id, $"metadata:{meeting.Id:N}");
            confirm.Margin = new Thickness(86, 0, 0, 4); group.Children.Add(confirm);
        }
        group.Children.Add(new Separator { Margin = new Thickness(86, 8, 0, 0) });
        return group;
    }
    public static string MinutesStateText(MeetingSummary meeting) => (meeting.Status switch
    { MinutesJobState.NotRequested when meeting.PreviousService is not null => "原配置 · 待核对", MinutesJobState.NotRequested => "尚未整理", MinutesJobState.Queued => "等待整理", MinutesJobState.Generating => "正在整理", MinutesJobState.Completed when meeting.IsProvisionalMinutes => "分段稿 · 待核对", MinutesJobState.Completed => "整理完成", MinutesJobState.Failed => "整理失败", MinutesJobState.Uncertain => "结果不确定", _ => "尚未整理" })
        + (meeting.HasMinutes && meeting.Status != MinutesJobState.Completed ? meeting.IsProvisionalMinutes ? " · 已保留分段稿" : " · 已保留上次纪要" : "")
        + (meeting.IsManuallyEdited ? " · 人工修订" : "") + (meeting.IsPartialMinutes ? " · 部分转写纪要" : "");
    private TextBlock Text(string value, bool caption = false)
    {
        var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, LineHeight = 23, Margin = new Thickness(0, 5, 0, 0) };
        if (caption) text.SetResourceReference(StyleProperty, "Hint"); return text;
    }
    private Button ActionButton(string label, string key)
    {
        var button = new Button { Content = Text(label), HorizontalAlignment = System.Windows.HorizontalAlignment.Left, HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left, Margin = new Thickness(0, 3, 0, 0), MaxWidth = 720 };
        button.SetResourceReference(StyleProperty, "Quiet");
        _focusTargets[key] = button; return button;
    }
    private Button OpenButton(string label, Guid id, string key)
    {
        var button = ActionButton(label, key);
        button.Click += async (_, _) => await _run(() => _open(id)); return button;
    }
    private void View_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DayLayout is null) return;
        var narrow = ActualWidth < 940;
        if (_narrowLayout == narrow) return;
        _narrowLayout = narrow;
        TimelineColumn.MinWidth = narrow ? 0 : 280;
        SummaryColumn.MinWidth = narrow ? 0 : 360;
        DayGap.Width = narrow ? new GridLength(0) : new GridLength(24);
        SummaryDivider.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumn(DaySummaryPanel, narrow ? 0 : 2); Grid.SetRow(DaySummaryPanel, narrow ? 1 : 0);
        DaySummaryPanel.Margin = new Thickness(0, narrow ? 28 : 0, 0, 0);
        if (narrow)
        {
            TimelineColumn.Width = new GridLength(1, GridUnitType.Star);
            SummaryColumn.Width = new GridLength(0);
            return;
        }
        ApplyPaneRatio();
    }

    private void ApplyPaneRatio()
    {
        TimelineColumn.Width = new GridLength(_timelineShare, GridUnitType.Star);
        SummaryColumn.Width = new GridLength(1 - _timelineShare, GridUnitType.Star);
    }

    private void LoadPaneRatio()
    {
        try
        {
            if (_paneRatioPath is null || !File.Exists(_paneRatioPath)
                || !double.TryParse(File.ReadAllText(_paneRatioPath), NumberStyles.Float, CultureInfo.InvariantCulture, out var ratio)
                || ratio is not (> 0 and < 1)) return;
            _timelineShare = ratio;
            if (_narrowLayout == false) ApplyPaneRatio();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void SummaryDivider_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (!e.Canceled) StorePaneRatio();
    }

    private void SummaryDivider_KeyUp(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right) StorePaneRatio();
    }

    private void StorePaneRatio()
    {
        if (_narrowLayout != false) return;
        var timeline = TimelineColumn.Width.Value;
        var ratio = timeline / (timeline + SummaryColumn.Width.Value);
        if (ratio is not (> 0 and < 1) || Math.Abs(ratio - _timelineShare) < 0.0001) return;
        _timelineShare = ratio;
        if (_paneRatioPath is null) return;
        try { AtomicFile.WriteAllText(_paneRatioPath, ratio.ToString("R", CultureInfo.InvariantCulture)); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    private void RenderDayNotice(DayDashboard dashboard)
    {
        var missingService = _services is { IsReviewOnly: false } services && (string.IsNullOrWhiteSpace(services.Settings.TextApiBaseUrl)
            || string.IsNullOrWhiteSpace(services.Settings.TextApiModel) || !services.SettingsService.HasTextApiKey);
        var failed = dashboard.CanRetryDay;
        var status = dashboard.Review is not null ? "当日重点待核对" : dashboard.Status switch
        {
            MinutesJobState.Queued => "当日重点已排队",
            MinutesJobState.Generating => "正在整理当日重点",
            MinutesJobState.Uncertain => "当日重点结果待核对",
            MinutesJobState.Failed => "当日重点更新失败",
            _ => ""
        };
        ConfigureService.Visibility = missingService ? Visibility.Visible : Visibility.Collapsed;
        RetryDay.Visibility = failed && !missingService && _services is { IsReviewOnly: false }
            && dashboard.Meetings.Any(meeting => meeting.HasMinutes) ? Visibility.Visible : Visibility.Collapsed;
        UiFeedback.Show(DayNotice, status, failed ? StatusTone.Warning : StatusTone.Info, announce: false);
        DayNotice.ToolTip = failed ? dashboard.DayError : null;
        RetryDay.Content = dashboard.Review is not null ? "核对后重新整理" : "重试当日重点";
        RetryDay.ToolTip = DayNotice.ToolTip;
    }

    private async void Previous_Click(object sender, RoutedEventArgs e) => await _run(() => SelectDayAsync(_day.AddDays(-1)));
    private async void Next_Click(object sender, RoutedEventArgs e) => await _run(() => SelectDayAsync(_day.AddDays(1)));
    private async void Today_Click(object sender, RoutedEventArgs e) => await _run(() => SelectDayAsync(CurrentDay()));
    private async void SelectedDay_Changed(object? sender, SelectionChangedEventArgs e) { if (!_settingDate && _services is not null && SelectedDay.SelectedDate is { } date) await _run(() => SelectDayAsync(DateOnly.FromDateTime(date))); }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await _run(RefreshAsync);
    private async void RetryDay_Click(object sender, RoutedEventArgs e) => await _run(async () =>
    {
        if (_services is null || _services.IsReviewOnly || _dashboard?.CanRetryDay != true) return;
        var day = _day;
        var current = await _services.Meetings.GetDayAsync(day);
        await RetryDayFromDashboardAsync(this, _services.Meetings, current, () => day == _day);
        await RefreshAsync();
    });

    internal static async Task RetryDayFromDashboardAsync(DependencyObject owner, MeetingMinutesCoordinator meetings,
        DayDashboard current, Func<bool> stillSelected)
    {
        if (!current.CanRetryDay || !stillSelected()) return;
        if (current.Review is { } review)
        {
            var details = (review.Uncertain ? "前一次请求可能已被处理，请先核对用量。\n" : "")
                + $"请核对设置中的当前账号和文字服务 {review.Destination}。\n"
                + $"将发送 {current.Day:yyyy-MM-dd} 的有效会议纪要，独立整理当日重点，可能再次产生费用。不会发送音频。";
            if (!await DangerConfirmationDialog.ConfirmAsync(owner, "核对文字服务", details, "重新整理", danger: false)
                || !stillSelected()) return;
            await meetings.QueueReviewedDayAsync(current.Day, review.ReviewKey);
            return;
        }
        if (current.Status == MinutesJobState.Uncertain && !await DangerConfirmationDialog.ConfirmAsync(owner, "重试当日重点",
            "前一次当日重点可能已被服务处理。再次发送可能产生重复费用，是否继续？", "重试", danger: false)) return;
        if (stillSelected()) await meetings.RetryDisplayedDayAsync(current);
    }

    private void ShowAllActions_Click(object sender, RoutedEventArgs e) { _showAllActions = !_showAllActions; if (_dashboard is not null) Render(_dashboard); }
    private void Import_Click(object sender, RoutedEventArgs e) { if (_services?.IsReviewOnly != true) _import?.Invoke(); }
    private void Settings_Click(object sender, RoutedEventArgs e) => _settings();
    private sealed record DayAction(Guid MeetingId, string Task, string Owner, string Due);
}
