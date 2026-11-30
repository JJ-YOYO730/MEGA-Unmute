using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MeetingAudioAgent.Core.Domain;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;

namespace MeetingAudioAgent.App.Views;

internal sealed class RetranscriptionDialog : Window
{
    internal bool SeparateChannels { get; private set; }

    internal RetranscriptionDialog(RecordingSummary recording)
    {
        Title = "重新转写";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(StyleProperty, typeof(Window));

        var panel = new StackPanel { Margin = new Thickness(22) };
        var heading = new TextBlock
        {
            Text = "重新转写会计费，并覆盖原转写、手动修订和人物归属",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        heading.SetResourceReference(StyleProperty, "SectionTitle");
        panel.Children.Add(heading);
        var mode = new ComboBox { Margin = new Thickness(0, 0, 0, 12) };
        AutomationProperties.SetName(mode, "重新转写方式");
        mode.Items.Add(recording.UsesSeparateChannels ? "按当前方式（麦克风和电脑双声道，按两路提交）" : "按当前方式（混合声道）");
        if (!recording.UsesSeparateChannels && recording.ChannelLayout == CaptureChannelLayout.LeftMicrophoneRightComputer)
            mode.Items.Add("按麦克风和电脑双声道（按两路提交）");
        mode.SelectedIndex = 0;
        panel.Children.Add(mode);

        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) });
        var confirm = new Button { Content = "确认重新转写", ToolTip = "已提交的请求可能已计费。" };
        AutomationProperties.SetHelpText(confirm, heading.Text + "。已提交的请求可能已计费。");
        confirm.SetResourceReference(StyleProperty, "Primary");
        confirm.Click += (_, _) =>
        {
            SeparateChannels = recording.UsesSeparateChannels || mode.SelectedIndex == 1;
            DialogResult = true;
        };
        buttons.Children.Add(confirm);
        panel.Children.Add(buttons);
        Content = panel;
        Loaded += (_, _) => mode.Focus();
    }
}
