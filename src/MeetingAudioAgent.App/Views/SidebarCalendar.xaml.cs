using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Shapes;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App.Views;

public partial class SidebarCalendar : System.Windows.Controls.UserControl
{
    private sealed record DayCell(Button Button, TextBlock Number, Ellipse Dot);

    private readonly DayCell[] _cells = new DayCell[42];
    private HashSet<DateOnly> _markedDates = [];
    private DateOnly _today;
    private DateOnly _selected;

    internal DateOnly DisplayedMonth { get; private set; }
    internal event Action<DateOnly>? DateSelected;
    internal event Action<DateOnly>? MonthChanged;

    public SidebarCalendar()
    {
        InitializeComponent();
        _selected = _today = DateOnly.FromDateTime(DateTime.Today);
        DisplayedMonth = StartOfMonth(_selected);

        var buttonStyle = (Style)Resources["CalendarDayButton"];
        for (var index = 0; index < _cells.Length; index++)
        {
            var number = new TextBlock
            {
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 3)
            };
            var dot = new Ellipse
            {
                Width = 4, Height = 4, Margin = new Thickness(0, 0, 0, 2),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Bottom
            };
            var content = new Grid { IsHitTestVisible = false };
            content.Children.Add(number);
            content.Children.Add(dot);

            var button = new Button { Style = buttonStyle, Content = content };
            button.Click += (_, _) =>
            {
                if (button.Tag is DateOnly date) DateSelected?.Invoke(date);
            };
            DayGrid.Children.Add(button);
            _cells[index] = new DayCell(button, number, dot);
        }

        Render();
    }

    internal void SetSelection(DateOnly selected, DateOnly today, bool followSelection)
    {
        var month = followSelection ? StartOfMonth(selected) : DisplayedMonth;
        if (_selected == selected && _today == today && month == DisplayedMonth) return;

        _selected = selected;
        _today = today;
        if (month != DisplayedMonth) ShowMonth(month);
        else Render();
    }

    internal void SetMarkedDates(IReadOnlyCollection<DateOnly> dates)
    {
        if (_markedDates.SetEquals(dates)) return;

        _markedDates = dates.ToHashSet();
        Render();
    }

    private static DateOnly StartOfMonth(DateOnly date) => new(date.Year, date.Month, 1);

    private void PreviousMonth_Click(object sender, RoutedEventArgs e) => ShowMonth(DisplayedMonth.AddMonths(-1));
    private void NextMonth_Click(object sender, RoutedEventArgs e) => ShowMonth(DisplayedMonth.AddMonths(1));

    private void ShowMonth(DateOnly month)
    {
        DisplayedMonth = month;
        Render();
        MonthChanged?.Invoke(month);
    }

    private void Render()
    {
        var month = DisplayedMonth;
        MonthTitle.Text = month.ToString("yyyy年M月", CultureInfo.InvariantCulture);
        PreviousMonth.IsEnabled = month > DateOnly.MinValue;
        NextMonth.IsEnabled = month < StartOfMonth(DateOnly.MaxValue);
        var leading = ((int)month.DayOfWeek + 6) % 7;
        var days = DateTime.DaysInMonth(month.Year, month.Month);

        for (var index = 0; index < _cells.Length; index++)
        {
            var cell = _cells[index];
            var day = index - leading + 1;
            if (day < 1 || day > days)
            {
                cell.Button.Visibility = Visibility.Hidden;
                cell.Button.Tag = null;
                continue;
            }

            RenderDay(cell, new DateOnly(month.Year, month.Month, day));
        }
    }

    private void RenderDay(DayCell cell, DateOnly date)
    {
        var selected = date == _selected;
        var today = date == _today;
        var marked = _markedDates.Contains(date);
        var button = cell.Button;
        button.Visibility = Visibility.Visible;
        button.Tag = date;
        cell.Number.Text = date.Day.ToString(CultureInfo.InvariantCulture);
        cell.Number.FontWeight = selected || today ? FontWeights.SemiBold : FontWeights.Normal;
        cell.Dot.Visibility = marked ? Visibility.Visible : Visibility.Collapsed;
        cell.Dot.SetResourceReference(Shape.FillProperty, selected ? "Brush.Text.OnAccent" : "Brush.Shell.Accent");

        if (selected) button.SetResourceReference(BackgroundProperty, "Brush.Button.Primary");
        else button.ClearValue(BackgroundProperty);
        if (today && !selected) button.SetResourceReference(BorderBrushProperty, "Brush.Shell.Accent");
        else button.ClearValue(BorderBrushProperty);
        button.SetResourceReference(ForegroundProperty, selected ? "Brush.Text.OnAccent" : today ? "Brush.Link" : "Brush.Text.Primary");

        AutomationProperties.SetName(button, date.ToString("yyyy年M月d日", CultureInfo.InvariantCulture));
        var status = new List<string>(3);
        if (today) status.Add("今天");
        if (selected) status.Add("已选中");
        if (marked) status.Add("有录音或纪要");
        AutomationProperties.SetItemStatus(button, string.Join("，", status));
    }
}
