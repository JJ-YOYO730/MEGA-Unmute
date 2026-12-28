using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Controls;
using System.Windows.Threading;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using Microsoft.Win32;

namespace MeetingAudioAgent.App.Views;

/// <summary>Callbacks the web 今日概览 needs from the main window.</summary>
internal sealed record TodayWebNavigation(Func<Guid, Task> OpenMeeting, Func<Guid, Task> OpenTranscript,
    Func<IReadOnlyCollection<Guid>, Task<bool>> RetryFailedRecordings, Action OpenFollowUps, Action OpenCapture,
    Action OpenSettings, Action OpenCalendarSettings, Func<Task> FollowUpsChanged, Func<string, Task> OpenCompanion, Func<Guid, string, Task> OpenEvidence,
    Func<CaptureStatus?> CurrentCapture, Action<string?, string?> BatchStatus);

internal sealed record CompanionNowRow(string Id, string Title, string Summary, bool IsUnread,
    [property: JsonIgnore] PipPose Pose, string PipTime)
{
    public string Avatar => PipAvatar.WebPath(Pose, PipAvatar.CompactSize);
}

/// <summary>
/// The web 今日概览. Builds one state object from existing services, pushes it to the page when anything
/// changes (coalesced), and carries out the page's actions through the same services as the native views.
/// </summary>
internal sealed class TodayWebPage : IDisposable
{
    private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");
    private readonly AppServices _services;
    private readonly TodayWebNavigation _nav;
    private readonly Grid _host;
    private readonly System.Windows.Window? _owner;
    private bool _startRequested;
    private bool Active => !_disposed && _host.IsVisible && _owner?.WindowState != System.Windows.WindowState.Minimized;
    private readonly WebSurface _surface;
    internal Microsoft.Web.WebView2.Core.CoreWebView2Environment? BrowserEnvironment => _surface.BrowserEnvironment;
    private readonly DispatcherTimer _debounce;
    private readonly DispatcherTimer _minute;
    private readonly string _readMinutesPath;
    private readonly List<Guid> _readMinutes;
    private (Guid MeetingId, Guid Version)? _readyNotice;
    private static readonly TimeSpan ReadyLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DigestFeedbackLifetime = TimeSpan.FromSeconds(5);
    private readonly TodayDaySelection _selection;
    private long _daySelection;
    private bool _showDailyOverview;
    private bool _dirty = true;
    private bool _pushing;
    private bool _disposed;
    private FollowUpSettings? _followSettings;
    private FollowUpCenter? _center;
    private DateTimeOffset _centerAt;
    private DateOnly? _reconciledDay;
    private bool _centerStale = true;
    private bool _meetingsChanged;
    private IReadOnlyList<CompanionNowRow> _companionCards = [];
    private CancellationTokenSource? _legacyBatch;
    private (DateTime At, long? Tokens) _meetingTokens;
    private static readonly string[] Fillers = ["我觉得", "那个", "就是说", "然后", "其实", "对对对", "反正", "基本上", "怎么说呢", "这个"];

    /// <summary>The user's own filler words this week (self-identified lines only, computed locally).</summary>
    private static bool InWeek(DateTimeOffset? start, DateOnly first, DateOnly last) =>
        start is { } at && DateOnly.FromDateTime(at.LocalDateTime) is var day && day >= first && day <= last;

    private async Task<object[]> CatchphrasesAsync(DateOnly start, DateOnly end)
    {
        try
        {
            var center = await _services.FollowUps.ReadStoredCenterAsync();
            if (center.Settings.SelfPersonId is not { } self) return [];
            var me = (await _services.Voice.GetPersonsAsync(CancellationToken.None)).FirstOrDefault(person => person.Id == self)?.Name;
            if (string.IsNullOrWhiteSpace(me)) return [];
            var counts = Fillers.ToDictionary(word => word, _ => 0);
            foreach (var summary in await _services.Meetings.GetMeetingSummariesAsync())
            {
                if (summary.StartUtc is not { } at) continue;
                var day = DateOnly.FromDateTime(at.ToLocalTime().DateTime);
                if (day < start || day > end) continue;
                var detail = await _services.Meetings.GetMeetingAsync(summary.Id);
                foreach (var line in detail.Source.Lines.Where(line => line.Speaker == me))
                    foreach (var word in Fillers)
                        for (var i = line.Text.IndexOf(word, StringComparison.Ordinal); i >= 0; i = line.Text.IndexOf(word, i + word.Length, StringComparison.Ordinal))
                            counts[word]++;
            }
            return counts.Where(pair => pair.Value >= 5).OrderByDescending(pair => pair.Value).Take(3)
                .Select(pair => (object)new { word = pair.Key, count = pair.Value }).ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return []; }
    }

    /// <summary>Small seasonal accessory for Pip; lunar dates via the built-in Chinese calendar.</summary>
    internal static string? Holiday(DateTime day)
    {
        if (day is { Month: 1, Day: 1 }) return "newyear";
        if (day.Month == 10 && day.Day <= 7) return "national";
        try
        {
            var lunar = new ChineseLunisolarCalendar();
            int month = lunar.GetMonth(day), leap = lunar.GetLeapMonth(lunar.GetYear(day)), date = lunar.GetDayOfMonth(day);
            if (leap > 0 && month >= leap) month--;
            if (month == 1 && date <= 7) return "spring";
            if (month == 8 && date == 15) return "midautumn";
        }
        catch (ArgumentOutOfRangeException) { }
        return null;
    }

