using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App.Views;

public partial class AssistantView
{
    private sealed record SourceChoice(Guid? MeetingId, string? Project, string Label);
    private sealed record PlanForm(string Title, string Date, string Time, Guid? PriorMeetingId, string Project);

    private bool _updatingChoices;
    private Guid _editingScheduleId;
    private PlanForm? _savedPlanForm;

    internal bool HasUnsavedPlanChanges => CanEdit && _savedPlanForm is not null && CurrentPlanForm() != _savedPlanForm;

    private PlanForm CurrentPlanForm() => new(PlanTitle.Text, PlanDate.Text, PlanTime.Text,
        (PriorMeeting.SelectedItem as SourceChoice)?.MeetingId, PlanProject.Text);

    private void RenderMeetingOptions(IReadOnlyList<MeetingSummary> meetings)
    {
        var center = _center!;
        var projects = center.MeetingProjects.Values.Concat(center.Schedule.Select(plan => plan.Project).OfType<string>())
            .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name).ToArray();
        var choices = meetings.OrderByDescending(meeting => meeting.StartUtc)
            .Select(meeting =>
            {
                var project = center.MeetingProjects.GetValueOrDefault(meeting.Id);
                var date = meeting.StartUtc is { } start ? FormattableString.Invariant($"{Local(start):yyyy-MM-dd HH:mm} · ") : "";
                return new SourceChoice(meeting.Id, project, date + meeting.Title + (project is null ? "" : " · " + project));
            }).ToArray();
        var changed = false;
        _updatingChoices = true;
        try
        {
            var prior = (PriorMeeting.SelectedItem as SourceChoice)?.MeetingId;
            var query = AskScope.SelectedItem as SourceChoice;
            var projectDraft = PlanProject.Text;
            var plans = new[] { new SourceChoice(null, null, "选择参考会议（可选）") }.Concat(choices).ToArray();
            var scopes = new[] { new SourceChoice(null, null, "全部会议") }.Concat(projects.Select(name => new SourceChoice(null, name, "项目 · " + name)))
                .Concat(choices).ToArray();
            if (!PriorMeeting.Items.Cast<SourceChoice>().SequenceEqual(plans))
            {
                PriorMeeting.ItemsSource = plans;
                PriorMeeting.SelectedItem = plans.FirstOrDefault(choice => choice.MeetingId == prior) ?? plans[0];
            }
            if (!AskScope.Items.Cast<SourceChoice>().SequenceEqual(scopes))
            {
                AskScope.ItemsSource = scopes;
                var sameScope = query?.MeetingId is { } id ? scopes.FirstOrDefault(choice => choice.MeetingId == id)
                    : scopes.FirstOrDefault(choice => choice.MeetingId is null && string.Equals(choice.Project, query?.Project, StringComparison.OrdinalIgnoreCase));
                AskScope.SelectedItem = sameScope ?? scopes[0];
                changed = query is not null && sameScope is null;
            }
            if (!PlanProject.Items.Cast<string>().SequenceEqual(projects))
            {
                PlanProject.ItemsSource = projects;
                PlanProject.Text = projectDraft;
            }
        }
        finally { _updatingChoices = false; }

