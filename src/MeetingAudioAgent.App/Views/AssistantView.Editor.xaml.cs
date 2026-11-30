using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App.Views;

internal enum AssistantEditMode { Accept, Edit, Snooze, Reschedule, Settings }

public partial class AssistantEditorDialog : Window
{
    private readonly AssistantEditMode _mode;
    private readonly FollowUpSettings _settings;
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeZoneInfo _zone;
    private readonly string _itemTitle;

    internal AssistantEditorDialog(AssistantEditMode mode, FollowUpSettings settings, Func<DateTimeOffset> now,
        string itemTitle = "", DateTimeOffset? date = null, FollowUpDirection? direction = null,
        string? details = null, bool trayEnabled = false)
    {
        _mode = mode;
        _settings = settings;
        _now = now;
        _zone = MeetingTime.GetTimeZone(settings.TimeZoneId);
        _itemTitle = itemTitle;
        InitializeComponent();

        Title = mode switch
        {
            AssistantEditMode.Accept => "确认跟进",
            AssistantEditMode.Edit => "编辑跟进",
            AssistantEditMode.Snooze => "延后提醒",
            AssistantEditMode.Reschedule => "确认新的到期时间",
            _ => "提醒设置"
        };
        Heading.Text = Title;
        var zoneLabel = _zone.Id is "Asia/Shanghai" or "China Standard Time" ? "北京时间" : _zone.DisplayName;
        var context = new List<string>();
        if (mode is not (AssistantEditMode.Edit or AssistantEditMode.Settings)) context.Add(itemTitle);
        if (!string.IsNullOrWhiteSpace(details)) context.Add(details);
        context.Add(zoneLabel);
        Context.Text = string.Join(Environment.NewLine, context);

        if (mode == AssistantEditMode.Settings)
        {
            TaskFields.Visibility = Visibility.Collapsed;
            SettingsFields.Visibility = Visibility.Visible;
            DesktopAlerts.IsEnabled = trayEnabled && settings.SelfPersonId.HasValue;
            DesktopAlerts.IsChecked = settings.DesktopNotificationsEnabled;
            WeekdaysOnly.IsChecked = settings.WeekdaysOnly;
            WorkStart.Text = TimeText(settings.WorkdayStart);
            WorkEnd.Text = TimeText(settings.WorkdayEnd);
            DefaultTime.Text = TimeText(settings.DefaultDueTime);
            return;
        }

        TitleField.Visibility = mode == AssistantEditMode.Edit ? Visibility.Visible : Visibility.Collapsed;
        TaskTitle.Text = itemTitle;
        DirectionField.Visibility = mode == AssistantEditMode.Accept ? Visibility.Visible : Visibility.Collapsed;
        Direction.SelectedIndex = direction switch { FollowUpDirection.Promised => 0, FollowUpDirection.Waiting => 1, _ => -1 };
        var requiresDate = mode is AssistantEditMode.Snooze or AssistantEditMode.Reschedule;
        UseDate.Visibility = requiresDate ? Visibility.Collapsed : Visibility.Visible;
        UseDate.IsChecked = requiresDate || mode == AssistantEditMode.Edit && date.HasValue;
        var local = TimeZoneInfo.ConvertTime(date ?? now(), _zone);
        DueDate.SelectedDate = local.Date;
        DueTime.Text = TimeText(date.HasValue ? TimeOnly.FromDateTime(local.DateTime) : settings.DefaultDueTime);
        if (mode == AssistantEditMode.Accept) Save.Content = "加入跟进";
    }

    internal FollowUpSettings? SettingsResult { get; private set; }
    internal string ConfirmedTitle { get; private set; } = "";
    internal FollowUpDirection? ConfirmedDirection { get; private set; }
    internal DateTimeOffset? ConfirmedDue { get; private set; }

    private void Tomorrow_Click(object sender, RoutedEventArgs e) => SetRelativeDay(1);
    private void DayAfter_Click(object sender, RoutedEventArgs e) => SetRelativeDay(2);
    private void SetRelativeDay(int offset)
    {
        var today = TimeZoneInfo.ConvertTime(_now(), _zone).Date;
        DueDate.SelectedDate = today.AddDays(offset);
        Feedback.Text = "";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (TryRead()) DialogResult = true;
    }

    internal bool TryRead()
    {
        Feedback.Text = "";
        if (_mode == AssistantEditMode.Settings) return ReadSettings();
        ConfirmedTitle = _mode == AssistantEditMode.Edit ? TaskTitle.Text.Trim() : _itemTitle;
        if (ConfirmedTitle.Length == 0) return Invalid("请填写跟进内容。");
        ConfirmedDirection = Direction.SelectedIndex switch { 0 => FollowUpDirection.Promised, 1 => FollowUpDirection.Waiting, _ => null };
        if (_mode == AssistantEditMode.Accept && !ConfirmedDirection.HasValue)
            return Invalid("请选择「我答应的」或「我在等的」。");
        ConfirmedDue = null;
        if (UseDate.IsChecked != true) return true;
        if (!AssistantView.TryResolveDateTime(DueDate.SelectedDate, DueTime.Text, _zone, out var due, out var validation))
            return Invalid(validation);
        if (_mode == AssistantEditMode.Snooze && due <= _now()) return Invalid("延后提醒的时间需要晚于现在。");
        ConfirmedDue = due;
        return true;
    }

    private bool ReadSettings()
    {
        if (!AssistantView.TryClock(WorkStart.Text, out var start) || !AssistantView.TryClock(WorkEnd.Text, out var end)
            || !AssistantView.TryClock(DefaultTime.Text, out var due)) return Invalid("请输入 24 小时制时间，例如 09:30。");
        if (start == end) return Invalid("工作开始和结束时间需要不同。结束早于开始会跨到次日。");
        SettingsResult = _settings with
        {
            DesktopNotificationsEnabled = DesktopAlerts.IsChecked == true,
            WeekdaysOnly = WeekdaysOnly.IsChecked == true,
            WorkdayStart = start,
            WorkdayEnd = end,
            DefaultDueTime = due
        };
        return true;
    }

    private void DueDate_Invalid(object? sender, DatePickerDateValidationErrorEventArgs e)
    {
        e.ThrowException = false;
        DueDate.SelectedDate = null;
        Invalid("请选择一个有效日期。");
    }

    private bool Invalid(string message)
    {
        UiFeedback.Show(Feedback, message, StatusTone.Warning);
        return false;
    }

    private static string TimeText(TimeOnly value) => value.ToString("HH:mm", CultureInfo.InvariantCulture);
}