    /// <summary>Average total tokens of past whole-meeting minutes requests, used to estimate a batch.</summary>
    private long? AverageMeetingTokens()
    {
        if (DateTime.UtcNow - _meetingTokens.At < TimeSpan.FromMinutes(5)) return _meetingTokens.Tokens;
        long? tokens = null;
        try
        {
            if (_services.Usage.GetReport().Text.TryGetValue(MeetingAudioAgent.Core.TextProcessing.TextUsagePurpose.MeetingWhole, out var whole)
                && whole.TotalTokens is { } total && whole.ReportedResponses > 0)
                tokens = total / whole.ReportedResponses;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { }
        _meetingTokens = (DateTime.UtcNow, tokens);
        return tokens;
    }

    public event EventHandler? Unavailable;
    internal event Action<DateOnly>? DaySelected;
    internal DateOnly Day => _selection.Day;
    private DateOnly? _pendingWeek;

    internal void OpenWeeklyReview(DateOnly week)
    {
        // The latest explicit navigation wins, including a Pip action that wakes a
        // window whose overview has not yet created its browser.
        _showDailyOverview = false;
        _pendingWeek = week;
        OpenPendingWeek();
    }

    private void OpenPendingWeek()
    {
        if (!IsShown || _pendingWeek is not { } week) return;
        _pendingWeek = null;
        _surface.Push("weekly-open", week);
    }

    internal void SelectDay(DateOnly day, bool openOverview = false)
    {
        _selection.Select(day, CurrentDay());
        _daySelection++;
        DaySelected?.Invoke(day);
        if (openOverview) _pendingWeek = null;
        _showDailyOverview |= openOverview;
        RequestRefresh(immediate: true);
    }

    private static object ReviewFact(WeeklyReviewFact fact) => new
    {
        fact.Text, fact.Count,
        sources = fact.Evidence.Where(item => !item.SourceMeetingDeleted).Select(item => new
        {
            item.MeetingId, item.MeetingTitle,
            lineId = item.SourceAvailable ? item.UtteranceId.ToString("N") : null,
            quote = item.SourceAvailable ? item.OriginalText : null
        }).ToArray()
    };

    public TodayWebPage(Grid host, AppServices services, TodayWebNavigation nav)
    {
        _host = host; _services = services; _nav = nav;
        _owner = System.Windows.Window.GetWindow(host);
        _selection = new TodayDaySelection(CurrentDay());
        _readMinutesPath = Path.Combine(services.Paths.DataRoot, "today-read-minutes.json");
        _readMinutes = ReadMinutes(_readMinutesPath);
        _surface = new WebSurface(host, Path.Combine(services.Paths.CacheDirectory, "web-ui"), "today.html", HandleAsync);
        _surface.PageReady += (_, _) =>
        {
            ObserveDay();
            _surface.Push("companion-now", _companionCards);
            OpenPendingWeek();
            RequestRefresh(immediate: true);
        };
        _surface.Failed += (_, _) => Unavailable?.Invoke(this, EventArgs.Empty);
        _debounce = new DispatcherTimer(DispatcherPriority.Background, host.Dispatcher) { Interval = TimeSpan.FromMilliseconds(350) };
        _debounce.Tick += async (_, _) => { _debounce.Stop(); await PushAsync(); };
        _minute = new DispatcherTimer(DispatcherPriority.Background, host.Dispatcher) { Interval = TimeSpan.FromMinutes(1) };
        _minute.Tick += (_, _) => { ObserveDay(); RequestRefresh(); };
        host.IsVisibleChanged += OnVisibilityChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        if (_owner is not null) _owner.StateChanged += OnOwnerStateChanged;
        if (Active) _minute.Start();
        services.Meetings.Changed += OnMeetingsChanged;
        services.Calendar.Changed += OnChanged;
        services.Engine.StateChanged += OnChanged;
        if (services.Capture is { } capture) capture.Changed += OnChanged;
    }

    public string? FailureReason => _surface.FailureReason;
    public Task StartAsync()
    {
        _startRequested = true;
        // A background launch still monitors and records normally. Only construct the
        // overview browser when the user can see it. Once created, preserve its state.
        return Active ? _surface.StartAsync() : Task.CompletedTask;
    }
    public void Focus() => _surface.Focus();
    internal Task CaptureAsync(string path) => _surface.CaptureAsync(path);
    internal Task<string> EvalAsync(string script) => _surface.EvalAsync(script);
    internal Task PressControlKAsync() => _surface.PressControlKAsync();
    internal bool IsShown => Active && _surface.IsReady;

    private void OnOwnerStateChanged(object? sender, EventArgs e) => UpdateVisibility();
    private void OnVisibilityChanged(object sender, System.Windows.DependencyPropertyChangedEventArgs e) => UpdateVisibility();

    private void UpdateVisibility()
    {
        if (!Active)
        {
            _minute.Stop();
            _debounce.Stop();
            _dirty = true;
            return;
        }
        _minute.Start();
        if (_startRequested && !_surface.IsReady) _ = _surface.StartAsync();
        if (_surface.IsReady) _surface.Push("companion-now", _companionCards);
        OpenPendingWeek();
        if (ObserveDay() || _dirty) RequestRefresh(immediate: true);
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume && !_host.Dispatcher.HasShutdownStarted)
            _host.Dispatcher.BeginInvoke(() =>
            {
                if (!_disposed && ObserveDay()) RequestRefresh(immediate: true);
            });
    }

    private void OnChanged(object? sender, EventArgs e) => _host.Dispatcher.BeginInvoke(() => RequestRefresh());
    private void OnMeetingsChanged(object? sender, EventArgs e) { _meetingsChanged = true; OnChanged(sender, e); }
    /// <summary>Follow-ups changed elsewhere (e.g. 我的跟进); reload them on the next push.</summary>
    public void FollowUpsChanged() { _centerStale = true; RequestRefresh(); }

