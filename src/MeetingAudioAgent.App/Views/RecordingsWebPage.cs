using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Threading;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App.Views;

/// <summary>Operations the web 全部录音 delegates to the main window (shared with the native list).</summary>
internal sealed record RecordingsWebActions(
    Func<IReadOnlyCollection<Guid>, Task> Start,
    Func<IReadOnlyCollection<Guid>, Task> Confirm,
    Func<IReadOnlyCollection<Guid>, Task<bool>> Merge,
    Func<IReadOnlyCollection<Guid>, Task<bool>> RetryFailed,
    Func<Guid, Task<bool>> Retranscribe,
    Func<Guid, Task> OpenMeeting,
    Func<Guid, Task> OpenTranscript,
    Func<Task> Import,
    Func<Task> Scan,
    Func<bool> ScanActive,
    Action TogglePause,
    Func<bool, bool> SetAutoRun,
    Action OpenProcessingSettings,
    Func<bool, Task> RetryMinutes,
    Func<Task> Continuations,
    Func<Task> ImportReport,
    Action OpenCapture,
    Action<string> SearchChanged,
    Func<RecordingVisibility, IReadOnlyList<RecordingRow>> Excluded,
    Func<IReadOnlyCollection<Guid>, Task> Delete,
    Func<Guid, Task> Restore,
    Func<Guid, Task> RestoreAndTranscribe,
    Func<Guid, Task> Purge,
    Func<Guid, Task> UndoTitle,
    Func<RecordingsWebInfo> Info);

/// <summary>Main-window facts the page shows next to the list.</summary>
internal sealed record RecordingsWebInfo(string QueueText, bool Paused, bool CanTogglePause, bool QueueWarn,
    int Continuations, bool ImportReport, string ScanSummary);

/// <summary>
/// The web 全部录音. Rows come from <see cref="MainViewModel.Recordings"/>; every action reuses the main window's
/// handlers, so queueing, confirmation and import rules stay identical to the native list.
/// </summary>
internal sealed class RecordingsWebPage : IDisposable
{
    private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");
    private readonly AppServices _services;
    private readonly MainViewModel _vm;
    private readonly RecordingsWebActions _actions;
    private readonly Grid _host;
    private readonly WebSurface _surface;
    private readonly DispatcherTimer _debounce;
    private readonly AudioPreviewPlayer _player = new();
    private readonly DispatcherTimer _playerPush;
    private Guid? _playingId;
    private string? _playingTitle;
    private long _resumeMs;
    private bool _paused;
    private string _search = "";
    private long _rosterRevision;
    private RecordingVisibility _visibility;
    private IReadOnlyList<Guid>? _pendingFocus;

    public event EventHandler? Unavailable;