        PlanFields.IsEnabled = CanEdit;
        PlanZone.Text = ZoneLabel;
        _savedPlanForm ??= CurrentPlanForm();
        if (changed) ClearAnswer();
        UpdateSearchState();
    }

    private void PriorMeeting_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingChoices || PlanProject is null) return;
        var previous = e.RemovedItems.OfType<SourceChoice>().FirstOrDefault();
        if (string.IsNullOrWhiteSpace(PlanProject.Text) || string.Equals(PlanProject.Text, previous?.Project, StringComparison.OrdinalIgnoreCase))
            PlanProject.Text = (PriorMeeting.SelectedItem as SourceChoice)?.Project ?? "";
        PlanFeedback.Text = "";
    }

    private void RenderSchedule()
    {
        var schedules = _center!.Schedule.OrderBy(plan => plan.StartsUtc < UtcNow).ThenBy(plan => plan.StartsUtc).ToArray();
        ScheduleItems.Children.Clear();
        ScheduleEmpty.Visibility = schedules.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var plan in schedules)
        {
            var entry = new StackPanel { Margin = new Thickness(0, 3, 0, 9) };
            entry.Children.Add(Body(plan.Title, "FieldLabel"));
            var when = FormattableString.Invariant($"{Local(plan.StartsUtc):yyyy年M月d日 HH:mm} · {ZoneLabel}");
            if (!string.IsNullOrWhiteSpace(plan.Project)) when += " · " + plan.Project;
            if (plan.StartsUtc < UtcNow) when += " · 时间已过";
            entry.Children.Add(Body(when, "Caption"));
            var actions = new WrapPanel();
            actions.Children.Add(ActionButton("查看会前回顾", () => OpenPreparationAsync(plan.Id), "Secondary", plan.Title));
            if (CanEdit)
            {
                actions.Children.Add(ActionButton("编辑安排", () =>
                {
                    LoadPlanForm(plan);
                    return Task.CompletedTask;
                }, description: plan.Title));
                actions.Children.Add(ActionButton("取消安排", () => RemoveScheduleAsync(plan), description: plan.Title));
            }
            entry.Children.Add(actions);
            ScheduleItems.Children.Add(entry);
        }
    }

    private void LoadPlanForm(FollowUpSchedule? schedule)
    {
        _updatingChoices = true;
        try
        {
            _editingScheduleId = schedule?.Id ?? Guid.Empty;
            var local = schedule is null ? (DateTimeOffset?)null : Local(schedule.StartsUtc);
            PlanTitle.Text = schedule?.Title ?? "";
            PlanDate.SelectedDate = local?.Date;
            PlanTime.Text = local?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";
            PriorMeeting.SelectedItem = PriorMeeting.Items.Cast<SourceChoice>().FirstOrDefault(choice => choice.MeetingId == schedule?.PriorMeetingId);
            PlanProject.Text = schedule?.Project ?? "";
            _savedPlanForm = CurrentPlanForm();
        }
        finally { _updatingChoices = false; }
        ResetPlan.Visibility = schedule is null ? Visibility.Collapsed : Visibility.Visible;
        PlanEditor.Header = schedule is null ? "安排会议" : "编辑会议安排";
        PlanFeedback.Text = "";
        if (schedule is null) return;
        PlanEditor.IsExpanded = true;
        PlanTitle.Focus();
    }

    private void ResetPlan_Click(object sender, RoutedEventArgs e) => LoadPlanForm(null);

    private async void SaveSchedule_Click(object sender, RoutedEventArgs e) => await InteractAsync(async () =>
    {
        if (!CanEdit) return;
        var title = PlanTitle.Text.Trim();
        if (title.Length == 0) { PlanIssue("请填写会议主题。"); PlanTitle.Focus(); return; }
        if (!TryResolveDateTime(PlanDate.SelectedDate, PlanTime.Text, Zone, out var start, out var validation))
        {
            PlanIssue(validation);
            return;
        }
        var prior = (PriorMeeting.SelectedItem as SourceChoice)?.MeetingId;
        var project = PlanProject.Text.Trim();
        var plan = new FollowUpSchedule(_editingScheduleId, title, start, prior, project.Length > 0 ? project : null);
        PlanFields.IsEnabled = false;
        try
        {
            var saved = await Task.Run(() => _services!.FollowUps.SaveScheduleAsync(plan));
            LoadPlanForm(null);
            PlanEditor.IsExpanded = false;
            await RefreshAsync();
            await OpenPreparationAsync(saved.Id);
            ShowNotice("已保存会议安排。", StatusTone.Success);
        }
        finally { PlanFields.IsEnabled = CanEdit; }
    });

    private void PlanDate_Invalid(object? sender, DatePickerDateValidationErrorEventArgs e)
    {
        e.ThrowException = false;
        PlanDate.SelectedDate = null;
        PlanIssue("请选择一个有效日期。");
    }

    private async void LinkProject_Click(object sender, RoutedEventArgs e) => await InteractAsync(async () =>
    {
        if (!CanEdit) return;
        if ((PriorMeeting.SelectedItem as SourceChoice)?.MeetingId is not { } meetingId)
        {
            PlanIssue("请选择要关联的参考会议。");
            PriorMeeting.Focus();
            return;
        }
        var name = PlanProject.Text.Trim();
        if (name.Length == 0) { PlanIssue("请先填写项目名称。"); PlanProject.Focus(); return; }
        await Task.Run(() => _services!.FollowUps.LinkMeetingAsync(meetingId, name));
        await RefreshAsync();
        UiFeedback.Show(PlanFeedback, "已将参考会议关联到「" + name + "」。", StatusTone.Success);
    });

    private async Task RemoveScheduleAsync(FollowUpSchedule plan)
    {
        if (!CanEdit) return;
        if (!await DangerConfirmationDialog.ConfirmAsync(this, "取消后该会议将从日程中移除",
                $"「{plan.Title}」将从 Unmute 的会议安排中移除。", "取消会议安排")) return;
        await Task.Run(() => _services!.FollowUps.RemoveScheduleAsync(plan.Id));
        if (_editingScheduleId == plan.Id) LoadPlanForm(null);
        await RefreshAsync();
        ShowNotice("已取消会议安排。", StatusTone.Success);
    }

    private void PlanIssue(string message) => UiFeedback.Show(PlanFeedback, message, StatusTone.Warning);

    private void ClearPreparation() => PreparationItems.Children.Clear();

    private async Task OpenPreparationAsync(Guid scheduleId)
    {
        var revision = _evidenceRevision;
        var preparation = await _services!.FollowUps.PrepareAsync(scheduleId);
        if (revision != _evidenceRevision) return;
        ClearPreparation();
        var heading = Body("会前回顾 · " + preparation.Schedule.Title, "ViewTitle", new Thickness(0, 4, 0, 8));
        PreparationItems.Children.Add(heading);
        if (preparation.Note is { Length: > 0 } note) PreparationItems.Children.Add(Body(note, "Caption"));

        if (preparation.Decisions.Count > 0)
        {
            AddSectionHeading(PreparationItems, "上次结论", preparation.Decisions.Count);
            foreach (var insight in preparation.Decisions) PreparationItems.Children.Add(InsightCard(insight));
        }
        if (preparation.Changes.Count > 0)
        {
            AddSectionHeading(PreparationItems, "变更记录", preparation.Changes.Count);
            foreach (var change in preparation.Changes) PreparationItems.Children.Add(InsightCard(change));
        }

        AddSectionHeading(PreparationItems, "未完成跟进", preparation.OpenTasks.Count);
        if (preparation.OpenTasks.Count == 0) PreparationItems.Children.Add(Body("当前范围内没有已确认的未完成跟进。", "Caption"));
        foreach (var task in preparation.OpenTasks)
        {
            var content = new StackPanel();
            content.Children.Add(Body(task.Title, "FieldLabel"));
            var direction = task.Direction == FollowUpDirection.Promised ? "我答应的" : "我在等的";
            content.Children.Add(Body(direction + (task.DueUtc is { } due ? " · " + RelativeTime(due) : ""), "Caption"));
            AddTaskEvidence(content, task.Evidence);
            PreparationItems.Children.Add(Card(content));
        }
        heading.BringIntoView();
    }

    private async void Ask_Click(object sender, RoutedEventArgs e) => await SearchAsync();
    private async void SearchChanges_Click(object sender, RoutedEventArgs e)
    {
        const string suffix = "结论变化";
        if (!Question.Text.TrimEnd().EndsWith(suffix, StringComparison.Ordinal))
        {
            if (Question.Text.Trim().Length + suffix.Length > Question.MaxLength)
            {
                UiFeedback.Show(AnswerSummary, "请缩短议题后再查看结论变化。");
                return;
            }
            Question.Text = Question.Text.Trim() + suffix;
        }
        await SearchAsync();
    }

    private async void SearchPromises_Click(object sender, RoutedEventArgs e)
    {
        Question.Text = "近30天我的未完成待办";
        await SearchAsync();
    }

    private async void Question_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !SearchEvidence.IsEnabled) return;
        e.Handled = true;
        await SearchAsync();
    }

    private void Question_Changed(object sender, TextChangedEventArgs e)
    {
        UpdateSearchState();
        ClearAnswer();
    }

    private void AskScope_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingChoices) ClearAnswer();
    }

    private void UpdateSearchState()
    {
        if (SearchEvidence is not null) SearchEvidence.IsEnabled = _center is not null && !string.IsNullOrWhiteSpace(Question.Text);
    }

    private void ClearAnswer()
    {
        if (AnswerSummary is null || AnswerEvidence is null) return;
        AnswerSummary.Text = "";
        AnswerEvidence.Children.Clear();
    }

    private Task SearchAsync() => InteractAsync(async () =>
    {
        var query = Question.Text.Trim();
        if (query.Length == 0) return;
        var scope = AskScope.SelectedItem as SourceChoice;
        var revision = _evidenceRevision;
        ClearAnswer();
        UiFeedback.Show(AnswerSummary, "正在查找本机转写…");
        FollowUpAnswer answer;
        try { answer = await _services!.FollowUps.AskAsync(query, scope?.MeetingId, scope?.MeetingId is null ? scope?.Project : null); }
        catch { ClearAnswer(); throw; }
        var activeScope = AskScope.SelectedItem as SourceChoice;
        if (revision != _evidenceRevision || query != Question.Text.Trim() || scope?.MeetingId != activeScope?.MeetingId
            || !string.Equals(scope?.Project, activeScope?.Project, StringComparison.OrdinalIgnoreCase)) return;
        UiFeedback.Show(AnswerSummary, answer.Answer);
        foreach (var insight in answer.Findings) AnswerEvidence.Children.Add(InsightCard(insight, includeContext: true));
    });

    private Border InsightCard(FollowUpInsight insight, bool includeContext = false)
    {
        var content = new StackPanel();
        if (!insight.Evidence.Any(line => string.Equals(line.OriginalText, insight.Text, StringComparison.Ordinal)))
            content.Children.Add(Body(insight.Text, "FieldLabel"));
        foreach (var line in insight.Evidence) content.Children.Add(EvidenceBlock(line, includeContext));
        return Card(content);
    }
}
