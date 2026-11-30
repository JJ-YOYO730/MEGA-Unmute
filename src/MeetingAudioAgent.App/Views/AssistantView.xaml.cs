using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Meetings;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App.Views;

public partial class AssistantView : System.Windows.Controls.UserControl
{
    private AppServices? _services;
    private Func<Func<Task>, Task> _run = null!;
    private Func<Guid, Task> _openMeeting = null!;
    private Func<Guid, string, bool, Task> _openEvidence = null!;
    private Func<Task> _openMe = null!;
    private FollowUpCenter? _center;
    private Task _refresh = Task.CompletedTask;
    private Task _interaction = Task.CompletedTask;
    private long _evidenceRevision;
    private long _refreshRevision;
    private bool _trayEnabled;
    private DateOnly? _renderedDay;
    private DateTimeOffset? _nextReminderChange;
    internal event EventHandler? RemindersChanged;
    internal long DesktopReminderRevision { get; private set; }
    internal bool IsWritingReminderSettings { get; private set; }

    private bool CanEdit => _center is not null && _services?.IsReviewOnly == false;
    private DateTimeOffset UtcNow => _services?.FollowUps.UtcNow ?? DateTimeOffset.UtcNow;
    private TimeZoneInfo Zone => MeetingTime.GetTimeZone(_center?.Settings.TimeZoneId);
    private DateOnly Today => DateOnly.FromDateTime(Local(UtcNow).DateTime);
    private DateTimeOffset Local(DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, Zone);
    private string ZoneLabel => Zone.Id is "Asia/Shanghai" or "China Standard Time" ? "北京时间" : Zone.DisplayName;

    public AssistantView()
    {
        InitializeComponent();
        IsVisibleChanged += async (_, _) =>
        {
            if (IsVisible) await RefreshWhenOpenedAsync();
            else InvalidateEvidence(keepLists: _center is not null);
        };
    }

    internal void Connect(AppServices services, Func<Func<Task>, Task> run, Func<Guid, Task> openMeeting,
        Func<Guid, string, bool, Task> openEvidence, Func<Task> openMe, bool trayEnabled)
    {
        _services = services;
        _run = run;
        _openMeeting = openMeeting;
        _openEvidence = openEvidence;
        _openMe = openMe;
        _trayEnabled = trayEnabled;
        PlanEditor.Visibility = services.IsReviewOnly ? Visibility.Collapsed : Visibility.Visible;
        OptionsButton.Visibility = services.IsReviewOnly ? Visibility.Collapsed : Visibility.Visible;
        if (services.IsReviewOnly) ShowNotice("离线预览可以查看跟进、会前回顾和会议原话。", StatusTone.Info);
        if (IsVisible) _ = RefreshWhenOpenedAsync();
    }

    private async Task RefreshWhenOpenedAsync()
    {
        if (_services is null) return;
        try { await RefreshAsync(); }
        catch (Exception ex)
        {
            if (IsVisible) ShowNotice("未能读取跟进。" + ex.Message, StatusTone.Error);
        }
    }

    internal Task RefreshAsync()
    {
        if (!_refresh.IsCompleted && _refreshRevision == _evidenceRevision) return _refresh;
        // Keep the last rendered follow-ups on screen while fresh data loads; every render replaces its section.
        InvalidateEvidence(keepLists: _center is not null);
        _refreshRevision = _evidenceRevision;
        return _refresh = LoadCenterAsync(_refreshRevision);
    }