    public RecordingsWebPage(Grid host, AppServices services, MainViewModel vm, RecordingsWebActions actions)
    {
        _host = host; _services = services; _vm = vm; _actions = actions;
        _surface = new WebSurface(host, Path.Combine(services.Paths.CacheDirectory, "web-ui"), "recordings.html", HandleAsync);
        _surface.PageReady += (_, _) =>
        {
            _surface.Push("search", new { text = _search });
            SetScanActive(_actions.ScanActive());
            if (_pendingFocus is { } ids) Focus(ids);
            else RequestRefresh(immediate: true);
            PushPlayer();
        };
        _surface.Failed += (_, _) => Unavailable?.Invoke(this, EventArgs.Empty);
        _debounce = new DispatcherTimer(DispatcherPriority.Background, host.Dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
        _debounce.Tick += (_, _) => { _debounce.Stop(); Push(); };
        _playerPush = new DispatcherTimer(DispatcherPriority.Background, host.Dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
        _playerPush.Tick += (_, _) => { _playerPush.Stop(); PushPlayer(); };
        _player.Changed += () => { if (!_playerPush.IsEnabled) _playerPush.Start(); };
        host.IsVisibleChanged += (_, _) =>
        {
            if (host.IsVisible) RequestRefresh(immediate: true);
            else StopPlayback();
        };
        vm.Refreshed += OnRefreshed;
    }

    public string? FailureReason => _surface.FailureReason;
    public Task StartAsync() => _surface.StartAsync();
    internal Task CaptureAsync(string path) => _surface.CaptureAsync(path);
    internal Task<string> EvalAsync(string script) => _surface.EvalAsync(script);
    internal Task PressControlKAsync() => _surface.PressControlKAsync();
    internal bool IsShown => _host.IsVisible && _surface.IsReady;

    public void SetScanActive(bool active)
    {
        if (_surface.IsReady) _surface.Push("scan-active", new { active });
    }

    private void OnRefreshed(object? sender, EventArgs e)
    {
        _rosterRevision++;
        RequestRefresh();
    }

    public void RequestRefresh(bool immediate = false)
    {
        if (!_host.IsVisible || !_surface.IsReady) return;
        if (immediate) { _debounce.Stop(); Push(); }
        else if (!_debounce.IsEnabled) _debounce.Start();
    }

    public void SetSearch(string text)
    {
        if (_search == text) return;
        _search = text;
        if (_surface.IsReady) _surface.Push("search", new { text });
    }

    public void Focus(IReadOnlyList<Guid> ids)
    {
        if (ids.Count == 0) return;
        if (!_surface.IsReady)
        {
            _pendingFocus = ids;
            return;
        }
        _pendingFocus = null;
        _visibility = RecordingVisibility.Library;
        Push();
        _surface.Push("focus", new { ids });
    }

    /* ===================== state ===================== */

    private void Push()
    {
        try { _surface.Push("recordings", Build()); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _surface.Log("recordings state failed: " + error);
            _surface.Push("list-error", new { text = "录音列表刷新未完成：" + error.Message, tone = "error" });
        }
    }

    private object Build()
    {
        var library = _visibility == RecordingVisibility.Library;
        var filtered = _actions.Excluded(RecordingVisibility.Filtered);
        var recentlyDeleted = _actions.Excluded(RecordingVisibility.RecentlyDeleted);
        IReadOnlyList<RecordingRow> rows = library ? _vm.Recordings : _actions.Excluded(_visibility);
        var info = _actions.Info();
        var automatic = _vm.SettingsService.AutomaticState(_vm.Settings, info.Paused, _services.IsReviewOnly);
        var failures = rows.Where(row => row.Meeting?.Status == MinutesJobState.Failed)
            .Select(row => row.Meeting!).ToList();
        var quota = failures.Where(row => row.QuotaFailure).ToList();
        var prior = rows.Select(row => row.Meeting?.PreviousService).OfType<PreviousTextAttempt>().ToArray();
        var now = DateTimeOffset.UtcNow;
        var priorResets = prior.Select(item => item.ResetAt).OfType<DateTimeOffset>().Where(at => at > now)
            .Distinct().Order().ToArray();
        var resets = quota.Select(row => row.QuotaResetAt).OfType<DateTimeOffset>().Where(at => at > now)
            .Distinct().Order().ToArray();
        var reset = resets.Length switch
        {
            0 => null,
            1 => $"服务商预计 {resets[0].ToLocalTime():yyyy-MM-dd HH:mm} 恢复额度（本地时间）",
            _ => $"服务商预计最早 {resets[0].ToLocalTime():yyyy-MM-dd HH:mm} 恢复，具体以各场提示为准"
        };
        var zone = MeetingTime.GetTimeZone(_vm.Settings.MeetingsTimeZoneId);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, zone).DateTime);
        var hasWork = rows.Any(r => Running(r) || r.Model.State == RecordingState.Queued);
        return new
        {
            readOnly = _services.IsReviewOnly,
            hasCapture = _services.Capture is not null,
            rosterRevision = _rosterRevision,
            collection = CollectionName(_visibility),
            filteredCount = filtered.Count,
            deletedCount = recentlyDeleted.Count,
            autoRun = automatic.Enabled, autoLabel = automatic.Label, autoHint = automatic.Details,
            needsSetup = automatic.NeedsSetup,
            previousMinutes = !library || _services.IsReviewOnly || prior.Length == 0 ? null : new
            {
                count = prior.Length, quota = prior.Count(item => item.Quota), uncertain = prior.Count(item => item.Uncertain),
                reset = priorResets.Length == 1 ? $"原服务预计 {priorResets[0].ToLocalTime():yyyy-MM-dd HH:mm} 恢复额度（本地时间）" : null
            },
            failedMinutes = !library || _services.IsReviewOnly || failures.Count == 0 ? null : new
            {
                count = failures.Count, quota = quota.Count, reset,
                retryable = failures.Count(row => row.CanRetryFailedMinutes),
                retryableQuota = quota.Count(row => row.CanRetryFailedMinutes)
            },
            queue = !library || _services.IsReviewOnly || !(hasWork || info.Paused || info.QueueWarn) ? null
                : new { text = info.QueueText.Replace("\n", " · "), paused = info.Paused, canTogglePause = info.CanTogglePause, warn = info.QueueWarn || info.Paused },
            continuations = library ? info.Continuations : 0,
            importReport = library && info.ImportReport,
            scanSummary = library && info.ImportReport ? info.ScanSummary.Split('\n')[0] : null,
            rows = rows.Select(r => Row(r, today)).ToArray()
        };
    }

