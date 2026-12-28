using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Threading;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App.Views;

/// <summary>Callbacks the web 我的跟进 needs from the main window.</summary>
internal sealed record FollowUpsWebNavigation(Func<Guid, string, bool, Task> OpenEvidence,
    Func<Guid, Task> OpenMeeting, Func<string, Task> OpenSection, Func<Task> FollowUpsChanged);

/// <summary>
/// The web 我的跟进 uses the local <see cref="FollowUpService"/> for task actions.
/// </summary>
internal sealed class FollowUpsWebPage : IDisposable
{
    private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");
    private readonly AppServices _services;
    private readonly FollowUpsWebNavigation _nav;
    private readonly Grid _host;
    private readonly WebSurface _surface;
    private readonly DispatcherTimer _debounce;
    private readonly DispatcherTimer _minute;
    private bool _pushing;
    private FollowUpCenter? _center;
    private bool _fullPending = true;
    private DateOnly? _lastAnalysisDate;

    public event EventHandler? Unavailable;

    public FollowUpsWebPage(Grid host, AppServices services, FollowUpsWebNavigation nav)
    {
        _host = host; _services = services; _nav = nav;
        _surface = new WebSurface(host, Path.Combine(services.Paths.CacheDirectory, "web-ui"), "followups.html", HandleAsync);
        _surface.PageReady += (_, _) => RequestRefresh(immediate: true, full: true);
        _surface.Failed += (_, _) => Unavailable?.Invoke(this, EventArgs.Empty);
        _debounce = new DispatcherTimer(DispatcherPriority.Background, host.Dispatcher) { Interval = TimeSpan.FromMilliseconds(400) };
        _debounce.Tick += async (_, _) => { _debounce.Stop(); await PushAsync(); };
        _minute = new DispatcherTimer(DispatcherPriority.Background, host.Dispatcher) { Interval = TimeSpan.FromMinutes(1) };
        _minute.Tick += (_, _) => RequestRefresh(full: _center is null || _lastAnalysisDate != LocalDay(_center));
        host.IsVisibleChanged += (_, _) =>
        {
            if (host.IsVisible) { _minute.Start(); RequestRefresh(immediate: true, full: true); }
            else _minute.Stop();
        };
        services.Meetings.Changed += OnChanged;
    }

    public string? FailureReason => _surface.FailureReason;
    public Task StartAsync() => _surface.StartAsync();
    internal Task CaptureAsync(string path) => _surface.CaptureAsync(path);
    internal bool IsShown => _host.IsVisible && _surface.IsReady;
    internal Task<string> EvalAsync(string script) => _surface.EvalAsync(script);
    internal Task MovePointerAsync(double x, double y) => _surface.MovePointerAsync(x, y);
    internal Task PressControlKAsync() => _surface.PressControlKAsync();
    internal void FocusCompanionTasks(IReadOnlyList<string> ids) => _surface.Push("companion-tasks", ids);
    internal void OpenTimeline(string id) => _surface.Push("commitment-timeline", id);

    private void OnChanged(object? sender, EventArgs e) => _host.Dispatcher.BeginInvoke(() => RequestRefresh(full: true));

    /// <param name="full">Re-analyse meetings for new suggestions (seconds); otherwise re-read stored follow-ups (fast).</param>
    public void RequestRefresh(bool immediate = false, bool full = false)
    {
        _fullPending |= full;
        if (!_host.IsVisible || !_surface.IsReady) return;
        if (immediate) { _debounce.Stop(); _ = PushAsync(); }
        else if (!_debounce.IsEnabled) _debounce.Start();
    }

