using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Assistant;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App.Views;

/// <summary>Home page "需要我跟进": overdue, today and tomorrow items with one-click completion or rescheduling.</summary>
public partial class TodayView
{
    private Action? _openFollowUps;
    private Func<Task>? _followUpsChanged;
    private Task _followUpLoad = Task.CompletedTask;
    private bool _followUpReloadRequested;
    private FollowUpSettings? _followUpSettings;

    internal void ConnectFollowUps(Action openAll, Func<Task> changed)
    {
        _openFollowUps = openAll;
        _followUpsChanged = changed;
        IsVisibleChanged += (_, _) => { if (IsVisible) RequestFollowUpRefresh(); };
        if (IsVisible) RequestFollowUpRefresh();
    }

    internal void RequestFollowUpRefresh()
    {
        if (_services is null || _openFollowUps is null) return;
        _followUpReloadRequested = true;
        if (_followUpLoad.IsCompleted) _followUpLoad = LoadFollowUpsAsync();
    }

    internal Task WaitForFollowUpsAsync() => _followUpLoad;

    private async Task LoadFollowUpsAsync()
    {
        while (_followUpReloadRequested && _services is { } services)
        {
            _followUpReloadRequested = false;
            if (!IsVisible || _day != CurrentDay()) { MyFollowUpsPanel.Visibility = Visibility.Collapsed; return; }
            try
            {
                var center = await Task.Run(() => services.FollowUps.GetCenterAsync());
                _followUpSettings = center.Settings;
                RenderFollowUps(TodayFollowUps.From(center, services.FollowUps.UtcNow));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AppLog.Write("Today.FollowUps", ex);
                MyFollowUpsPanel.Visibility = Visibility.Collapsed;
                MyFollowUps.Children.Clear();
            }
        }
    }

    private void RenderFollowUps(TodayFollowUps followUps)
    {
        MyFollowUpsPanel.Visibility = _day == CurrentDay() && followUps.Items.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        MyFollowUps.Children.Clear();
        if (MyFollowUpsPanel.Visibility != Visibility.Visible) return;
        foreach (var item in followUps.Items) MyFollowUps.Children.Add(FollowUpRow(item));
    }

    private FrameworkElement FollowUpRow(TodayFollowUpItem item)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var when = new TextBlock { Text = item.WhenLabel, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        when.SetResourceReference(StyleProperty, "Caption");
        if (item.Kind == TodayFollowUpKind.Open && item.DayOffset < 0) when.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Danger.Foreground");
        else if (item.Kind == TodayFollowUpKind.Suggested) when.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Warning.Foreground");
        grid.Children.Add(when);

        var direction = item.Task.Direction == FollowUpDirection.Waiting ? "等对方：" : "";
        var title = new TextBlock { Text = direction + item.Task.Title, TextWrapping = TextWrapping.Wrap };
        var labels = new StackPanel { Children = { title } };
        if (item.MeetingTitle is { Length: > 0 } meeting)
        {
            var source = new TextBlock { Text = meeting, TextTrimming = TextTrimming.CharacterEllipsis };
            source.SetResourceReference(StyleProperty, "Hint");
            labels.Children.Add(source);
        }
        var open = new Button
        {
            Content = labels,
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
            ToolTip = item.MeetingId is null ? item.Task.Title : "打开原会议",
            IsEnabled = item.MeetingId is not null
        };
        open.SetResourceReference(StyleProperty, "Quiet");
        AutomationProperties.SetName(open, $"{item.WhenLabel}，{item.Task.Title}，打开原会议");
        open.Click += async (_, _) => { if (item.MeetingId is { } id) await _run(() => _open(id)); };
        Grid.SetColumn(open, 1);
        grid.Children.Add(open);

        if (_services is { IsReviewOnly: false } services)
        {
            var actions = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            var center = services.FollowUps;
            if (item.Kind == TodayFollowUpKind.Open)
            {
                actions.Children.Add(Action("完成", $"标记完成：{item.Task.Title}", () => center.SetTaskStateAsync(item.Task.Id, FollowUpTaskState.Completed), "已标记完成"));
                actions.Children.Add(Action("推到明天", $"截止时间改到明天：{item.Task.Title}", () => center.SetDueAsync(item.Task.Id, TomorrowAtDefault()), "已改到明天"));
            }
            else
            {
                actions.Children.Add(Action("确认", $"确认为我的跟进并保留期限：{item.Task.Title}",
                    () => center.AcceptTaskAsync(item.Task.Id, item.Task.Direction ?? FollowUpDirection.Promised, item.AtUtc), "已加入我的跟进"));
                actions.Children.Add(Action("忽略", $"不是我的事项：{item.Task.Title}", () => center.SetTaskStateAsync(item.Task.Id, FollowUpTaskState.Dismissed), "已忽略"));
            }
            Grid.SetColumn(actions, 2);
            grid.Children.Add(actions);
        }
        return grid;
    }

    private Button Action(string label, string name, Func<Task> write, string done)
    {
        var button = new Button { Content = label, Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
        button.SetResourceReference(StyleProperty, "Quiet");
        AutomationProperties.SetName(button, name);
        button.Click += async (_, _) => await _run(async () =>
        {
            button.IsEnabled = false;
            await Task.Run(write);
            UiFeedback.Show(DayNotice, done + "。", StatusTone.Success);
            RequestFollowUpRefresh();
            if (_followUpsChanged is { } changed) await changed();
        });
        return button;
    }

    private DateTimeOffset TomorrowAtDefault()
    {
        var settings = _followUpSettings ?? new FollowUpSettings();
        var zone = Core.Meetings.MeetingTime.GetTimeZone(settings.TimeZoneId);
        var tomorrow = CurrentDay().AddDays(1).ToDateTime(settings.DefaultDueTime);
        return new DateTimeOffset(tomorrow, zone.GetUtcOffset(tomorrow));
    }

    private void OpenAllFollowUps_Click(object sender, RoutedEventArgs e) => _openFollowUps?.Invoke();

}