    public void CompanionCardsChanged(IReadOnlyList<CompanionNowRow> cards)
    {
        _companionCards = cards;
        if (IsShown) _surface.Push("companion-now", cards);
    }

    private bool ObserveDay()
    {
        var previousDay = Day;
        if (!_selection.Observe(CurrentDay())) return false;
        _daySelection++;
        if (Day != previousDay) DaySelected?.Invoke(Day);
        return true;
    }

    public void RequestRefresh(bool immediate = false)
    {
        _dirty = true;
        if (!IsShown) return;
        if (immediate) { _debounce.Stop(); _ = PushAsync(); }
        else if (!_debounce.IsEnabled) _debounce.Start();
    }

    private async Task PushAsync()
    {
        if (!IsShown) { _dirty = true; return; }
        if (_pushing) { _debounce.Start(); return; }
        _pushing = true;
        var selection = _daySelection;
        try
        {
            _dirty = false;
            var state = await BuildAsync();
            if (!IsShown) { _dirty = true; return; }
            if (selection != _daySelection) return;
            _surface.Push("today", state);
            if (_showDailyOverview)
            {
                _showDailyOverview = false;
                _surface.Push("daily-open", new { });
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _surface.Log("today state failed: " + error);
            if (selection == _daySelection)
                _surface.Push("list-error", new { text = "概览刷新未完成：" + error.Message, tone = "error" });
        }
        finally { _pushing = false; }
    }

    private DateOnly CurrentDay() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, Zone).DateTime);
    private TimeZoneInfo Zone => MeetingTime.GetTimeZone(_services.Settings.MeetingsTimeZoneId);

    /* ===================== state ===================== */

    private async Task<object> BuildAsync()
    {
        var services = _services;
        var day = Day;
        var isToday = day == CurrentDay();
        var (dashboard, recordings, center) = await Task.Run(async () =>
        {
            var d = await services.Meetings.GetDayAsync(day);
            var titleZone = MeetingTime.GetTimeZone(d.TimeZoneId);
            d = d with
            {
                Meetings = d.Meetings.Select(m => MeetingDisplayTitles.Show(m, titleZone, services.Paths)).ToArray(),
                UnknownTimeMeetings = d.UnknownTimeMeetings.Select(m => MeetingDisplayTitles.Show(m, titleZone, services.Paths)).ToArray()
            };
            var r = await services.Engine.GetRecordingsAsync();
            var c = _center;
            try
            {
                var today = CurrentDay();
                if (c is null || _meetingsChanged || _reconciledDay != today)
                {
                    _meetingsChanged = false;
                    _centerStale = false;
                    try { c = await services.FollowUps.GetCenterAsync(); }
                    catch { _meetingsChanged = true; throw; }
                    _centerAt = DateTimeOffset.UtcNow;
                    _reconciledDay = today;
                }
                else if (_centerStale || DateTimeOffset.UtcNow - _centerAt > TimeSpan.FromMinutes(1))
                {
                    // Advance due times and badges without rebuilding evidence for all meetings.
                    _centerStale = false;
                    c = await services.FollowUps.ReadStoredCenterAsync();
                    _centerAt = DateTimeOffset.UtcNow;
                }
            }
            catch (Exception error) when (error is InvalidOperationException or IOException) { }
            return (d, r, c);
        });
        _center = center;
        if (center is not null) _followSettings = center.Settings;
        var zone = MeetingTime.GetTimeZone(dashboard.TimeZoneId);
        var now = services.FollowUps.UtcNow;
        var byRecording = recordings.ToDictionary(r => r.Id);
        var meetings = dashboard.Meetings.OrderByDescending(m => m.StartUtc).ToArray();
        var personal = isToday && center?.Settings.SelfPersonId is { } person
            ? await BuildPipActivityAsync(meetings, center, person, now) : null;
        var capture = isToday ? _nav.CurrentCapture() : null;
        var hasTextService = !string.IsNullOrWhiteSpace(services.Settings.TextApiBaseUrl)
            && !string.IsNullOrWhiteSpace(services.Settings.TextApiModel) && services.SettingsService.HasTextApiKey;
        var missingService = !services.IsReviewOnly && !hasTextService;
        var canRetry = hasTextService && !services.IsReviewOnly && dashboard.Meetings.Any(m => m.HasMinutes)
            && dashboard.CanRetryDay;
        var successMs = dashboard.Status == MinutesJobState.Completed && !dashboard.IsUpdatePending
            ? RemainingMilliseconds(dashboard.HighlightsUpdatedAt, now, DigestFeedbackLifetime) : 0;
        var agenda = services.Calendar.IsOverviewEnabled
            ? await Task.Run(() => CalendarOverview.Read(services.Calendar, day, zone, now)) : null;

        return new
        {
            readOnly = services.IsReviewOnly,
            day = new
            {
                key = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                date = day.ToString("MM.dd", CultureInfo.InvariantCulture),
                weekday = day.ToString("dddd · yyyy", Chinese),
                isToday,
                missingService,
                notice = missingService ? null : DayNotice(dashboard),
                status = dashboard.Status.ToString(),
                canRetry,
                requiresReview = dashboard.Review is not null,
                successMs,
                highlightsUpdatedAt = dashboard.HighlightsUpdatedAt,
                legacy = hasTextService ? LegacyMeetings(dashboard) : Array.Empty<Guid>(),
                canReorganize = !missingService && !services.IsReviewOnly && _legacyBatch is null,
                meetingTokens = hasTextService ? AverageMeetingTokens() : null,
                holiday = isToday ? Holiday(DateTime.Today) : null
            },
            live = Live(isToday, meetings, byRecording, capture, now),
            recording = capture is { IsRecording: true } ? new { title = capture.Title ?? "会议录音", startedAt = capture.StartedAt,
                start = capture.StartedAt is { } at ? TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm") : "现在" } : null,
            personal,
            follow = Follow(center),
            meetings = TodayTimelineRow.Collapse(meetings, byRecording)
                .Select(row => Meeting(row.Meeting, zone, byRecording.GetValueOrDefault(row.Meeting.Id), row.SegmentCount, row.Children))
                .Concat(dashboard.UnknownTimeMeetings.Select(m => Meeting(m, zone, byRecording.GetValueOrDefault(m.Id)))).ToArray(),
            highlights = dashboard.Highlights.Select(point =>
            {
                var source = point.MeetingIds.Select(id => dashboard.Meetings.FirstOrDefault(m => m.Id == id)).FirstOrDefault(m => m is not null);
                return new { text = point.Text, meetingId = source?.Id, source = source?.Title };
            }).ToArray(),
            agenda,
            issues = Issues(dashboard),
            dates = Dates()
        };
    }

    private async Task<object?> BuildPipActivityAsync(MeetingSummary[] meetings, FollowUpCenter center, Guid person, DateTimeOffset now)
    {
        var zone = MeetingTime.GetTimeZone(center.Settings.TimeZoneId);
        var local = TimeZoneInfo.ConvertTime(now, zone).Date;
        var monday = local.AddDays(-(((int)local.DayOfWeek + 6) % 7));
        var dated = center.Tasks.Where(t => t.SelfPersonId == person && t.Direction == FollowUpDirection.Promised
            && t.State is FollowUpTaskState.Open or FollowUpTaskState.Completed or FollowUpTaskState.Archived)
            .Select(t => (t.State, At: t.Evidence.FirstOrDefault()?.SpokenAt ?? t.Evidence.FirstOrDefault()?.MeetingStartUtc)).ToArray();
        var week = dated.Where(p => p.At is { } at && at <= now && TimeZoneInfo.ConvertTime(at, zone).Date >= monday).ToArray();
        if (dated.All(p => p.At.HasValue) && week.Length > 0 && week.All(p => p.State != FollowUpTaskState.Archived))
            return new { total = week.Length, completed = week.Count(p => p.State == FollowUpTaskState.Completed) };
        var latest = meetings.FirstOrDefault(item => item.IsComplete && item.EndUtc <= now)
            ?? (await Task.Run(() => _services.Meetings.GetMeetingSummariesAsync())).Where(item => item.IsComplete && item.EndUtc <= now).MaxBy(item => item.EndUtc);
        var share = latest is null ? null : await _services.FollowUps.ReadSpeechShareAsync(latest, person);
        return share is null ? null : new { share = share.Percent, confirmedSpeechMs = share.ConfirmedSpeechMs,
            meetingId = latest!.Id, meetingTitle = latest.Title };
    }

    private static string? DayNotice(DayDashboard d) => d.Review is not null ? d.DayError : d.Status switch
    {
        MinutesJobState.Queued => "当日重点已加入队列。",
        MinutesJobState.Generating => "正在整理当日重点，可继续查看会议。",
        MinutesJobState.Failed => "当日重点整理失败。" + d.DayError,
        MinutesJobState.Uncertain => "当日重点的处理结果尚未确定。" + d.DayError,
        _ when d.IsUpdatePending => "有新纪要或内容已修改，当日重点将在后台更新。",
        _ => null
    };

    private static int RemainingMilliseconds(DateTimeOffset? created, DateTimeOffset now, TimeSpan lifetime)
    {
        if (created is not { } time || time > now || now - time >= lifetime) return 0;
        return (int)Math.Ceiling((lifetime - (now - time)).TotalMilliseconds);
    }

    private static List<Guid> ReadMinutes(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<List<Guid>>(File.ReadAllText(path)) ?? [] : []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private void RememberReadMinutes(Guid version)
    {
        if (_readMinutes.Contains(version)) return;
        _readMinutes.Add(version);
        if (_readMinutes.Count > 128) _readMinutes.RemoveAt(0);
        if (_services.IsReviewOnly) return;
        try { AtomicFile.WriteAllText(_readMinutesPath, JsonSerializer.Serialize(_readMinutes)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { AppLog.RecordSupportEvent(Diagnostics.SupportEventSource.Ui, error); }
    }

    private static bool IsTranscribing(RecordingState state) => state is RecordingState.Queued or RecordingState.Preprocessing or RecordingState.Transcribing or RecordingState.Matching;

    private static bool CanReorganize(MeetingSummary m) => m.IsComplete && m.RequiresGenerationConfirmation
        && m.Error == "上一轮整理在旧版未完成，可用新版流程重新整理。";

    private static Guid[] LegacyMeetings(DayDashboard d) =>
        d.Meetings.Concat(d.UnknownTimeMeetings).Where(CanReorganize).Select(m => m.Id).ToArray();

    private object Meeting(MeetingSummary m, TimeZoneInfo zone, RecordingSummary? recording,
        int segmentCount = 0, IReadOnlyList<MeetingSummary>? children = null)
    {
        var legacy = CanReorganize(m);
        var tone = legacy || m.PreviousService is not null || m.Status is MinutesJobState.Failed or MinutesJobState.Uncertain ? "warn"
            : m.Status is MinutesJobState.Queued or MinutesJobState.Generating || IsTranscribing(m.SourceState) ? "run"
            : m.HasMinutes && !m.IsProvisionalMinutes ? "ok" : "none";
        object? problem = null;
        if (!legacy && m.Error is { Length: > 0 } error)
        {
            var capacity = error.Contains("输入容量", StringComparison.Ordinal);
            problem = new
            {
                text = error,
                action = _services.IsReviewOnly ? null : capacity ? new { label = "调整输入容量", call = "open-settings" } : new { label = "查看", call = "open-meeting" }
            };
        }
        return new
        {
            id = m.Id,
            start = m.StartUtc is { } s ? TimeZoneInfo.ConvertTime(s, zone).ToString("HH:mm") : "待定",
            end = m.EndUtc is { } e && m.DurationMs is not (< 60000) && (m.StartUtc is not { } start || e - start >= TimeSpan.FromMinutes(1))
                ? TimeZoneInfo.ConvertTime(e, zone).ToString("HH:mm") : null,
            title = m.Title,
            sourceLabel = m.SourceLabel,
            segmentCount,
            segments = children is { Count: > 0 } ? children.Select(child => new
            {
                id = child.Id, title = child.Title,
                start = child.StartUtc is { } at ? TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm") : null
            }).ToArray() : null,
            tone,
            state = legacy ? "可重新整理" : TodayView.MinutesStateText(m),
            summary = m.ShortSummary,
            transcriptionProblem = recording is { State: RecordingState.Failed or RecordingState.Partial } ? new
            {
                text = recording.State == RecordingState.Failed ? "录音转写失败。" : "录音转写仅部分完成。",
                canRetry = !_services.IsReviewOnly && recording.CanRetryFailed
            } : null,
            problem
        };
    }

    private object[] Issues(DayDashboard d)
    {
        var list = new List<object>();
        foreach (var m in d.Meetings.Where(m => !CanReorganize(m) && m.Error is { Length: > 0 }))
        {
            var capacity = m.Error!.Contains("输入容量", StringComparison.Ordinal);
            list.Add(new
            {
                meetingId = m.Id,
                text = $"{m.Title}：{(capacity ? "转写长度超过文本输入容量，未生成纪要。" : "纪要未能生成。")}",
                action = _services.IsReviewOnly ? null : capacity ? new { label = "调整输入容量", call = "open-settings" } : new { label = "查看", call = "open-meeting" }
            });
        }
        if (!d.CanRetryDay && d.DayError is { Length: > 0 } dayError)
            list.Add(new { meetingId = (Guid?)null, text = "当日重点：" + dayError, action = (object?)null });
        return [.. list];
    }

    private object Live(bool isToday, MeetingSummary[] meetings, IReadOnlyDictionary<Guid, RecordingSummary> recordings, CaptureStatus? status, DateTimeOffset now)
    {
        _readyNotice = null;
        var captureActions = new List<object>();
        if (_services.Capture is not null) captureActions.Add(new { label = "录音控制", call = "capture-open", tone = "plain" });
        if (!isToday) return new { visible = false, mode = "idle", what = "", stage = -1 };
        if (status is { IsStarting: true } or { IsSaving: true })
            return new { visible = true, mode = "working", listening = true,
                what = status.IsStarting ? "正在启动录音" : "正在保存录音",
                sub = status.Message, stage = 0,
                progress = new[] { 1.0, 0, 0, 0 }, actions = captureActions };
        if (status is { IsRecording: true })
            return new { visible = true, mode = "recording", what = status.Title ?? "会议录音", sub = "正在录音", stage = 0, actions = captureActions };

        // Show the latest actionable status for the selected day.
        foreach (var m in meetings)
        {
            var recording = recordings.GetValueOrDefault(m.Id);
            if (IsTranscribing(m.SourceState))
            {
                var done = recording?.CompletedChunks ?? 0; var total = Math.Max(1, recording?.TotalChunks ?? 1);
                return new
                {
                    visible = true, mode = "working", what = (m.SourceState == RecordingState.Queued ? "等待转写 · " : "正在转写 · ") + m.Title,
                    sub = m.SourceState == RecordingState.Queued ? "排队等待转写" : recording?.TotalChunks > 0 ? $"已完成 {done}/{total} 个分片" : "正在准备音频",
                    counter = recording?.TotalChunks > 0 ? $"{done}/{total}" : null, stage = 1, progress = new[] { 1.0, done / (double)total, 0, 0 },
                    actions = new object[] { new { label = "查看会议", call = "open-meeting", args = new { id = m.Id }, tone = "plain" } }
                };
            }
            if (m.Status is MinutesJobState.Queued or MinutesJobState.Generating)
                return new
                {
                    visible = true, mode = "working", what = (m.Status == MinutesJobState.Queued ? "等待整理纪要 · " : "正在整理纪要 · ") + m.Title,
                    sub = m.ProcessingStage ?? "整场转写一次生成纪要", stage = 2,
                    progress = new[] { 1.0, 1.0, (m.Progress?.PercentAt(now) ?? 30) / 100.0, 0 },
                    actions = new object[] { new { label = "查看会议", call = "open-meeting", args = new { id = m.Id }, tone = "plain" } }
                };
        }

        foreach (var m in meetings)
        {
            if (!CanReorganize(m) && m.Status is MinutesJobState.Failed or MinutesJobState.Uncertain && m.EndUtc is { } failedEnd && now - failedEnd < TimeSpan.FromHours(3))
                return new
                {
                    visible = true, mode = "problem", what = "未能生成纪要 · " + m.Title,
                    sub = m.Error is { } e && e.Contains("输入容量", StringComparison.Ordinal) ? "转写长度超过文本输入容量" : m.Error ?? "整理没有完成",
                    stage = 2, failed = true, progress = new[] { 1.0, 1.0, 1.0, 0 },
                    actions = new object[] { new { label = "查看问题", call = "open-meeting", args = new { id = m.Id }, tone = "tint" } }
                };
        }

        var ready = meetings.Where(m => m.Status == MinutesJobState.Completed && m.HasMinutes && !m.IsProvisionalMinutes
                && !m.IsManuallyEdited && m.CurrentVersionId.HasValue && m.MinutesCreatedAtUtc <= now)
            .MaxBy(m => m.MinutesCreatedAtUtc);
        if (ready?.CurrentVersionId is { } version && !_readMinutes.Contains(version)
            && RemainingMilliseconds(ready.MinutesCreatedAtUtc, now, ReadyLifetime) is > 0 and var readyMs)
        {
            _readyNotice = (ready.Id, version);
            return new
            {
                visible = true, mode = "ready", what = ready.Title, sub = "纪要已就绪", expiresInMs = readyMs,
                stage = 3, progress = new[] { 1.0, 1.0, 1.0, 1.0 },
                actions = new object[] { new { label = "阅读纪要", call = "open-ready-minutes", args = new { id = ready.Id, version }, tone = "tint" } }
            };
        }

        if (status is null)
            return new { visible = true, mode = "idle", what = _services.IsReviewOnly ? "离线预览" : "录音未启用", stage = -1, actions = captureActions };
        var overview = CaptureOverview.From(status);
        var (mode, what) = overview.Phase switch
        {
            CaptureOverviewPhase.Monitoring => ("monitoring", "自动监控中"),
            CaptureOverviewPhase.Idle => ("idle", "录音空闲"),
            CaptureOverviewPhase.Blocked => ("problem", "录音被占用"),
            CaptureOverviewPhase.Attention => ("problem", "录音待处理"),
            CaptureOverviewPhase.Unavailable => ("problem", "录音不可用"),
            _ => ("idle", "正在准备录音")
        };
        var sub = mode == "problem" ? overview.Detail ?? overview.Explanation : null;
        return new { visible = true, mode, listening = true, what, sub, stage = -1, actions = captureActions };
    }

    private object Follow(FollowUpCenter? center)
    {
        if (center is null) return new { hasSelf = false, items = Array.Empty<object>() };
        var today = TodayFollowUps.From(center, _services.FollowUps.UtcNow);
        return new
        {
            hasSelf = today.HasSelf,
            items = today.Items.Select(item => new
            {
                id = item.Task.Id,
                kind = item.Kind == TodayFollowUpKind.Open ? "open" : "suggested",
                when = item.Kind == TodayFollowUpKind.Suggested ? "待确认 · " + ShortWhen(item) : item.WhenLabel,
                due = item.DayOffset <= 0,
                title = item.Task.Title,
                waiting = item.Task.Direction == FollowUpDirection.Waiting,
                meetingId = item.MeetingId,
                meetingTitle = item.MeetingTitle
            }).ToArray()
        };
    }

    private static string ShortWhen(TodayFollowUpItem item) => item.DayOffset < 0 ? "已过期" : "今天";

    private object Dates()
    {
        var today = CurrentDay();
        return new { tomorrow = Label(today.AddDays(1)), friday = Label(NextFriday(today)), monday = Label(NextMonday(today)) };
        static string Label(DateOnly d) => d.ToString("M月d日", Chinese);
    }
    private static DateOnly NextFriday(DateOnly d) { var x = d.AddDays(1); while (x.DayOfWeek != DayOfWeek.Friday) x = x.AddDays(1); return x; }
    private static DateOnly NextMonday(DateOnly d) { var x = d.AddDays(1); while (x.DayOfWeek != DayOfWeek.Monday) x = x.AddDays(1); return x; }

    /* ===================== actions ===================== */

    private async Task<object?> HandleAsync(string method, JsonElement args)
    {
        string? Text(string name) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        Guid? Id() => Guid.TryParse(Text("id"), out var g) ? g : null;
        switch (method)
        {
            case "open-transcript":
                if (_host.IsVisible && Id() is { } transcript) await _nav.OpenTranscript(transcript);
                return null;
            case "retry-failed":
                if (!_host.IsVisible || _services.IsReviewOnly || Id() is not { } recordingId) return false;
                var retried = await _nav.RetryFailedRecordings([recordingId]);
                RequestRefresh(immediate: true);
                return retried;
            case "open-meeting":
                if (Id() is { } meeting)
                {
                    if (_readyNotice is { } ready && ready.MeetingId == meeting) DismissReadyNotice(ready.Version);
                    await _nav.OpenMeeting(meeting);
                }
                return null;
            case "open-ready-minutes":
                if (Id() is { } readyMeeting && Guid.TryParse(Text("version"), out var version))
                {
                    if (_readyNotice == (readyMeeting, version)) DismissReadyNotice(version);
                    await _nav.OpenMeeting(readyMeeting);
                }
                return null;
            case "open-followups": _nav.OpenFollowUps(); return null;
            case "weekly-review":
            {
                DateOnly? week = args.ValueKind == JsonValueKind.String &&
                    DateOnly.TryParseExact(args.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? date : null;
                var review = await _services.FollowUps.ReadWeeklyReviewAsync(week);
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_services.FollowUps.UtcNow,
                    MeetingTime.GetTimeZone(_services.Companion.TimeZoneId)).DateTime);
                return new
                {
                    review.Start, review.End, review.MeetingCount, review.NewCount, review.CompletedCount,
                    current = review.Start <= today && review.End >= today,
                    topics = review.Topics.Select(ReviewFact), blocked = review.Blocked.Select(ReviewFact),
                    frequentPeople = review.FrequentPeople.Select(ReviewFact),
                    catchphrases = await CatchphrasesAsync(review.Start, review.End),
                    quotes = (await _services.FollowUps.ReadWeeklyQuotesAsync(review.Start)).Select(quote => new
                    {
                        meeting = quote.MeetingId, meetingTitle = quote.MeetingTitle, quote.Speaker, quote.Text
                    }),
                    timelines = (await _services.FollowUps.ReadProjectTimelinesAsync())
                        .Where(timeline => timeline.Meetings.Any(meeting => InWeek(meeting.StartUtc, review.Start, review.End)))
                        .Take(4).Select(timeline => new
                        {
                            label = timeline.Label,
                            meetings = timeline.Meetings.TakeLast(6).Select(meeting => new
                            {
                                id = meeting.MeetingId, meeting.Title, meeting.Decisions,
                                day = meeting.StartUtc?.LocalDateTime.ToString("M月d日", CultureInfo.InvariantCulture),
                                thisWeek = InWeek(meeting.StartUtc, review.Start, review.End)
                            }),
                            total = timeline.Meetings.Count
                        })
                };
            }
            case "weekly-meeting" when Guid.TryParse(Text("id"), out var weeklyMeeting):
                await _nav.OpenMeeting(weeklyMeeting);
                return null;
            case "annual-review":
            {
                var year = DateTime.Today.Year;
                var meetings = (await _services.Meetings.GetMeetingSummariesAsync())
                    .Where(m => m.StartUtc is { } at && at.ToLocalTime().Year == year).ToArray();
                var longest = meetings.Where(m => m.DurationMs is not null).OrderByDescending(m => m.DurationMs).FirstOrDefault();
                var busiest = meetings.GroupBy(m => m.StartUtc!.Value.ToLocalTime().Month).OrderByDescending(g => g.Count()).FirstOrDefault();
                var center = await _services.FollowUps.ReadStoredCenterAsync();
                var done = center.Tasks.Count(task => task.State == FollowUpTaskState.Completed && task.UpdatedAtUtc.ToLocalTime().Year == year);
                var phrases = await CatchphrasesAsync(new DateOnly(year, 1, 1), new DateOnly(year, 12, 31));
                return new
                {
                    year, meetingCount = meetings.Length,
                    hours = Math.Round(meetings.Sum(m => m.DurationMs ?? 0) / 3_600_000d, 1),
                    longest = longest is null ? null : new { title = longest.Title, minutes = (int)((longest.DurationMs ?? 0) / 60_000) },
                    busiestMonth = busiest is null ? (int?)null : busiest.Key, busiestCount = busiest?.Count() ?? 0,
                    completed = done,
                    first = meetings.OrderBy(m => m.StartUtc).FirstOrDefault() is { } first ? new { title = first.Title, date = first.StartUtc!.Value.ToLocalTime().ToString("M月d日") } : null,
                    catchphrase = phrases.FirstOrDefault()
                };
            }
            case "weekly-source":
                if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("meetingId", out var source)
                    && source.ValueKind == JsonValueKind.String && Guid.TryParse(source.GetString(), out var meetingId))
                {
                    if (args.TryGetProperty("lineId", out var line) && line.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(line.GetString())) await _nav.OpenEvidence(meetingId, line.GetString()!);
                    else await _nav.OpenMeeting(meetingId);
                }
                return null;
            case "open-companion":
                if (Text("id") is { Length: > 0 } cardId) await _nav.OpenCompanion(cardId);
                return null;
            case "open-settings": _nav.OpenSettings(); return null;
            case "open-calendar-settings":
                if (_services.Calendar.IsOverviewEnabled) _nav.OpenCalendarSettings();
                return null;
            case "capture-open": _nav.OpenCapture(); return null;
            case "capture-stop":
                RequireWritable();
                if (_services.Capture is { } capture) await capture.StopAsync();
                RequestRefresh(immediate: true);
                return null;
            case "day":
                var offset = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("offset", out var o) ? o.GetInt32() : 0;
                var dayNumber = (long)Day.DayNumber + offset;
                if (offset == 0) SelectDay(CurrentDay());
                else if (dayNumber >= DateOnly.MinValue.DayNumber && dayNumber <= DateOnly.MaxValue.DayNumber)
                    SelectDay(DateOnly.FromDayNumber((int)dayNumber));
                return null;
            case "retry-day":
            {
                RequireWritable();
                var day = Day;
                if (Text("date") != day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                    throw new InvalidOperationException("当前日期已变化，请在该日期重新操作。");
                var current = await Task.Run(() => _services.Meetings.GetDayAsync(day));
                await TodayView.RetryDayFromDashboardAsync(_host, _services.Meetings, current, () => day == Day);
                RequestRefresh(immediate: true);
                var updated = await Task.Run(() => _services.Meetings.GetDayAsync(day));
                return new { status = updated.Status.ToString(), notice = DayNotice(updated),
                    canRetry = updated.CanRetryDay, requiresReview = updated.Review is not null };
            }
            case "reorganize-legacy":
                RequireWritable();
                if (_legacyBatch is null)
                {
                    var ids = args.GetProperty("ids").EnumerateArray().Select(item => item.GetGuid()).Distinct().ToArray();
                if (ids.Length > 0) _ = ReorganizeAsync(Day, ids, _legacyBatch = new());
                }
                return null;
            case "followup":
                RequireWritable();
                var result = await FollowUpAsync(Text("id") ?? throw new ArgumentException("缺少事项。"), Text("op") ?? "", args);
                _centerStale = true;
                RequestRefresh(immediate: true);
                await _nav.FollowUpsChanged();
                return result;
            default:
                throw new InvalidOperationException("未知操作：" + method);
        }
    }

    private void DismissReadyNotice(Guid version)
    {
        _readyNotice = null;
        RememberReadMinutes(version);
        RequestRefresh(immediate: true);
    }

    internal void CancelLegacyBatch() => _legacyBatch?.Cancel();

    private async Task ReorganizeAsync(DateOnly day, Guid[] ids, CancellationTokenSource batch)
    {
        var token = batch.Token;
        var changed = 0;
        string? feedback = null;
        try
        {
            RequestRefresh();
            var offered = LegacyMeetings(await Task.Run(() => _services.Meetings.GetDayAsync(day, token), token));
            if (!ids.ToHashSet().SetEquals(offered)) throw new InvalidOperationException("会议列表已变化，请重新确认。");
            for (var index = 0; index < ids.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var id = ids[index];
                _nav.BatchStatus($"重整进度 {index}/{ids.Length}", null);
                if (!CanReorganize((await _services.Meetings.GetMeetingAsync(id, token)).Meeting)) continue;
                await _services.Meetings.QueueMeetingAsync(id, force: true, ct: token);
                MinutesJobState status;
                do
                {
                    status = (await _services.Meetings.GetMeetingAsync(id, token)).Status;
                    if (status is MinutesJobState.Queued or MinutesJobState.Generating) await Task.Delay(350, token);
                } while (status is MinutesJobState.Queued or MinutesJobState.Generating);
                if (status == MinutesJobState.Completed) changed++;
            }
            feedback = $"已重新整理 {changed}/{ids.Length} 场会议。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { feedback = "已取消后续排队，已提交的会议继续处理。"; }
        catch (Exception error) when (error is not OutOfMemoryException)
        { feedback = "批量整理未完成：" + error.Message; }
        finally
        {
            batch.Dispose();
            if (_legacyBatch == batch)
            {
                _legacyBatch = null;
                _nav.BatchStatus(null, feedback);
                RequestRefresh(immediate: true);
            }
        }
    }

    private void RequireWritable()
    {
        if (_services.IsReviewOnly) throw new InvalidOperationException("离线预览中不能修改。");
    }

    private async Task<object?> FollowUpAsync(string id, string op, JsonElement args)
    {
        var service = _services.FollowUps;
        switch (op)
        {
            case "complete": await service.SetTaskStateAsync(id, FollowUpTaskState.Completed); return null;
            case "reopen": await service.SetTaskStateAsync(id, FollowUpTaskState.Open); return null;
            case "dismiss": await service.SetTaskStateAsync(id, FollowUpTaskState.Dismissed); return null;
            case "restore": await service.SetTaskStateAsync(id, FollowUpTaskState.Suggested); return null;
            case "accept":
            {
                var center = await service.GetCenterAsync();
                var task = center.Tasks.FirstOrDefault(t => t.Id == id) ?? throw new InvalidOperationException("这条建议已变化，请刷新后再试。");
                await service.AcceptTaskAsync(id, task.Direction ?? FollowUpDirection.Promised, task.ProposedDeadline?.DueUtc);
                return null;
            }
            case "postpone":
            {
                var center = await service.GetCenterAsync();
                var task = center.Tasks.FirstOrDefault(t => t.Id == id) ?? throw new InvalidOperationException("这项跟进已变化，请刷新后再试。");
                var when = args.TryGetProperty("when", out var w) ? w.GetString() : "tomorrow";
                var (due, label) = PostponeTarget(when, center.Settings);
                await service.SetDueAsync(id, due);
                return new { label, previousDueUtc = task.DueUtc };
            }
            case "due":
            {
                DateTimeOffset? due = args.TryGetProperty("dueUtc", out var d) && d.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(d.GetString(), out var parsed) ? parsed : null;
                await service.SetDueAsync(id, due);
                return null;
            }
            default: throw new InvalidOperationException("未知的跟进操作。");
        }
    }

    private (DateTimeOffset Due, string Label) PostponeTarget(string? when, FollowUpSettings settings)
    {
        var zone = MeetingTime.GetTimeZone(settings.TimeZoneId);
        var today = CurrentDay();
        DateTimeOffset At(DateOnly day, TimeOnly time) { var local = day.ToDateTime(time); return new DateTimeOffset(local, zone.GetUtcOffset(local)); }
        return when switch
        {
            "eod" => (At(today, new TimeOnly(18, 0)), "今天 18:00"),
            "friday" => (At(NextFriday(today), settings.DefaultDueTime), "本周五"),
            "monday" => (At(NextMonday(today), settings.DefaultDueTime), "下周一"),
            _ => (At(today.AddDays(1), settings.DefaultDueTime), "明天")
        };
    }

    public void Dispose()
    {
        _disposed = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        var batch = _legacyBatch;
        _legacyBatch = null;
        batch?.Cancel();
        _debounce.Stop(); _minute.Stop();
        _host.IsVisibleChanged -= OnVisibilityChanged;
        if (_owner is not null) _owner.StateChanged -= OnOwnerStateChanged;
        _services.Meetings.Changed -= OnMeetingsChanged;
        _services.Calendar.Changed -= OnChanged;
        _services.Engine.StateChanged -= OnChanged;
        if (_services.Capture is { } capture) capture.Changed -= OnChanged;
        _surface.Dispose();
    }
}