    private DateOnly LocalDay(FollowUpCenter center) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Now, Zone(center)).DateTime);

    private async Task PushAsync()
    {
        if (_pushing) { _debounce.Start(); return; }
        _pushing = true;
        try
        {
            var full = _fullPending;
            _fullPending = false;
            // A cache miss in ReadStoredCenterAsync already performs the full analysis.
            // Refresh the displayed deadlines each minute, and re-analyse on change or day rollover.
            if (!full || _services.FollowUps.HasStoredCenterSnapshot)
            {
                _center = await Task.Run(() => _services.FollowUps.ReadStoredCenterAsync());
                _surface.Push("followups", Build(_center));
            }
            if (full)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                _center = await _services.FollowUps.GetCenterAsync();
                _lastAnalysisDate = LocalDay(_center);
                _surface.Log($"followups full refresh {watch.ElapsedMilliseconds} ms");
                _surface.Push("followups", Build(_center));
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _surface.Log("followups state failed: " + error);
            _surface.Push("list-error", new { text = "跟进读取未完成：" + error.Message, tone = "error" });
        }
        finally { _pushing = false; }
    }

    /* ===================== state ===================== */

    private TimeZoneInfo Zone(FollowUpCenter c) => MeetingTime.GetTimeZone(c.Settings.TimeZoneId);
    private DateTimeOffset Now => _services.FollowUps.UtcNow;

    private object Build(FollowUpCenter c)
    {
        var zone = Zone(c);
        var clock = Now;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock, zone).DateTime);
        int Offset(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime).DayNumber - today.DayNumber;
        var open = c.Tasks.Where(t => t.State == FollowUpTaskState.Open)
            .OrderBy(t => t.DueUtc ?? DateTimeOffset.MaxValue).ThenByDescending(t => t.UpdatedAtUtc);
        var suggested = c.Tasks.Where(t => t.State == FollowUpTaskState.Suggested)
            .OrderBy(t => t.ProposedDeadline?.DueUtc ?? DateTimeOffset.MaxValue).ThenByDescending(t => t.UpdatedAtUtc).ToArray();
        var history = c.Tasks.Where(t => t.State is FollowUpTaskState.Completed or FollowUpTaskState.Archived or FollowUpTaskState.Dismissed)
            .OrderByDescending(t => t.UpdatedAtUtc).Take(60).ToArray();
        var next1 = c.Schedule.Where(s => s.StartsUtc > Now).OrderBy(s => s.StartsUtc).FirstOrDefault();
        return new
        {
            readOnly = _services.IsReviewOnly,
            hasSelf = c.Settings.SelfPersonId is { } self && c.Persons.Any(p => p.Id == self),
            groups = new
            {
                open = open.Select(t => TaskJson(t, zone, Offset, DeadlineGroup(t.DueUtc, clock, zone))).ToArray(),
                updates = c.Updates.Select(u => Update(u, zone)).ToArray(),
                suggested = suggested.Select(t => TaskJson(t, zone, Offset)).ToArray(),
                history = history.Select(t => TaskJson(t, zone, Offset)).ToArray()
            },
            schedule = next1 is null ? null : new
            {
                title = next1.Title,
                when = TimeZoneInfo.ConvertTime(next1.StartsUtc, zone).ToString("M月d日 dddd HH:mm", Chinese),
                detail = next1.Project is { Length: > 0 } project ? "项目 " + project : null
            },
            dates = new { tomorrow = Label(today.AddDays(1)), friday = Label(NextFriday(today)), monday = Label(NextMonday(today)) }
        };
        static string Label(DateOnly d) => d.ToString("M月d日", Chinese);
    }

    private static DateTimeOffset? Effective(FollowUpTask t) =>
        t.SnoozedUntilUtc is { } s && (t.DueUtc is null || s > t.DueUtc) ? s : t.DueUtc;

    internal static string DeadlineGroup(DateTimeOffset? deadline, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (deadline is null) return "none";
        if (deadline < now) return "late";
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(deadline.Value, zone).DateTime);
        return day == today ? "today" : day < NextMonday(today) ? "week" : "later";
    }

    private string When(DateTimeOffset at, TimeZoneInfo zone, Func<DateTimeOffset, int> offset)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        return offset(at) switch
        {
            < 0 => "逾期 " + local.ToString("M月d日", Chinese),
            0 => "今天 " + local.ToString("HH:mm"),
            1 => "明天 " + local.ToString("HH:mm"),
            2 => "后天 " + local.ToString("HH:mm"),
            _ => local.ToString("M月d日 HH:mm", Chinese)
        };
    }

    private object TaskJson(FollowUpTask t, TimeZoneInfo zone, Func<DateTimeOffset, int> offset, string? deadlineGroup = null)
    {
        var state = t.State switch { FollowUpTaskState.Open => "open", FollowUpTaskState.Suggested => "suggested", _ => "history" };
        object? due = null;
        if (t.State == FollowUpTaskState.Open && t.DueUtc is { } d)
            due = new { label = When(d, zone, offset), tone = deadlineGroup is "late" or "today" ? deadlineGroup : "" };
        else if (t.State == FollowUpTaskState.Suggested && t.ProposedDeadline?.DueUtc is { } p)
            due = new { label = "建议 " + When(p, zone, offset), tone = offset(p) < 0 ? "late" : offset(p) == 0 ? "today" : "" };
        var owner = t.Direction == FollowUpDirection.Waiting || t.NameLinks?.GetValueOrDefault("owner") is { Count: > 0 }
            ? t.DisplayOwner : null;
        var recipient = t.Direction != FollowUpDirection.Waiting ? t.DisplayRecipient : null;
        var reminder = Effective(t);
        var first = t.Evidence.Count > 0 ? t.Evidence[0] : null;
        return new
        {
            id = t.Id,
            title = t.DisplayTitle,
            owner,
            recipient,
            t.NameLinks,
            state,
            historyState = t.State switch { FollowUpTaskState.Completed => "completed", FollowUpTaskState.Archived => "archived", FollowUpTaskState.Dismissed => "dismissed", _ => null },
            historyLabel = t.State switch { FollowUpTaskState.Completed => "已完成", FollowUpTaskState.Archived => "已归档", FollowUpTaskState.Dismissed => "已忽略", _ => null },
            direction = t.Direction switch { FollowUpDirection.Promised => "promised", FollowUpDirection.Waiting => "waiting", _ => null },
            due,
            deadlineGroup,
            dueLocal = t.DueUtc is { } dl ? TimeZoneInfo.ConvertTime(dl, zone).ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture) : null,
            snoozed = t.SnoozedUntilUtc is { } s && s > Now ? When(s, zone, offset) : null,
            muted = reminder.HasValue && t.DesktopMuted,
            hasReminder = reminder.HasValue,
            reminderTime = reminder is { } reminderAt ? PipAvatar.At(reminderAt, zone) : null,
            canSnooze = reminder.HasValue,
            t.Project,
            proposal = t.State == FollowUpTaskState.Suggested ? Proposal(t.ProposedDeadline, zone) : null,
            review = t.State == FollowUpTaskState.Suggested ? ShortReasons(t.ReviewReason) : null,
            reviewFull = t.State == FollowUpTaskState.Suggested ? t.ReviewReason : null,
            meetingId = first?.MeetingId,
            meetingTitle = first?.MeetingTitle,
            meetingDeleted = first?.SourceMeetingDeleted == true,
            evidence = t.Evidence.Select(e => Evidence(e, zone)).ToArray()
        };
    }

    private object Update(FollowUpUpdate u, TimeZoneInfo zone)
    {
        var first = u.Evidence.Count > 0 ? u.Evidence[0] : null;
        return new
        {
            id = u.Id,
            taskId = u.TaskId,
            kind = u.Kind == FollowUpUpdateKind.Complete ? "complete" : "reschedule",
            title = u.Title,
            proposal = Proposal(u.ProposedDeadline, zone),
            meetingId = first?.MeetingId,
            meetingTitle = first?.MeetingTitle,
            evidence = u.Evidence.Select(e => Evidence(e, zone)).ToArray()
        };
    }

    private static object Evidence(FollowUpEvidence e, TimeZoneInfo zone) => new
    {
        meetingId = e.MeetingId,
        meetingTitle = e.MeetingTitle,
        lineId = e.LineId,
        speaker = e.Speaker,
        time = e.StartMs is { } ms ? TimeSpan.FromMilliseconds(ms).ToString(ms >= 3_600_000 ? @"h\:mm\:ss" : @"mm\:ss", CultureInfo.InvariantCulture)
            : e.SpokenAt is { } at ? TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm") : null,
        text = e.OriginalText,
        before = e.ContextBefore,
        after = e.ContextAfter,
        available = e.SourceAvailable,
        canPlay = e.SourceAvailable && e.StartMs is >= 0,
        meetingDeleted = e.SourceMeetingDeleted
    };

    /// <summary>Condense review reasons into at most two short tags; the date button already covers the deadline.</summary>
    internal static string[] ShortReasons(string? reasons)
    {
        if (string.IsNullOrWhiteSpace(reasons)) return [];
        var tags = new List<string>();
        foreach (var part in reasons.Split('。', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var tag = part switch
            {
                _ when part.StartsWith("截止时间", StringComparison.Ordinal) => null,
                _ when part.Contains("说话人身份", StringComparison.Ordinal) => "身份待确认",
                _ when part.Contains("声纹", StringComparison.Ordinal) => "身份来自声纹",
                _ when part.Contains("临时结果", StringComparison.Ordinal) => "纪要为临时结果",
                _ when part.Contains("旧版纪要", StringComparison.Ordinal) => "从原话推断",
                _ when part.Contains("被接受", StringComparison.Ordinal) => "是否接受待确认",
                _ when part.Contains("执行人", StringComparison.Ordinal) => "执行人待确认",
                _ when part.StartsWith("有前提条件", StringComparison.Ordinal) => "有前提条件",
                _ when part.Contains("期限未能", StringComparison.Ordinal) => "期限待核对",
                _ => part.Length <= 8 ? part : null
            };
            if (tag is not null && !tags.Contains(tag)) tags.Add(tag);
        }
        return tags.Take(2).ToArray();
    }

    private static string? Proposal(FollowUpDeadline? deadline, TimeZoneInfo zone)
    {
        if (deadline is null) return null;
        var parts = new List<string> { "原话提到「" + deadline.RawText + "」" };
        if (deadline.WindowStartLocal is { } from && deadline.WindowEndLocal is { } through) parts.Add($"约 {from:M月d日}至{through:M月d日}");
        if (deadline.IsTentative) parts.Add("暂定");
        return string.Join(" · ", parts);
    }

    private static DateOnly NextFriday(DateOnly d) { var x = d.AddDays(1); while (x.DayOfWeek != DayOfWeek.Friday) x = x.AddDays(1); return x; }
    private static DateOnly NextMonday(DateOnly d) { var x = d.AddDays(1); while (x.DayOfWeek != DayOfWeek.Monday) x = x.AddDays(1); return x; }

    private async Task<FollowUpEvidence?> TimelineSourceAsync(FollowUpEvidence? source, Dictionary<Guid, Core.Domain.TranscriptDocument?> transcripts)
    {
        if (source is not { SourceAvailable: true, SourceMeetingDeleted: false }) return source;
        if (!transcripts.TryGetValue(source.MeetingId, out var transcript))
        {
            try { transcript = await _services.Engine.GetTranscriptAsync(source.MeetingId).ConfigureAwait(false); }
            catch (InvalidOperationException) { transcript = null; }
            transcripts[source.MeetingId] = transcript;
        }
        var id = source.UtteranceId != Guid.Empty ? source.UtteranceId : Guid.TryParse(source.LineId, out var legacy) ? legacy : Guid.Empty;
        var line = transcript?.Utterances.FirstOrDefault(u => u.Id == id);
        return line is null ? source with { SourceAvailable = false, StartMs = null, SpokenAt = null, OriginalText = "" }
            : source with { LineId = line.Id.ToString("N"), SpokenAt = null,
                StartMs = line.TimingWarning is null && line.StartMs >= 0 && line.EndMs > line.StartMs ? line.StartMs : null };
    }

    /* ===================== actions ===================== */

    private async Task<object?> HandleAsync(string method, JsonElement args)
    {
        string? Text(string name) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        switch (method)
        {
            case "commitment-timeline":
            {
                if (Text("id") is not { } id) return null;
                var timeline = await _services.FollowUps.ReadCommitmentTimelineAsync(id);
                var zone = Zone(_center ?? await _services.FollowUps.ReadStoredCenterAsync());
                return await Task.Run(async () =>
                {
                    var transcripts = new Dictionary<Guid, Core.Domain.TranscriptDocument?>();
                    var events = new List<object>();
                    foreach (var entry in timeline.Events)
                    {
                        var line = await TimelineSourceAsync(entry.Evidence, transcripts);
                        events.Add(new
                        {
                            kind = entry.Kind.ToString(), entry.Actor,
                            at = entry.AtUtc is { } at ? TimeZoneInfo.ConvertTime(at, zone).ToString("M月d日 HH:mm", Chinese) : null,
                            due = entry.DueUtc is { } due ? TimeZoneInfo.ConvertTime(due, zone).ToString("M月d日 HH:mm", Chinese) : null,
                            evidence = line is null ? null : Evidence(line, zone)
                        });
                    }
                    return new { timeline.Title, timeline.SecondMention, events };
                });
            }
            case "open-meeting":
                if (Guid.TryParse(Text("meetingId"), out var source)) await _nav.OpenMeeting(source);
                return null;
            case "reschedule-suggestion":
                return await SuggestRescheduleAsync(Text("id"));
            case "open-evidence":
                if (Guid.TryParse(Text("meetingId"), out var meeting) && Text("lineId") is { } line)
                    await _nav.OpenEvidence(meeting, line, args.TryGetProperty("play", out var play) && play.ValueKind == JsonValueKind.True);
                return null;
            case "open-section": await _nav.OpenSection(Text("name") ?? "prep"); return null;
        }
        if (_services.IsReviewOnly) throw new InvalidOperationException("离线预览中不能修改。");
        object? result = null;
        var service = _services.FollowUps;
        switch (method)
        {
            case "followup-update":
            {
                var id = Text("id") ?? throw new ArgumentException("缺少更新。");
                var apply = args.TryGetProperty("apply", out var a) && a.ValueKind == JsonValueKind.True;
                var update = _center?.Updates.FirstOrDefault(u => u.Id == id);
                await service.ReviewUpdateAsync(id, apply, apply ? update?.ProposedDeadline?.DueUtc : null);
                break;
            }
            case "followup":
                try { result = await FollowUpAsync(Text("id") ?? throw new ArgumentException("缺少事项。"), Text("op") ?? "", args); }
                catch (InvalidOperationException)
                {
                    // The list was out of date (e.g. a suggestion was re-analysed); show the current one.
                    RequestRefresh(immediate: true, full: true);
                    throw;
                }
                break;
            default:
                throw new InvalidOperationException("未知操作：" + method);
        }
        RequestRefresh(immediate: true);
        await _nav.FollowUpsChanged();
        return result;
    }

    private async Task<object?> SuggestRescheduleAsync(string? id)
    {
        if (_services.IsReviewOnly || _center is not { } center ||
            center.Tasks.FirstOrDefault(task => task.Id == id && task.State == FollowUpTaskState.Open) is not { } task) return null;
        var suggestion = await Task.Run(() => _services.Companion.GetRescheduleSuggestion(task));
        if (suggestion is null) return null;
        var zone = Zone(center);
        var local = TimeZoneInfo.ConvertTime(suggestion.DueUtc, zone);
        return new
        {
            suggestion.Label,
            when = local.ToString("M月d日 HH:mm", Chinese),
            local = local.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture),
            evidence = suggestion.Evidence.Select(item => Evidence(item, zone)),
            samples = suggestion.Samples.Select(fact => new
            {
                label = fact.Text,
                time = fact.TimeUtc is { } time ? TimeZoneInfo.ConvertTime(time, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : null
            })
        };
    }

    private async Task<object?> FollowUpAsync(string id, string op, JsonElement args)
    {
        var service = _services.FollowUps;
        var center = _center ?? await service.GetCenterAsync();
        var task = center.Tasks.FirstOrDefault(t => t.Id == id);
        FollowUpDirection Direction() => args.TryGetProperty("direction", out var d) && d.GetString() == "waiting" ? FollowUpDirection.Waiting : FollowUpDirection.Promised;
        switch (op)
        {
            case "complete": await service.SetTaskStateAsync(id, FollowUpTaskState.Completed); return null;
            case "reopen": await service.SetTaskStateAsync(id, FollowUpTaskState.Open); return null;
            case "archive": await service.SetTaskStateAsync(id, FollowUpTaskState.Archived); return null;
            case "dismiss": await service.SetTaskStateAsync(id, FollowUpTaskState.Dismissed); return null;
            case "restore-suggestion": await service.SetTaskStateAsync(id, FollowUpTaskState.Suggested); return null;
            case "rename":
                await service.RenameTaskAsync(id, args.TryGetProperty("title", out var title) ? title.GetString() ?? "" : "");
                return null;
            case "mute":
                await service.SetTaskMutedAsync(id, args.TryGetProperty("muted", out var m) && m.ValueKind == JsonValueKind.True);
                return null;
            case "direction": await service.SetDirectionAsync(id, Direction()); return null;
            case "snooze":
            {
                var when = args.TryGetProperty("when", out var w) ? w.GetString() : "clear";
                var zone = Zone(center);
                DateTimeOffset? until = when switch
                {
                    "1h" => Now.AddHours(1),
                    "morning" => At(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Now, zone).DateTime).AddDays(1), new TimeOnly(9, 0), zone),
                    _ => null
                };
                await service.SnoozeAsync(id, until);
                return null;
            }
            case "accept":
            {
                if (task is null) throw new InvalidOperationException("这条建议已变化，请刷新后再试。");
                var due = args.TryGetProperty("useProposed", out var up) && up.ValueKind == JsonValueKind.True
                    ? task.ProposedDeadline?.DueUtc : Target(args, center.Settings).Due;
                await service.AcceptTaskAsync(id, Direction(), due);
                return null;
            }
            case "due":
            {
                if (task is null) throw new InvalidOperationException("这项跟进已变化，请刷新后再试。");
                var (due, label) = Target(args, center.Settings);
                await service.SetDueAsync(id, due);
                return new { label, previousDueUtc = task.DueUtc };
            }
            default: throw new InvalidOperationException("未知的跟进操作。");
        }
    }

    private static DateTimeOffset At(DateOnly day, TimeOnly time, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(time);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    /// <summary>Resolve a date choice: quick pick (when), a local "yyyy-MM-ddTHH:mm" value, an exact UTC value, or clear.</summary>
    private (DateTimeOffset? Due, string Label) Target(JsonElement args, FollowUpSettings settings)
    {
        var zone = MeetingTime.GetTimeZone(settings.TimeZoneId);
        if (args.TryGetProperty("clear", out var clear) && clear.ValueKind == JsonValueKind.True) return (null, "无期限");
        if (args.TryGetProperty("dueUtc", out var utc))
            return utc.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(utc.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact) ? (exact, "原期限") : (null, "无期限");
        if (args.TryGetProperty("local", out var local) && DateTime.TryParseExact(local.GetString(), "yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var picked))
            return (new DateTimeOffset(picked, zone.GetUtcOffset(picked)), picked.ToString("M月d日 HH:mm", Chinese));
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Now, zone).DateTime);
        return (args.TryGetProperty("when", out var w) ? w.GetString() : "tomorrow") switch
        {
            "eod" => (At(today, new TimeOnly(18, 0), zone), "今天 18:00"),
            "friday" => (At(NextFriday(today), settings.DefaultDueTime, zone), "本周五"),
            "monday" => (At(NextMonday(today), settings.DefaultDueTime, zone), "下周一"),
            _ => (At(today.AddDays(1), settings.DefaultDueTime, zone), "明天")
        };
    }

    public void Dispose()
    {
        _debounce.Stop(); _minute.Stop();
        _services.Meetings.Changed -= OnChanged;
        _surface.Dispose();
    }
}
