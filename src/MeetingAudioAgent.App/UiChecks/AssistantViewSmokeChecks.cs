using System.Windows;
using System.Windows.Controls;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Meetings;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App;

// Called only with the minutes smoke runner's isolated profile and synthesized transcript.
internal static class AssistantViewSmokeChecks
{
    internal static async Task<IReadOnlyList<string>> RunAsync(MainWindow window, AppServices services,
        Guid meetingId, string lineId, Guid selfPersonId)
    {
        var checks = new List<string>();
        var view = window.Assistant;
        var utterance = Guid.Parse(lineId);
        window.NavAssistant.IsChecked = true;
        window.UpdateLayout();
        await view.RefreshAsync();
        Require(window.Pages.SelectedIndex == (int)AppPage.Assistant && window.NavAssistant.IsChecked == true
            && !view.ChooseSelf.IsEnabled && !view.Suggestions.Children.OfType<Border>().Any(), "首次打开跟进页就自动选择了本人或显示了候选。");

        view.IdentityBox.SelectedValue = selfPersonId;
        await ClickAsync(view.ChooseSelf, view);
        var center = await services.FollowUps.GetCenterAsync();
        var task = center.Tasks.Single(item => item.State == FollowUpTaskState.Suggested && item.Title.Contains("输出接口清单", StringComparison.Ordinal)
            && item.Evidence.Any(line => line.UtteranceId == utterance && line.SourceAvailable));
        Require(center.Settings.SelfPersonId == selfPersonId && task.Direction == FollowUpDirection.Promised
            && ContainsText(view.Suggestions, "输出接口清单") && ContainsText(view.Suggestions, "我后天给你输出接口清单")
            && ContainsText(view.Suggestions, "2026年11月19日"), "保存本人档案后，未显示带来源和相对期限的候选。");
        checks.Add("我的跟进原生侧栏导航与「这是我」保存已验证。候选显示所选档案对应的原话，以及发言对应的后天日期。");

        var editor = view.CreateAcceptEditor(task);
        Require(editor.TryRead() && editor.ConfirmedDue is null, "接受建议前自动启用了到期提醒。");
        editor.UseDate.IsChecked = true;
        var originalClock = editor.DueTime.Text;
        editor.DueTime.Text = "25:00";
        Require(!editor.TryRead(), "接受了无效的 24 小时制时间。");
        editor.DueTime.Text = originalClock;
        Require(editor.TryRead() && editor.ConfirmedDue == task.ProposedDeadline?.DueUtc && editor.ConfirmedDue.HasValue,
            "显式开启提醒后，未采用用户核对的候选时间。");
        await view.AcceptAsync(task, editor.ConfirmedDirection!.Value, editor.ConfirmedDue);
        editor.Close();
        Require(ContainsText(view.Promised, "输出接口清单") && view.ReminderSummary.Text.Contains("明天", StringComparison.Ordinal),
            "候选确认后未进入「我答应的」，或未显示明天提醒。");
        await window.UpdateFollowUpRemindersAsync();
        Require(window.AssistantBadge.Visibility == Visibility.Collapsed, "明天的提醒提前挂在了今天的侧栏入口。");
        checks.Add("到期提醒需要显式勾选，表单拒绝无效时刻。确认后的本地日期出现在明天提醒与「我答应的」。");

        view.Sections.SelectedItem = view.AskTab;
        window.UpdateLayout();
        view.AskScope.SelectedValue = meetingId;
        view.Question.Text = "上次为什么这样定";
        await ClickAsync(view.SearchEvidence, view);
        Require(ContainsText(view.AnswerEvidence, "目前没有决定实施"), "问会议没有返回指向原话的结论证据。");
        var source = Descendants(view.AnswerEvidence).OfType<Button>().First(button => Equals(button.Content, "查看原话"));
        await ClickAsync(source, view);
        Require(window.Pages.SelectedIndex == (int)AppPage.Transcript && window.NavRecordings.IsChecked == true
            && window.Detail.Sentences.SelectedItem is UtteranceRow row && row.Model.Id == utterance,
            "点击原话没有定位到该会同一条有效转写。");
        var speaker = "person:" + selfPersonId.ToString("N");
        try
        {
            await services.Engine.SetSpeakerExclusionAsync(meetingId, speaker, true);
            window.NavigateBack();
            await view.RefreshAsync();
            Require(window.Pages.SelectedIndex == (int)AppPage.Assistant && view.Sections.SelectedItem == view.AskTab
                && view.Question.Text == "上次为什么这样定" && view.AnswerEvidence.Children.Count == 0,
                "返回后未保留问题输入，或仍显示已排除人员的旧原话。");
            await ClickAsync(view.SearchEvidence, view);
            Require(!ContainsText(view.AnswerEvidence, "目前没有决定实施") && !ContainsText(view.Promised, "我后天给你输出接口清单"),
                "重新查找或跟进刷新仍引用已排除的发言。");
        }
        finally
        {
            await services.Engine.SetSpeakerExclusionAsync(meetingId, speaker, false);
            await services.Meetings.GetMeetingAsync(meetingId);
            await view.RefreshAsync();
        }
        checks.Add("问会议引用定位到当前有效转写。排除发言后，返回或重查均清除旧原话，同时保留问题输入和分区。");

        view.Sections.SelectedItem = view.PreparationTab;
        view.PlanEditor.IsExpanded = true;
        window.UpdateLayout();
        view.PriorMeeting.SelectedValue = meetingId;
        view.PlanProject.Text = "合成接口项目";
        view.PlanTitle.Text = "接口下一轮讨论";
        view.PlanDate.SelectedDate = new DateTime(2026, 11, 20);
        view.PlanTime.Text = "10:30";
        await ClickAsync(view.LinkProject, view);
        await ClickAsync(view.SavePlan, view);
        center = await services.FollowUps.GetCenterAsync();
        var scheduled = center.Schedule.Single(plan => plan.Title == "接口下一轮讨论");
        var plannedLocal = TimeZoneInfo.ConvertTime(scheduled.StartsUtc, MeetingTime.GetTimeZone(center.Settings.TimeZoneId));
        Require(plannedLocal.DateTime == new DateTime(2026, 11, 20, 10, 30, 0) && scheduled.PriorMeetingId == meetingId
            && center.MeetingProjects.GetValueOrDefault(meetingId) == "合成接口项目"
            && ContainsText(view.PreparationItems, "尚未决定实施") && ContainsText(view.PreparationItems, "输出接口清单"),
            "同项目会议未按本地时刻保存，或会前回顾缺少已确认的未完成跟进与来源结论。");
        window.Navigate(AppPage.Recordings);
        window.NavigateBack();
        await view.RefreshAsync();
        Require(view.Sections.SelectedItem == view.PreparationTab && view.PreparationItems.Children.Count == 0,
            "重新打开会前回顾时仍显示旧引用。");
        checks.Add("会前回顾显示已保存安排的来源结论和未完成跟进，重开页面时清除旧的引用内容。");

        view.Sections.SelectedItem = view.FollowUpTab;
        return checks;
    }

    private static async Task ClickAsync(Button button, AssistantView view)
    {
        Require(button.IsEnabled, "测试所需的按钮当前不可用。" + button.Content);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        await view.WaitForInteractionAsync();
    }

    private static bool ContainsText(DependencyObject root, string text) => Descendants(root).OfType<TextBlock>()
        .Any(block => block.Text.Contains(text, StringComparison.Ordinal));

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