    private static string CollectionName(RecordingVisibility visibility) => visibility switch
    {
        RecordingVisibility.Filtered => "filtered",
        RecordingVisibility.RecentlyDeleted => "deleted",
        _ => "library"
    };

    private static bool Running(RecordingRow r) => r.Model.State is RecordingState.Preprocessing or RecordingState.Transcribing or RecordingState.Matching
        || r.Meeting?.Status is MinutesJobState.Queued or MinutesJobState.Generating;

    private static bool Todo(RecordingRow r) => r.Model.State is RecordingState.Discovered or RecordingState.WaitingStable or RecordingState.WaitingConfirmation or RecordingState.Queued
        || r.Model.State == RecordingState.Ready && MainWindow.CanStartRow(r) || r.Meeting?.Status == MinutesJobState.Queued
        || r.Model.State == RecordingState.Completed && r.Meeting is { Status: MinutesJobState.NotRequested };

    internal static string WeekGroup(DateOnly? day, DateOnly today)
    {
        int monday = today.DayNumber - ((int)today.DayOfWeek + 6) % 7;
        return day is null || day.Value.DayNumber >= monday + 7 ? "日期待核对"
            : day.Value.DayNumber >= monday ? "本周" : day.Value.DayNumber >= monday - 7 ? "上周" : "更早";
    }

    private object Row(RecordingRow r, DateOnly today)
    {
        var library = _visibility == RecordingVisibility.Library;
        var running = Running(r);
        double? percent = null;
        if (r.Model.State is RecordingState.Preprocessing or RecordingState.Transcribing or RecordingState.Matching or RecordingState.Partial && r.Model.TotalChunks > 0)
            percent = r.Model.CompletedChunks / (double)r.Model.TotalChunks;
        else if (r.EstimatedProgress is { } estimate && running)
            percent = estimate.PercentAt(DateTimeOffset.UtcNow) / 100.0;
        var day = r.LocalRecordingTime is { } local ? DateOnly.FromDateTime(local.DateTime) : (DateOnly?)null;
        var dayLabel = day is not { } d ? "日期未知"
            : d == today ? "今天" : d == today.AddDays(-1) ? "昨天"
            : d.ToString(d.Year == today.Year ? "M月d日" : "yyyy年M月d日", Chinese);
        var error = r.Model.Error ?? r.Meeting?.Error;
        var tone = r.HasProblem ? "warn" : running || r.Model.State == RecordingState.Queued ? "run" : r.IsComplete ? "ok" : "";
        var hasTranscript = r.Model.TotalChunks > 0 && r.Model.CompletedChunks > 0 || r.Model.State is RecordingState.Completed or RecordingState.Partial;
        var mergeBlockReason = !library ? "仅可合并录音库中的录音。"
            : r.Model.SegmentRecordingIds is not null ? "合并会议不能再次作为分段。"
            : r.Model.ContentHash is null ? "请等待录音文件校验完成。"
            : r.Model.State is not (RecordingState.Ready or RecordingState.Completed) ? "仅可合并可开始转写或已完成转写的录音。"
            : null;
        return new
        {
            id = r.Id,
            title = r.DisplayTitle,
            sourceLabel = r.SourceLabel,
            canUndoTitle = r.Meeting?.CanUndoTitleBackfill == true,
            name = r.Name,
            detail = r.Detail,
            error = error is not null,
            week = WeekGroup(day, today),
            dayLabel,
            time = r.LocalRecordingTime?.ToString("HH:mm") ?? "—",
            duration = r.Duration,
            state = r.StateLabel,
            progressText = r.Progress is "—" ? null : r.Progress,
            percent,
            tone,
            canStart = library && MainWindow.CanStartRow(r),
            canConfirm = library && MainWindow.CanConfirmRow(r),
            canMerge = mergeBlockReason is null,
            mergeBlockReason,
            canRetryFailed = library && r.Model.CanRetryFailed,
            canRetranscribe = library && r.Model.CanRetranscribe,
            canPlay = library && (hasTranscript || r.Model.SnapshotPath is { Length: > 0 } path && File.Exists(path)),
            canDelete = r.Model.DeletionBlockReason is null,
            deletionBlockReason = r.Model.DeletionBlockReason,
            hasTranscript,
            hasMeeting = r.Meeting is not null,
            todo = Todo(r),
            problem = r.HasProblem,
            previousService = r.Meeting?.PreviousService is not null,
            complete = r.IsComplete,
            running,
            search = r.SearchText
        };
    }

