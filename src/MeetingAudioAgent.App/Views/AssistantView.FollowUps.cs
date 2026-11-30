using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MeetingAudioAgent.App.Presentation;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using MeetingAudioAgent.Core.Assistant;

namespace MeetingAudioAgent.App.Views;

public partial class AssistantView
{
    private readonly Dictionary<string, FrameworkElement> _taskCards = new(StringComparer.Ordinal);

    private void RenderIdentity()
    {
        var center = _center!;
        var selected = IdentityBox.SelectedValue;
        IdentityBox.ItemsSource = center.Persons;
        IdentityBox.SelectedValue = selected ?? center.Settings.SelfPersonId;
        if (IdentityBox.SelectedIndex == -1) IdentityBox.SelectedValue = center.Settings.SelfPersonId;
        IdentityBox.IsEnabled = CanEdit && center.Persons.Count > 0;
        var self = center.Persons.FirstOrDefault(person => person.Id == center.Settings.SelfPersonId);
        OptionsButton.IsEnabled = CanEdit && (!center.Settings.SelfPersonId.HasValue || self is not null);
        IdentityHint.Text = self is not null ? "" : center.Persons.Count == 0 ? "可以在「人物」中新建本人的档案。"
            : center.Settings.SelfPersonId.HasValue ? "原档案已不可用，请选择本人的人物档案。" : "";
        UpdateIdentityButton();
    }

    private void IdentityBox_Changed(object sender, SelectionChangedEventArgs e) => UpdateIdentityButton();

    private void UpdateIdentityButton()
    {
        if (ChooseSelf is null) return;
        ChooseSelf.IsEnabled = CanEdit && IdentityBox.SelectedValue is Guid selected && selected != _center!.Settings.SelfPersonId;
    }

    private async void ChooseSelf_Click(object sender, RoutedEventArgs e)
    {
        if (IdentityBox.SelectedValue is not Guid selected) return;
        await InteractAsync(async () =>
        {
            if (!CanEdit) return;
            var settings = _center!.Settings with { SelfPersonId = selected };
            await WriteReminderChangeAsync(() => _services!.FollowUps.SaveSettingsAsync(settings));
            await RefreshAsync();
            ShowNotice("已保存我的人物档案。", StatusTone.Success);
        });
    }

    private async void ReminderSettings_Click(object sender, RoutedEventArgs e) => await OpenReminderSettingsAsync();

    internal Task OpenReminderSettingsAsync(Window? owner = null) => InteractAsync(async () =>
    {
        if (_services is not { IsReviewOnly: false } services) return;
        var current = (await services.FollowUps.ReadStoredCenterAsync()).Settings;
        var details = _trayEnabled
            ? $"{App.ProductName} 在窗口或托盘运行时，会在工作时段显示桌面提醒。退出后再次打开可查看到期事项。"
            : "可以在「近期提醒」查看到期事项。桌面提醒需要在托盘运行。";
        if (!current.SelfPersonId.HasValue && _trayEnabled) details += " 选择本人的档案后，可启用桌面提醒。";
        var dialog = new AssistantEditorDialog(AssistantEditMode.Settings, current, () => UtcNow,
            details: details, trayEnabled: _trayEnabled);
        if (!ShowEditor(dialog, owner) || dialog.SettingsResult is not { } settings) return;
        await WriteReminderChangeAsync(() => _services!.FollowUps.SaveSettingsAsync(settings));
        await RefreshAsync();
        ShowNotice("已保存提醒设置。", StatusTone.Success);
    });

    private void RenderFollowUps()
    {
        var center = _center!;
        _renderedDay = Today;
        _taskCards.Clear();
        var suggested = center.Tasks.Where(task => task.State == FollowUpTaskState.Suggested).ToArray();
        Suggestions.Children.Clear();
        if (suggested.Length + center.Updates.Count > 0)
        {
            AddSectionHeading(Suggestions, "待确认的建议");
            foreach (var task in suggested) Suggestions.Children.Add(TaskCard(task));
            foreach (var update in center.Updates) Suggestions.Children.Add(UpdateCard(update));
        }

        var open = center.Tasks.Where(task => task.State == FollowUpTaskState.Open)
            .OrderBy(task => task.DueUtc ?? DateTimeOffset.MaxValue).ThenByDescending(task => task.UpdatedAtUtc).ToArray();
        RenderTaskSection(Promised, "我答应的", open.Where(task => task.Direction == FollowUpDirection.Promised), "还没有确认自己要做的事项。");
        RenderTaskSection(Waiting, "我在等的", open.Where(task => task.Direction == FollowUpDirection.Waiting), "还没有确认需要等待他人交付的事项。");

        HistoryItems.Children.Clear();
        var history = center.Tasks.Where(task => task.State is FollowUpTaskState.Completed or FollowUpTaskState.Archived or FollowUpTaskState.Dismissed)
            .OrderByDescending(task => task.UpdatedAtUtc).ToArray();
        History.Visibility = history.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        History.Header = "跟进记录";
        foreach (var task in history) HistoryItems.Children.Add(TaskCard(task));
        RenderReminders();
    }

