using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MeetingAudioAgent.Core.Assistant;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBox = System.Windows.Controls.TextBox;

namespace MeetingAudioAgent.App.Views;

internal sealed class ProfileEntryDialog : Window
{
    internal ProfileSection Section { get; private set; }
    internal string EntryText { get; private set; } = "";

    internal ProfileEntryDialog(ProfileEntry? entry = null)
    {
        Title = entry is null ? "添加档案补充" : "修改档案条目";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SetResourceReference(StyleProperty, typeof(Window));

        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(MyProfileView.Text(Title, "ViewTitle"));
        var choose = new ComboBox { Margin = new Thickness(0, 8, 0, 8), DisplayMemberPath = nameof(SectionChoice.Label) };
        AutomationProperties.SetName(choose, "选择档案栏目");
        if (entry is null)
        {
            choose.ItemsSource = Enum.GetValues<ProfileSection>().Where(section => section != ProfileSection.Schedule)
                .Select(section => new SectionChoice(section, MyProfileView.SectionTitle(section))).ToArray();
            choose.SelectedIndex = 0;
            panel.Children.Add(choose);
        }

        var text = new TextBox { Text = entry?.Text ?? "", MaxLength = 500, AcceptsReturn = true, MinHeight = 102, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 192, Margin = new Thickness(0, 4, 0, 8) };
        AutomationProperties.SetName(text, "档案内容");
        panel.Children.Add(text);
        var feedback = MyProfileView.Text("", "Caption");
        panel.Children.Add(feedback);
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) });
        var save = new Button { Content = "保存", IsDefault = true };
        save.SetResourceReference(StyleProperty, "Primary");
        save.Click += (_, _) =>
        {
            if (text.Text.Trim() is not { Length: > 0 } content) { feedback.Text = "请输入档案内容。"; return; }
            EntryText = content;
            Section = entry?.Section ?? ((SectionChoice)choose.SelectedItem).Section;
            DialogResult = true;
        };
        buttons.Children.Add(save);
        panel.Children.Add(buttons);
        Content = panel;
        Loaded += (_, _) => text.Focus();
    }

    private sealed record SectionChoice(ProfileSection Section, string Label);
}