    /* ===================== playback ===================== */

    private async Task PlayAsync(Guid id)
    {
        var row = _vm.Recordings.FirstOrDefault(r => r.Id == id) ?? throw new InvalidOperationException("录音已变化，请刷新后再试。");
        _player.Stop();
        _playingId = id; _playingTitle = row.DisplayTitle; _paused = false; _resumeMs = 0;
        var tracks = await Task.Run(() => Tracks(row));
        if (_playingId != id) return;
        _player.Play(tracks, _services.Engine.DecodePlaybackFileAsync);
        PushPlayer();
    }

    private IReadOnlyList<TranscriptPlaybackTrack> Tracks(RecordingRow row)
    {
        try
        {
            var tracks = _services.Engine.GetTranscriptPlaybackTracks(row.Id);
            if (tracks.Count > 0) return tracks;
        }
        catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException or IOException) { }
        if (row.Model.SnapshotPath is { Length: > 0 } path && File.Exists(path))
            return [new TranscriptPlaybackTrack(path, 0, row.Model.DurationMs) { CenterCaptureChannels = row.Model.ChannelLayout == CaptureChannelLayout.LeftMicrophoneRightComputer }];
        throw new InvalidOperationException("这条录音暂时没有可试听的音频。");
    }

    private async Task PlayerAsync(string command, long ms)
    {
        if (_playingId is not { } id) return;
        switch (command)
        {
            case "stop": StopPlayback(); break;
            case "seek":
                if (_paused) { _resumeMs = Math.Max(0, ms); PushPlayer(); }
                else _player.Seek(Math.Max(0, ms));
                break;
            case "toggle":
                if (!_paused && (_player.IsActive || _player.IsOpening))
                {
                    // The preview player has no pause: remember the position and stop.
                    _resumeMs = _player.PositionMs; _paused = true;
                    _player.Stop();
                }
                else
                {
                    // Resume after a pause, or play again from the start once playback has ended.
                    var row = _vm.Recordings.FirstOrDefault(r => r.Id == id) ?? throw new InvalidOperationException("录音已变化。");
                    var tracks = await Task.Run(() => Tracks(row));
                    var from = _paused ? _resumeMs : 0;
                    _paused = false;
                    _player.Play(tracks, _services.Engine.DecodePlaybackFileAsync, null, from);
                }
                break;
        }
        PushPlayer();
    }

    private void StopPlayback()
    {
        _playingId = null; _paused = false; _resumeMs = 0;
        _player.Stop();
        PushPlayer();
    }

    internal void StopPlayback(IReadOnlyCollection<Guid> ids)
    {
        if (_playingId is { } id && ids.Contains(id)) StopPlayback();
    }

    private void PushPlayer()
    {
        if (!_surface.IsReady) return;
        var active = _playingId is not null;
        _surface.Push("player", new
        {
            active,
            id = _playingId,
            title = _playingTitle,
            opening = _player.IsOpening,
            playing = active && !_paused && (_player.IsActive || _player.IsOpening),
            positionMs = _paused ? _resumeMs : _player.PositionMs,
            endMs = _player.EndMs ?? _vm.Recordings.FirstOrDefault(r => r.Id == _playingId)?.Model.DurationMs,
            error = _player.Error
        });
    }

    /* ===================== actions ===================== */

    private async Task<object?> HandleAsync(string method, JsonElement args)
    {
        Guid Id() => args.TryGetProperty("id", out var v) && Guid.TryParse(v.GetString(), out var g) ? g : throw new ArgumentException("缺少录音。");
        Guid[] Ids() => args.TryGetProperty("ids", out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => Guid.TryParse(x.GetString(), out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToArray() : [];
        switch (method)
        {
            case "participants":
                var meetingId = Id();
                if (!_host.IsVisible || _visibility != RecordingVisibility.Library ||
                    !_vm.Recordings.Any(row => row.Id == meetingId && row.Meeting is not null)) return null;
                return await Task.Run(async () =>
                {
                    var source = (await _services.Meetings.GetMeetingAsync(meetingId)).Source;
                    var people = MeetingParticipants.From(source).Speakers;
                    var names = people.Where(person => person.Kind == MeetingParticipantKind.Named).Select(person => person.Name).ToArray();
                    var unknownCount = people.Count(person => person.Kind == MeetingParticipantKind.Anonymous);
                    var hasPending = people.Any(person => person.Kind is MeetingParticipantKind.Pending or MeetingParticipantKind.Unassigned);
                    return new { names, unknownCount, hasPending };
                });
            case "open-meeting": await _actions.OpenMeeting(Id()); return null;
            case "open-transcript": await _actions.OpenTranscript(Id()); return null;
            case "play": await PlayAsync(Id()); return null;
            case "player":
                await PlayerAsync(args.TryGetProperty("cmd", out var c) ? c.GetString() ?? "" : "", args.TryGetProperty("ms", out var m) && m.ValueKind == JsonValueKind.Number ? m.GetInt64() : 0);
                return null;
            case "capture-open": _actions.OpenCapture(); return null;
            case "import-report": await _actions.ImportReport(); return null;
            case "set-collection":
                var next = args.TryGetProperty("collection", out var collection) ? collection.GetString() switch
                {
                    "filtered" => RecordingVisibility.Filtered,
                    "deleted" => RecordingVisibility.RecentlyDeleted,
                    _ => RecordingVisibility.Library
                } : RecordingVisibility.Library;
                if (_visibility != next) StopPlayback();
                _visibility = next;
                RequestRefresh(immediate: true);
                return null;
            case "set-search":
                if (_host.IsVisible && args.ValueKind == JsonValueKind.Object && args.TryGetProperty("text", out var search)
                    && search.ValueKind == JsonValueKind.String && search.GetString() is { } text && _search != text)
                {
                    _search = text;
                    _actions.SearchChanged(text);
                }
                return null;
        }
        if (_services.IsReviewOnly) throw new InvalidOperationException("离线预览中不能处理录音。");
        if (method is "merge" or "retry-failed" or "retry-minutes" or "retry-quota-minutes" or "retranscribe" && (!_host.IsVisible || _visibility != RecordingVisibility.Library))
            return false;
        switch (method)
        {
            case "start": await _actions.Start(Ids()); break;
            case "confirm": await _actions.Confirm(Ids()); break;
            case "merge": return await _actions.Merge(Ids());
            case "retry-failed": return await _actions.RetryFailed(Ids());
            case "retry-minutes": await _actions.RetryMinutes(false); break;
            case "retry-quota-minutes": await _actions.RetryMinutes(true); break;
            case "processing-settings": _actions.OpenProcessingSettings(); break;
            case "retranscribe": return await _actions.Retranscribe(Id());
            case "import": await _actions.Import(); break;
            case "scan": await _actions.Scan(); break;
            case "pause-toggle": _actions.TogglePause(); break;
            case "auto": _actions.SetAutoRun(args.TryGetProperty("on", out var on) && on.ValueKind == JsonValueKind.True); break;
            case "continuations": await _actions.Continuations(); break;
            case "delete":
                await _actions.Delete(Ids());
                break;
            case "restore-transcribe":
                await _actions.RestoreAndTranscribe(Id());
                break;
            case "restore":
                await _actions.Restore(Id());
                break;
            case "purge":
                await _actions.Purge(Id());
                break;
            case "undo-title":
                await _actions.UndoTitle(Id());
                break;
            default: throw new InvalidOperationException("未知操作：" + method);
        }
        RequestRefresh(immediate: true);
        return null;
    }

    public void Dispose()
    {
        _debounce.Stop(); _playerPush.Stop();
        _vm.Refreshed -= OnRefreshed;
        _player.Stop();
        _surface.Dispose();
    }
}
