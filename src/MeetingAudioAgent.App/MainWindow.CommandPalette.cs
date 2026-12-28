using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private const int RecentLimit = 5;
    private const int PaletteGroupLimit = 3;
    private const string RecentSearchesFile = "recent-searches.json";
    private const string RecentMeetingsFile = "recent-meetings.json";
    private List<Guid>? _recentMeetings;
    private List<string>? _recentSearches;

    internal CommandPaletteWindow? ActiveCommandPalette { get; private set; }

    internal void OpenCommandPalette(Action? restoreFocus = null)
    {
        if (!IsVisible || !IsEnabled) return;
        if (ActiveCommandPalette is { } open)
        {
            open.FocusQuery();
            return;
        }

        var previousFocus = Keyboard.FocusedElement is DependencyObject focused && ReferenceEquals(Window.GetWindow(focused), this)
            ? Keyboard.FocusedElement : FocusManager.GetFocusedElement(this);
        IReadOnlyList<FollowUpTask> tasks = [];
        var quotes = new PaletteSearch();
        var palette = new CommandPaletteWindow(this, query => FindPaletteEntries(query, tasks, quotes), item => RunAsync(item.Execute),
            AskFromPaletteAsync, evidence => RunAsync(() => OpenCompanionEvidenceAsync(evidence)),
            () => { Navigate(AppPage.Settings); _settingsSurface?.Push("group", "minutes"); },
            () => !_services.IsReviewOnly && !HasPaletteTextService());
        ActiveCommandPalette = palette;
        palette.Query.TextChanged += LoadTasks;
        palette.Query.TextChanged += LoadQuotes;
        _services.Meetings.Changed += InvalidateQuotes;
        palette.Closed += (_, _) =>
        {
            _services.Meetings.Changed -= InvalidateQuotes;
            palette.Query.TextChanged -= LoadQuotes;
            quotes.Work?.Cancel();
            ActiveCommandPalette = null;
            if (palette.Query.Text.Trim() is { Length: > 0 } query)
                RememberPaletteValue(RecentSearches(), query, RecentSearchesFile, StringComparer.OrdinalIgnoreCase);
            if (!palette.RestoreOwnerFocus) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (!IsVisible || !IsEnabled || ActiveCommandPalette is not null) return;
                Activate();
                if (restoreFocus is not null) restoreFocus();
                else if (previousFocus is not null)
                {
                    FocusManager.SetFocusedElement(this, previousFocus);
                    Keyboard.Focus(previousFocus);
                }
            }));
        };
        palette.Show();
        palette.FocusQuery();

        void LoadQuotes(object sender, TextChangedEventArgs e) => _ = SearchQuotesAsync();
        void InvalidateQuotes(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
        {
            if (ActiveCommandPalette == palette && quotes.Query is not null)
            {
                _ = SearchQuotesAsync();
                palette.RefreshEntries(preserveSelection: true);
            }
        });

        async Task SearchQuotesAsync()
        {
            quotes.Work?.Cancel();
            quotes.Work = null;
            quotes.Hits = [];
            quotes.Error = false;
            quotes.Query = null;
            var query = palette.Query.Text.Trim();
            if (query.Length < 2 || CommandPaletteWindow.IsMeetingQuestion(query)) return;
            quotes.Query = query;
            using var work = new CancellationTokenSource();
            quotes.Work = work;
            try
            {
                await Task.Delay(80, work.Token);
                var hits = await _services.FollowUps.FindVisibleQuotesAsync(query, PaletteGroupLimit, work.Token);
                if (quotes.Work == work && !work.IsCancellationRequested) quotes.Hits = hits;
            }
            catch (OperationCanceledException) when (work.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (quotes.Work == work) quotes.Error = true;
                AppLog.Write("CommandPalette", "原话检索暂不可用 " + error.GetType().Name);
            }
            finally
            {
                if (quotes.Work == work)
                {
                    quotes.Work = null;
                    if (!work.IsCancellationRequested && palette == ActiveCommandPalette)
                        palette.RefreshEntries(preserveSelection: true);
                }
            }
        }

        async void LoadTasks(object sender, TextChangedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(palette.Query.Text)) return;
            palette.Query.TextChanged -= LoadTasks;
            using var work = new CancellationTokenSource();
            var token = work.Token;
            EventHandler cancel = (_, _) => work.Cancel();
            palette.Closed += cancel;
            try
            {
                tasks = (await Task.Run(() => _services.FollowUps.ReadStoredCenterAsync(token), token)).Tasks;
                if (!token.IsCancellationRequested) palette.RefreshEntries(preserveSelection: true);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException) { Debug.WriteLine(error.Message); }
            finally { palette.Closed -= cancel; }
        }
    }

    private static bool MatchesRecordingSearch(RecordingRow row, string query) =>
        query.Length == 0 || row.SearchText.Contains(query, StringComparison.OrdinalIgnoreCase);

    private bool HasPaletteTextService() => !_services.IsReviewOnly && _services.SettingsService.HasTextApiKey
        && !string.IsNullOrWhiteSpace(ViewModel.Settings.TextApiBaseUrl)
        && !string.IsNullOrWhiteSpace(ViewModel.Settings.TextApiModel);

    // Per-window, cancellable literal search. Keep only the three snippets being shown,
    // never an in-memory copy of every visible historical transcript.
    private sealed class PaletteSearch
    {
        internal string? Query;
        internal IReadOnlyList<FollowUpService.QuotePreview> Hits = [];
        internal CancellationTokenSource? Work;
        internal bool Error;
    }

    private IEnumerable<CommandPaletteItem> FindPaletteEntries(string query, IReadOnlyList<FollowUpTask> tasks, PaletteSearch quotes)
    {
        var isQuestion = CommandPaletteWindow.IsMeetingQuestion(query);
        var actions = MatchingEntries(PalettePages().Concat(PaletteActions()), query);
        if (query.Length == 0)
        {
            foreach (var search in RecentSearches())
                yield return new("最近搜索", search, "", () => Task.CompletedTask, Key: search) { Recall = search };
            var common = PaletteActions().OrderByDescending(item => item.Key is "start-recording" or "stop-recording");
            foreach (var action in common.Concat(PalettePages()).Take(PaletteGroupLimit))
                yield return action with { Group = "常用操作" };
        }
        else if (isQuestion)
        {
            yield return new("操作", "问会议", "Enter 提问", () => Task.CompletedTask, Key: "ask-meeting") { Question = query };
            foreach (var action in actions.Take(PaletteGroupLimit - 1)) yield return action;
        }
        var recordings = ViewModel.Recordings;
        var meetings = query.Length == 0
            ? RecentMeetings().Select(id => recordings.FirstOrDefault(row => row.Id == id && row.Meeting is not null)).OfType<RecordingRow>()
            : recordings.Where(row => row.Meeting is not null && MatchesRecordingSearch(row, query))
                .OrderBy(row => MatchRank(row.DisplayTitle, query)).ThenByDescending(row => row.Meeting!.StartUtc).Take(PaletteGroupLimit);
        foreach (var row in meetings)
        {
            var description = query.Length > 0 && MatchRank(row.DisplayTitle, query) == 2
                ? MatchingSource(row, query)
                : $"{row.CalendarDay} · {row.StateLabel}";
            yield return new(query.Length == 0 ? "最近打开的会议" : "会议", row.DisplayTitle, description,
                () => OpenMeetingAsync(row.Id), MeetingId: row.Id);
        }
        if (query.Length == 0) yield break;

        var followUps = tasks.Where(task => task.State is FollowUpTaskState.Open or FollowUpTaskState.Suggested)
            .OrderByDescending(task => task.UpdatedAtUtc)
            .Select(task => new CommandPaletteItem("跟进", task.DisplayTitle, task.Evidence.FirstOrDefault()?.MeetingTitle ?? "跟进事项",
                () => OpenPaletteFollowUpAsync(task.Id), Key: task.Id));
        foreach (var item in MatchingEntries(followUps, query).Take(PaletteGroupLimit)) yield return item;

        var people = ViewModel.Persons.Select(person => new CommandPaletteItem("人物", person.Name,
            string.IsNullOrWhiteSpace(person.AliasText) ? "人物档案" : person.AliasText,
            () => OpenPersonMemoryAsync(person.Id), Key: person.Id.ToString("N")));
        foreach (var item in MatchingEntries(people, query).Take(PaletteGroupLimit)) yield return item;
        if (query.Length >= 2 && !isQuestion)
        {
            if (quotes.Query != query || quotes.Work is not null)
                yield return new("原话", "正在查找原话…", "仅在本机检索", () => Task.CompletedTask, Key: "quote-index") { IsActionable = false };
            else if (quotes.Error)
                yield return new("原话", "会议正在更新", "请稍后再查", () => Task.CompletedTask, Key: "quote-error") { IsActionable = false };
            else foreach (var hit in quotes.Hits)
            {
                var at = hit.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (at < 0) continue;
                var from = Math.Max(0, at - 12);
                var end = Math.Min(hit.Text.Length, at + query.Length + 24);
                var snippet = (from > 0 ? "…" : "") + hit.Text[from..end] + (end < hit.Text.Length ? "…" : "");
                var time = hit.StartMs is { } ms ? $" · {ms / 60000:00}:{ms / 1000 % 60:00}" : "";
                yield return new("原话", snippet, (string.IsNullOrWhiteSpace(hit.Speaker) ? "" : hit.Speaker + " · ") + hit.Title + time,
                    () => OpenTranscriptAtAsync(hit.Meeting, hit.LineId), Key: hit.Meeting.ToString("N") + hit.LineId);
            }
        }
        if (!isQuestion)
            foreach (var action in actions.Take(PaletteGroupLimit)) yield return action;
    }

    private Task OpenPaletteFollowUpAsync(string id)
    {
        Navigate(AppPage.Assistant);
        if (Pages.SelectedIndex == (int)AppPage.Assistant)
        {
            if (_followUpsWeb is not null) _followUpsWeb.FocusCompanionTasks([id]);
            else Assistant.ShowSection("followups");
        }
        return Task.CompletedTask;
    }

    private CommandPaletteItem[] PalettePages() =>
    [
        PageEntry(AppPage.Today, "今日概览", "今日会议与待办"),
        PageEntry(AppPage.Recordings, "全部录音", "浏览和筛选录音"),
        PageEntry(AppPage.Assistant, "我的跟进", "查看待办与承诺"),
        PageEntry(AppPage.Persons, "人物", "管理人物与声纹"),
        PageEntry(AppPage.Settings, "设置", "组件与服务配置"),
        PageEntry(AppPage.Capture, "会议录音", "查看录制状态")
    ];

    private async Task<FollowUpAnswer?> AskFromPaletteAsync(string question, CancellationToken ct)
    {
        if (!HasPaletteTextService())
            return await _services.FollowUps.AskAsync(question, ct: ct);
        return await _services.FollowUps.AskWithTextAsync(
            question, _services.TextClient, TextApiConfiguration.From(ViewModel.Settings), ct);
    }

    private CommandPaletteItem PageEntry(AppPage page, string title, string description) =>
        new("操作", title, description, () => { Navigate(page); return Task.CompletedTask; }, Page: page);

    private IEnumerable<CommandPaletteItem> PaletteActions()
    {
        if (!_services.IsReviewOnly && !IsScanActive)
        {
            yield return new("操作", "导入录音文件夹", "添加本地录音来源", ImportFolderAsync, Key: "import");
            yield return new("操作", "扫描更新", "检查已添加的录音目录", ScanLocalAsync, Key: "scan");
        }
        if (_services.Capture is { } capture && CaptureHost.Content is Capture.CapturePanel)
        {
            if (capture.Current.IsRecording)
                yield return new("操作", "停止录音", "保存当前录音",
                    () => capture.Current.IsRecording ? capture.StopAsync() : Task.CompletedTask, Key: "stop-recording");
            else if (capture.Current.CanStart)
                yield return new("操作", "开始录音", "使用内置会议录音",
                    () => capture.Current.CanStart ? capture.StartManualAsync() : Task.CompletedTask, Key: "start-recording");
        }
        var latest = ViewModel.Recordings.Where(row => row.Meeting?.HasMinutes == true).MaxBy(row => row.Meeting!.StartUtc);
        if (latest is not null)
            yield return new("操作", "打开最新纪要", latest.DisplayTitle, () => OpenMeetingAsync(latest.Id), Key: "latest-minutes");
        if (_pipEnabled)
        {
            yield return new("操作", _pipPresentation ? "结束 Pip 演示模式" : "开启 Pip 演示模式", "演示时手动收起 Pip 角色",
                () => { SetPipPresentation(!_pipPresentation); return Task.CompletedTask; }, Key: "pip-presentation");
            if (_pipHiddenUntil > DateTimeOffset.UtcNow)
                yield return new("操作", "恢复悬浮 Pip", "结束一小时暂停",
                    () => { _pipHiddenUntil = null; UpdateFloatingPip(); return Task.CompletedTask; }, Key: "pip-resume");
        }
    }

    private static IEnumerable<CommandPaletteItem> MatchingEntries(IEnumerable<CommandPaletteItem> entries, string query) =>
        query.Length == 0 ? entries : entries.Where(item => MatchRank(item.Title, query) < 2 ||
            item.Description.Contains(query, StringComparison.OrdinalIgnoreCase)).OrderBy(item => MatchRank(item.Title, query));

    private static int MatchRank(string title, string query) => title.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 :
        title.Contains(query, StringComparison.OrdinalIgnoreCase) ? 1 : 2;

    private static string MatchingSource(RecordingRow row, string query)
    {
        if (row.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) return row.Name;
        var path = row.Model.SourcePath;
        var source = path is not null && path.Contains(query, StringComparison.OrdinalIgnoreCase) ? path : row.SearchText;
        var start = Math.Max(0, source.IndexOf(query, StringComparison.OrdinalIgnoreCase) - 8);
        return start > 0 ? "…" + source[start..] : source;
    }

    private List<string> RecentSearches() => _recentSearches ??= ReadPaletteHistory<string>(RecentSearchesFile)
        .Where(text => !string.IsNullOrWhiteSpace(text)).Distinct(StringComparer.OrdinalIgnoreCase).Take(RecentLimit).ToList();

    private List<Guid> RecentMeetings() => _recentMeetings ??= ReadPaletteHistory<Guid>(RecentMeetingsFile)
        .Where(id => id != Guid.Empty).Distinct().Take(RecentLimit).ToList();

    private T[] ReadPaletteHistory<T>(string fileName)
    {
        if (_services.IsReviewOnly) return [];
        try
        {
            var path = Path.Combine(_services.Paths.DataRoot, fileName);
            if (File.Exists(path)) return JsonSerializer.Deserialize<T[]>(File.ReadAllText(path)) ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Debug.WriteLine("Unable to read palette history: " + error.Message);
        }
        return [];
    }

    private void RememberOpenedMeeting(Guid id) => RememberPaletteValue(RecentMeetings(), id, RecentMeetingsFile);

    private void RememberPaletteValue<T>(List<T> recent, T value, string fileName, IEqualityComparer<T>? comparer = null)
    {
        comparer ??= EqualityComparer<T>.Default;
        if (recent.Count > 0 && EqualityComparer<T>.Default.Equals(recent[0], value)) return;
        recent.RemoveAll(item => comparer.Equals(item, value));
        recent.Insert(0, value);
        if (recent.Count > RecentLimit) recent.RemoveAt(RecentLimit);
        if (_services.IsReviewOnly) return;
        try
        {
            var path = Path.Combine(_services.Paths.DataRoot, fileName);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(recent));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine("Unable to save palette history: " + error.Message);
        }
    }
}