    private void RenderTaskSection(StackPanel area, string label, IEnumerable<FollowUpTask> tasks, string empty)
    {
        var items = tasks.ToArray();
        area.Children.Clear();
        AddSectionHeading(area, label);
        if (items.Length == 0) area.Children.Add(Body(empty, "Caption", new Thickness(0, 0, 0, 12)));
        foreach (var task in items) area.Children.Add(TaskCard(task));
    }

    private static void AddSectionHeading(StackPanel area, string label, int count = 0) => area.Children.Add(
        Body(count == 0 ? label : $"{label} · {count} 项", "SectionTitle", new Thickness(0, 4, 0, 8)));

    private void RenderReminders()
    {
        var today = Today;
        var now = UtcNow;
        var days = _center!.Tasks.Where(task => task.State == FollowUpTaskState.Open)
            .Select(task => (Task: task, At: ReminderAt(task))).Where(item => item.At.HasValue).OrderBy(item => item.At)
            .Select(item => (item.Task, At: item.At!.Value, Days: DateOnly.FromDateTime(Local(item.At.Value).DateTime).DayNumber - today.DayNumber))
            .Where(item => item.Days <= 2).ToArray();
        _nextReminderChange = days.Where(item => item.Days == 0 && item.At > now).Select(item => (DateTimeOffset?)item.At).Min();
        Reminders.Children.Clear();
        ReminderPipAvatar.Visibility = ReminderPipTime.Visibility = days.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (days.Length == 0)
        {
            ReminderSummary.Text = "今天和未来两天没有到期提醒。";
            return;
        }
        ReminderPipTime.Text = PipAvatar.At(days[0].At, Zone);
        string[] categories = ["逾期", "今天", "明天", "后天"];
        var counts = days.GroupBy(item => Math.Max(-1, item.Days))
            .Select(group => $"{categories[group.Key + 1]} {group.Count()} 项");
        ReminderSummary.Text = string.Join(" · ", counts);
        foreach (var (task, at, delta) in days)
        {
            var when = delta == 0 && at <= now ? FormattableString.Invariant($"今天已到期 {Local(at):HH:mm}") : RelativeTime(at);
            var row = ActionButton(when + " · " + task.Title, () =>
            {
                if (_taskCards.TryGetValue(task.Id, out var card)) card.BringIntoView();
                return Task.CompletedTask;
            });
            row.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
            row.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left;
            row.Content = Body(when + " · " + task.Title, margin: new Thickness(0));
            Reminders.Children.Add(row);
        }
    }

    private static DateTimeOffset? ReminderAt(FollowUpTask task) => task.DueUtc is null || task.SnoozedUntilUtc > task.DueUtc
        ? task.SnoozedUntilUtc : task.DueUtc;

    private string RelativeTime(DateTimeOffset due)
    {
        var local = Local(due);
        var dayDifference = DateOnly.FromDateTime(local.DateTime).DayNumber - Today.DayNumber;
        FormattableString text = dayDifference switch
        {
            < 0 => $"逾期 {local:M月d日 HH:mm}",
            0 => $"今天 {local:HH:mm}",
            1 => $"明天 {local:HH:mm}",
            2 => $"后天 {local:HH:mm}",
            _ => $"{local:yyyy年M月d日 HH:mm}"
        };
        return FormattableString.Invariant(text);
    }

