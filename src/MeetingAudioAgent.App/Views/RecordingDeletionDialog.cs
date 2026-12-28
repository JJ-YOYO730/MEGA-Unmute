using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using MeetingAudioAgent.App.ViewModels;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;

namespace MeetingAudioAgent.App.Views;

internal class DangerConfirmationDialog : Window
{
    protected StackPanel Details { get; } = new();
    internal Button ConfirmButton { get; }

    protected DangerConfirmationDialog(string title, string action, bool danger = true)
    {
        Title = title;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Width = 516;
        SizeToContent = SizeToContent.Height;
        SetResourceReference(StyleProperty, typeof(Window));

        var panel = new StackPanel { Margin = new Thickness(24) };
        var heading = new TextBlock { Text = Title, FontSize = 22, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        panel.Children.Add(heading);
        panel.Children.Add(new ScrollViewer { Content = Details, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var buttons = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 24, 0, 0)
        };
        var cancel = new Button { Content = "取消", IsCancel = true, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        buttons.Children.Add(cancel);
        ConfirmButton = new Button { Content = action };
        ConfirmButton.SetResourceReference(StyleProperty, danger ? "Quiet" : "Primary");
        if (danger)
        {
            ConfirmButton.BorderThickness = new Thickness(0);
            ConfirmButton.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "Brush.Danger.Foreground");
        }
        ConfirmButton.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(ConfirmButton);
        panel.Children.Add(buttons);
        var surface = new Border
        {
            Child = panel, BorderThickness = new Thickness(1), Margin = new Thickness(16), CornerRadius = new CornerRadius(12),
            Effect = new DropShadowEffect { BlurRadius = 26, ShadowDepth = 4, Direction = 270, Opacity = 0.24 }
        };
        surface.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
        surface.SetResourceReference(Border.BorderBrushProperty, "Brush.Shell.Separator");
        Content = surface;
        Loaded += (_, _) => cancel.Focus();
    }

    internal static async Task<bool> ConfirmAsync(DependencyObject anchor, string title, string details, string action, bool danger = true)
    {
        await Dispatcher.Yield(DispatcherPriority.Background);
        return Confirm(anchor, title, details, action, danger);
    }

    internal static bool Confirm(DependencyObject anchor, string title, string details, string action, bool danger = false)
    {
        var owner = Window.GetWindow(anchor) ?? System.Windows.Application.Current.MainWindow;
        if (owner?.OwnedWindows.OfType<DangerConfirmationDialog>().Any(item => item.IsVisible) == true) return false;
        var dialog = new DangerConfirmationDialog(title, action, danger);
        if (owner?.IsVisible == true) dialog.Owner = owner;
        dialog.Details.Children.Add(Paragraph(details, 0));
        return dialog.ShowWithBackdrop();
    }

    internal bool ShowWithBackdrop()
    {
        if (Owner is not { IsVisible: true } owner || PresentationSource.FromVisual(owner)?.CompositionTarget is not { } target)
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return ShowDialog() == true;
        }
        var origin = target.TransformFromDevice.Transform(owner.PointToScreen(new System.Windows.Point()));
        // An owned window covers the hosted WebView as well as the WPF chrome.
        var backdrop = new Window
        {
            Owner = owner, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, AllowsTransparency = true,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(61, 15, 23, 42)),
            ShowInTaskbar = false, ShowActivated = false, Focusable = false, IsHitTestVisible = false,
            Left = origin.X, Top = origin.Y, Width = owner.ActualWidth, Height = owner.ActualHeight
        };
        void Align(object? sender, EventArgs e)
        {
            MainWindow.AlignModalWindow(owner, backdrop, backdrop: true);
            MainWindow.AlignModalWindow(owner, this, backdrop: false);
        }
        backdrop.Show();
        MainWindow.AlignModalWindow(owner, backdrop, backdrop: true);
        Loaded += Align;
        ContentRendered += Align;
        owner.LocationChanged += Align;
        try { return ShowDialog() == true; }
        finally
        {
            owner.LocationChanged -= Align;
            ContentRendered -= Align;
            Loaded -= Align;
            backdrop.Close();
        }
    }

    protected static TextBlock Paragraph(string text, int top)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };
        block.SetResourceReference(StyleProperty, "Hint");
        return block;
    }
}

internal sealed class RecordingDeletionDialog : DangerConfirmationDialog
{
    internal CheckBox RecycleImported { get; }
    internal bool RecycleImportedAudio => RecycleImported.Visibility == Visibility.Visible && RecycleImported.IsChecked == true;

    internal RecordingDeletionDialog(IReadOnlyList<RecordingRow> rows, bool meeting = false, bool permanent = false)
        : base(permanent ? "彻底删除后无法恢复" : "删除后 30 天内可在最近删除中恢复",
            permanent ? "彻底删除" : meeting ? "删除会议" : rows.Count == 1 ? "删除录音" : $"删除 {rows.Count} 项录音")
    {
        foreach (var row in rows.Take(3))
            Details.Children.Add(new TextBlock { Text = row.DisplayTitle, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 4) });
        if (rows.Count > 3) Details.Children.Add(new TextBlock { Text = $"另有 {rows.Count - 3} 项" });

        Details.Children.Add(Paragraph(permanent
            ? "Unmute 将清除这条录音保存的音频、转写和纪要，并移除由它产生的未确认自动声纹。依赖本场验证的自动样本将停用。人工确认的声纹和外部手工修改的文件会保留。"
            : "录音、转写、纪要和待确认建议将移到「最近删除」。\n已确认的跟进会保留。", 12));
        if (!permanent && rows.Any(row => !row.Model.IsImported))
            Details.Children.Add(Paragraph("Unmute 采集的音频将移到 Windows 回收站。", 8));

        RecycleImported = new CheckBox
        {
            Content = "同时把原始音频移到回收站",
            Margin = new Thickness(0, 12, 0, 0),
            IsChecked = false,
            Visibility = !permanent && rows.Any(row => row.Model.IsImported) ? Visibility.Visible : Visibility.Collapsed
        };
        Details.Children.Add(RecycleImported);
    }
}