    private async Task LoadCenterAsync(long revision)
    {
        if (_services is not { } services) return;
        var (center, meetings) = await Task.Run(async () =>
        {
            var followUps = await services.FollowUps.GetCenterAsync();
            var availableMeetings = await services.Meetings.GetMeetingSummariesAsync();
            return (followUps, availableMeetings);
        });
        if (revision != _evidenceRevision) return;
        _center = center;
        RenderIdentity();
        RenderFollowUps();
        RenderMeetingOptions(meetings);
        RenderSchedule();
        RemindersChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void RefreshReminderClock()
    {
        if (_center is null || _renderedDay is null || !IsVisible) return;
        if (_renderedDay != Today) RenderFollowUps();
        else if (_nextReminderChange is { } change && UtcNow >= change) RenderReminders();
    }

    private void InvalidateEvidence(bool keepLists = false)
    {
        _evidenceRevision++;
        ClearAnswer();
        ClearPreparation();
        if (keepLists) return;
        Suggestions.Children.Clear();
        Promised.Children.Clear();
        Waiting.Children.Clear();
        HistoryItems.Children.Clear();
        History.Visibility = Visibility.Collapsed;
        Reminders.Children.Clear();
        ReminderSummary.Text = "正在读取跟进…";
        _taskCards.Clear();
        _renderedDay = null;
    }

    private Task InteractAsync(Func<Task> operation)
    {
        if (_services is null || !_interaction.IsCompleted) return _interaction;
        return _interaction = _run(async () =>
        {
            if (!_refresh.IsCompleted) await _refresh;
            await operation();
        });
    }

    internal async Task WaitForInteractionAsync()
    {
        await _interaction;
        await _refresh;
    }

    private async Task WriteReminderChangeAsync(Func<Task> write)
    {
        IsWritingReminderSettings = true;
        DesktopReminderRevision++;
        try { await Task.Run(write); }
        finally
        {
            IsWritingReminderSettings = false;
            RemindersChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await InteractAsync(RefreshAsync);

    private async void OpenMe_Click(object sender, RoutedEventArgs e) => await _openMe();
    internal void ShowSection(string name) => Sections.SelectedItem = name switch
    {
        "prep" => PreparationTab,
        "ask" => AskTab,
        "profile" => ProfileTab,
        _ => FollowUpTab
    };
    internal void ShowStandaloneSection(string name)
    {
        ShowSection(name);
        foreach (var tab in Sections.Items.OfType<TabItem>().Where(tab => tab != Sections.SelectedItem).ToArray())
            Sections.Items.Remove(tab);
    }

    private void ShowNotice(string message, StatusTone tone)
    {
        Notice.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        UiFeedback.Show(Notice, message, tone == StatusTone.Success ? StatusTone.Info : tone);
    }

    private static TextBlock Body(string value, string style = "BodyText", Thickness? margin = null)
    {
        var text = new TextBlock { Text = value, Margin = margin ?? new Thickness(0, 0, 0, 6) };
        text.SetResourceReference(StyleProperty, style);
        return text;
    }

    private Button ActionButton(string label, Func<Task> action, string style = "Quiet", string? description = null)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 8, 4) };
        button.SetResourceReference(StyleProperty, style);
        if (description is not null) AutomationProperties.SetHelpText(button, description);
        button.Click += async (_, _) => await InteractAsync(action);
        return button;
    }

    private static Border Card(StackPanel content)
    {
        var card = new Border { Child = content, Padding = new Thickness(15, 12, 15, 10), Margin = new Thickness(0, 0, 0, 9) };
        card.SetResourceReference(StyleProperty, "Panel");
        return card;
    }

    private FrameworkElement EvidenceBlock(FollowUpEvidence evidence, bool includeContext = false)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var source = string.Join(" · ", new[]
        {
            evidence.MeetingTitle,
            evidence.Speaker,
            evidence.SpokenAt is { } at ? Local(at).ToString("M月d日 HH:mm", CultureInfo.InvariantCulture) : "",
            evidence.StartMs is { } ms ? "录音 " + MainViewModel.FormatTime(ms) : ""
        }.Where(value => !string.IsNullOrWhiteSpace(value)));
        panel.Children.Add(Body(source, "Caption"));
        if (!evidence.SourceAvailable)
        {
            if (!evidence.SourceMeetingDeleted) panel.Children.Add(Body("这条引用在当前转写中已不可用。", "Caption"));
            return panel;
        }
        if (includeContext && !string.IsNullOrWhiteSpace(evidence.ContextBefore))
            panel.Children.Add(Body("前一句 · " + evidence.ContextBefore, "Caption"));
        panel.Children.Add(Body(evidence.OriginalText));
        if (includeContext && !string.IsNullOrWhiteSpace(evidence.ContextAfter))
            panel.Children.Add(Body("后一句 · " + evidence.ContextAfter, "Caption"));

        var links = new WrapPanel();
        if (evidence.UtteranceId != Guid.Empty)
        {
            var id = evidence.UtteranceId.ToString("N");
            links.Children.Add(ActionButton("查看原话", () => _openEvidence(evidence.MeetingId, id, false), description: source));
            if (evidence.StartMs is { } start && evidence.EndMs is { } end && end > start)
                links.Children.Add(ActionButton("试听这句", () => _openEvidence(evidence.MeetingId, id, true), description: source));
        }
        links.Children.Add(ActionButton("打开来源会议", () => _openMeeting(evidence.MeetingId), description: evidence.MeetingTitle));
        panel.Children.Add(links);
        return panel;
    }

    internal static bool TryClock(string input, out TimeOnly time) => TimeOnly.TryParseExact(input.Trim(),
        ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    internal static bool TryResolveDateTime(DateTime? selectedDate, string input, TimeZoneInfo zone,
        out DateTimeOffset utc, out string message)
    {
        utc = default;
        if (selectedDate is not { } date || !TryClock(input, out var time))
        {
            message = "请选择日期并输入 24 小时制时间，例如 09:30。";
            return false;
        }
        var local = DateOnly.FromDateTime(date).ToDateTime(time);
        if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local))
        {
            message = "这个时间处于时钟切换区间，请选择另一个时刻。";
            return false;
        }
        try { utc = new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime(); }
        catch (ArgumentException)
        {
            message = "该日期和时间超出可保存的范围。";
            return false;
        }
        message = "";
        return true;
    }
}