    private string? ProposedDateText(FollowUpDeadline? deadline)
    {
        if (deadline is null) return null;
        var proposal = deadline.DueUtc is { } due ? "建议 " + Local(due).ToString("yyyy年M月d日 HH:mm", CultureInfo.InvariantCulture)
            : deadline.WindowStartLocal is { } from && deadline.WindowEndLocal is { } through ? $"可核对 {from:M月d日}至{through:M月d日}"
            : deadline.LocalDate is { } date ? $"候选日期 {date:yyyy年M月d日}" : null;
        return string.Join(" · ", new[] { "原话提到「" + deadline.RawText + "」", proposal, deadline.Note }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    private Border TaskCard(FollowUpTask task)
    {
        var content = new StackPanel();
        content.Children.Add(Body(task.Title, "FieldLabel"));
        if (task.State == FollowUpTaskState.Suggested)
        {
            var direction = task.Direction switch { FollowUpDirection.Promised => "我答应的", FollowUpDirection.Waiting => "我在等的", _ => null };
            if (direction is not null) content.Children.Add(Body(direction, "Caption"));
            if (ProposedDateText(task.ProposedDeadline) is { } proposal) content.Children.Add(Body(proposal, "Caption"));
        }
        if (task.State == FollowUpTaskState.Open && task.DueUtc is { } due)
            content.Children.Add(Body("到期 · " + RelativeTime(due), "Caption"));
        var historyState = task.State switch
        {
            FollowUpTaskState.Completed => "已完成",
            FollowUpTaskState.Archived => "已归档",
            FollowUpTaskState.Dismissed => "已忽略",
            _ => null
        };
        if (historyState is not null) content.Children.Add(Body(historyState, "Caption"));
        if (task.ReviewReason is { Length: > 0 } review) content.Children.Add(Body(review, "Caption"));
        AddTaskEvidence(content, task.Evidence);
        if (CanEdit)
        {
            var actions = new WrapPanel();
            if (task.State == FollowUpTaskState.Suggested)
            {
                actions.Children.Add(ActionButton("确认跟进", () => EditTaskAsync(task, AssistantEditMode.Accept), "Primary", task.Title));
                actions.Children.Add(ActionButton("忽略建议", () => ChangeTaskStateAsync(task, FollowUpTaskState.Dismissed), description: task.Title));
            }
            if (task.State == FollowUpTaskState.Open)
            {
                actions.Children.Add(ActionButton("完成", () => ChangeTaskStateAsync(task, FollowUpTaskState.Completed), "Secondary", task.Title));
                actions.Children.Add(ActionButton("编辑跟进", () => EditTaskAsync(task, AssistantEditMode.Edit), description: task.Title));
                if (ReminderAt(task).HasValue)
                    actions.Children.Add(ActionButton("延后提醒", () => EditTaskAsync(task, AssistantEditMode.Snooze), description: task.Title));
                actions.Children.Add(TaskOptions(task));
            }
            if (task.State is FollowUpTaskState.Completed or FollowUpTaskState.Archived)
                actions.Children.Add(ActionButton("恢复跟进", () => ChangeTaskStateAsync(task, FollowUpTaskState.Open), description: task.Title));
            if (task.State == FollowUpTaskState.Dismissed)
                actions.Children.Add(ActionButton("恢复建议", () => ChangeTaskStateAsync(task, FollowUpTaskState.Suggested), description: task.Title));
            content.Children.Add(actions);
        }
        var card = Card(content);
        _taskCards[task.Id] = card;
        return card;
    }

    private System.Windows.Controls.Button TaskOptions(FollowUpTask task)
    {
        var menu = new ContextMenu { Placement = PlacementMode.Bottom };
        var button = ActionButton("更多", () =>
        {
            menu.IsOpen = true;
            return Task.CompletedTask;
        }, description: task.Title);
        AutomationProperties.SetName(button, "更多跟进操作");
        menu.PlacementTarget = button;
        button.ContextMenu = menu;
        if (task.SnoozedUntilUtc is { } until && until > UtcNow)
            AddMenuItem("取消延后", () => ChangeTaskAsync(() => _services!.FollowUps.SnoozeAsync(task.Id, null), "已取消提醒延后。"), RelativeTime(until));
        if (ReminderAt(task).HasValue)
        {
            var text = task.DesktopMuted ? "已恢复这项的桌面提醒。" : "已静音这项的桌面提醒。";
            AddMenuItem(task.DesktopMuted ? "恢复桌面提醒" : "静音桌面提醒", () =>
                ChangeTaskAsync(() => _services!.FollowUps.SetTaskMutedAsync(task.Id, !task.DesktopMuted), text));
        }
        AddMenuItem("归档", () => ChangeTaskStateAsync(task, FollowUpTaskState.Archived));
        return button;

        void AddMenuItem(string header, Func<Task> action, string? reminder = null)
        {
            var item = new MenuItem { Header = header, ToolTip = reminder };
            item.Click += async (_, _) => await InteractAsync(action);
            menu.Items.Add(item);
        }
    }

    private Border UpdateCard(FollowUpUpdate update)
    {
        var content = new StackPanel();
        var label = update.Kind == FollowUpUpdateKind.Complete ? "可能已经完成" : "可能需要改期";
        content.Children.Add(Body(label + " · " + update.Title, "FieldLabel"));
        if (ProposedDateText(update.ProposedDeadline) is { } proposal) content.Children.Add(Body(proposal, "Caption"));
        AddTaskEvidence(content, update.Evidence);
        if (CanEdit)
        {
            var actions = new WrapPanel();
            actions.Children.Add(ActionButton(update.Kind == FollowUpUpdateKind.Complete ? "确认完成" : "确认改期",
                () => ReviewUpdateAsync(update), "Primary", update.Title));
            actions.Children.Add(ActionButton("忽略更新", () => ChangeTaskAsync(() => _services!.FollowUps.ReviewUpdateAsync(update.Id, false),
                "已忽略这条更新建议。"), description: update.Title));
            content.Children.Add(actions);
        }
        return Card(content);
    }

    private void AddTaskEvidence(StackPanel content, IReadOnlyList<FollowUpEvidence> evidence)
    {
        if (evidence.Count == 0) return;
        content.Children.Add(EvidenceBlock(evidence[0]));
        if (evidence.Count == 1) return;
        var additional = new StackPanel { Margin = new Thickness(0, 8, 0, 2) };
        foreach (var line in evidence.Skip(1)) additional.Children.Add(EvidenceBlock(line));
        content.Children.Add(new Expander { Header = $"其他引用 · {evidence.Count - 1} 句", Margin = new Thickness(0, 0, 0, 8), Content = additional });
    }

    internal AssistantEditorDialog CreateAcceptEditor(FollowUpTask task) => new(AssistantEditMode.Accept, _center!.Settings,
        () => UtcNow, task.Title, task.ProposedDeadline?.DueUtc, task.Direction, ProposedDateText(task.ProposedDeadline));

    private async Task EditTaskAsync(FollowUpTask task, AssistantEditMode mode)
    {
        if (!CanEdit) return;
        var reference = task.DueUtc is { } due && due > UtcNow ? due : UtcNow;
        var dialog = mode == AssistantEditMode.Accept ? CreateAcceptEditor(task)
            : new AssistantEditorDialog(mode, _center!.Settings, () => UtcNow, task.Title,
                mode == AssistantEditMode.Snooze ? reference.AddHours(1) : task.DueUtc);
        if (!ShowEditor(dialog)) return;
        if (mode == AssistantEditMode.Accept && dialog.ConfirmedDirection is { } direction)
            await AcceptAsync(task, direction, dialog.ConfirmedDue);
        else if (mode == AssistantEditMode.Snooze)
            await ChangeTaskAsync(() => _services!.FollowUps.SnoozeAsync(task.Id, dialog.ConfirmedDue), "已延后提醒。");
        else if (mode == AssistantEditMode.Edit)
            await ChangeTaskAsync(() => _services!.FollowUps.EditTaskAsync(task.Id, dialog.ConfirmedTitle, dialog.ConfirmedDue), "已保存跟进。");
    }

    internal Task AcceptAsync(FollowUpTask task, FollowUpDirection direction, DateTimeOffset? due) =>
        ChangeTaskAsync(() => _services!.FollowUps.AcceptTaskAsync(task.Id, direction, due), "已加入我的跟进。");

    private Task ChangeTaskStateAsync(FollowUpTask task, FollowUpTaskState state) => ChangeTaskAsync(
        () => _services!.FollowUps.SetTaskStateAsync(task.Id, state), state switch
        {
            FollowUpTaskState.Completed => "已完成跟进。",
            FollowUpTaskState.Archived => "已归档跟进。",
            FollowUpTaskState.Dismissed => "已忽略这条建议。",
            FollowUpTaskState.Suggested => "已恢复这条建议。",
            _ => "已恢复跟进。"
        });

    private async Task ReviewUpdateAsync(FollowUpUpdate update)
    {
        if (!CanEdit) return;
        DateTimeOffset? due = null;
        if (update.Kind == FollowUpUpdateKind.Reschedule)
        {
            var dialog = new AssistantEditorDialog(AssistantEditMode.Reschedule, _center!.Settings, () => UtcNow,
                update.Title, update.ProposedDeadline?.DueUtc, details: ProposedDateText(update.ProposedDeadline));
            if (!ShowEditor(dialog)) return;
            due = dialog.ConfirmedDue;
        }
        await ChangeTaskAsync(() => _services!.FollowUps.ReviewUpdateAsync(update.Id, true, due), "已采用这条跟进更新。");
    }

    private async Task ChangeTaskAsync(Func<Task> update, string confirmation)
    {
        if (!CanEdit) return;
        await WriteReminderChangeAsync(update);
        await RefreshAsync();
        ShowNotice(confirmation, StatusTone.Success);
    }

    private bool ShowEditor(AssistantEditorDialog dialog, Window? explicitOwner = null)
    {
        if ((explicitOwner ?? Window.GetWindow(this)) is { } owner) dialog.Owner = owner;
        return dialog.ShowDialog() == true;
    }
}
