using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Shapes;
using MeetingAudioAgent.App.Presentation;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App.Views;

public partial class TodayView
{
    internal void ShowCompanionCards(IReadOnlyList<CompanionNowRow> cards, Func<string, Task> open)
    {
        CompanionNowList.Children.Clear();
        CompanionNowPanel.Visibility = cards.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var card in cards.Take(3))
        {
            var row = MakeCompanionRow(card);
            row.Click += async (_, _) => await open(card.Id);
            CompanionNowList.Children.Add(row);
        }
        if (cards.Count == 0) return;
        var more = new Button { Content = $"全部 {cards.Count} 条 ›", HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        more.SetResourceReference(StyleProperty, "DaySourceButton");
        more.Click += async (_, _) =>
        {
            if (ShowAllCompanionCards(cards) is { } id) await open(id);
        };
        CompanionNowList.Children.Add(more);
    }

    private string? ShowAllCompanionCards(IReadOnlyList<CompanionNowRow> cards)
    {
        var owner = Window.GetWindow(this);
        if (owner is null) return null;
        string? selected = null;
        var rows = new StackPanel { Margin = new Thickness(12) };
        var list = new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var close = new Button { Content = "关闭", IsCancel = true, Margin = new Thickness(12), HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        close.SetResourceReference(StyleProperty, "Quiet");
        var body = new DockPanel();
        DockPanel.SetDock(close, Dock.Bottom);
        body.Children.Add(close);
        body.Children.Add(list);
        var dialog = new Window
        {
            Title = "此刻 · 全部提醒", Owner = owner, Content = body, ShowInTaskbar = false,
            Width = 450, SizeToContent = SizeToContent.Height, MaxHeight = SystemParameters.WorkArea.Height * .8,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize
        };
        foreach (var card in cards)
        {
            var row = MakeCompanionRow(card);
            row.Click += (_, _) => { selected = card.Id; dialog.DialogResult = true; };
            rows.Children.Add(row);
        }
        return dialog.ShowDialog() == true ? selected : null;
    }

    private static Button MakeCompanionRow(CompanionNowRow card)
    {
        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = card.Title, FontWeight = FontWeights.SemiBold, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        var time = new TextBlock { Text = card.PipTime, FontSize = 13 };
        time.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Shell.Secondary");
        content.Children.Add(time);
        var summary = new TextBlock { Text = card.Summary, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
        summary.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Shell.Secondary");
        content.Children.Add(summary);
        var body = new DockPanel();
        var dot = new Ellipse
        {
            Width = 6, Height = 6, Margin = new Thickness(0, 7, 10, 0), VerticalAlignment = VerticalAlignment.Top,
            Visibility = card.IsUnread ? Visibility.Visible : Visibility.Hidden
        };
        dot.SetResourceReference(Shape.FillProperty, "Brush.Accent");
        DockPanel.SetDock(dot, Dock.Left);
        body.Children.Add(dot);
        var avatar = PipAvatar.Create(card.Pose, PipAvatar.CompactSize);
        avatar.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(avatar, Dock.Left);
        body.Children.Add(avatar);
        body.Children.Add(content);
        var row = new Button
        {
            Content = body, HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 6, 8, 6), Tag = card.Id, ToolTip = card.IsUnread ? "蓝点表示未读" : null
        };
        row.SetResourceReference(StyleProperty, "Quiet");
        AutomationProperties.SetName(row, (card.IsUnread ? "未读，" : "") + card.Title + "，" + card.PipTime);
        return row;
    }
}
