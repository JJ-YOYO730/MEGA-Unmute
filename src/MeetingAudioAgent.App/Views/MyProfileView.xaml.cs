using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Meetings;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App.Views;

public partial class MyProfileView : System.Windows.Controls.UserControl
{
    private ProfileService? _service;
    private ProfileOverview? _overview;
    private CancellationTokenSource? _loading;
    private bool _readOnly;
    private bool _writing;
    private Func<Guid, Task> _openMeeting = null!;
    private Func<Guid, string, bool, Task> _openEvidence = null!;
    private Action _choosePerson = null!;

    public MyProfileView()
    {
        InitializeComponent();
        IsVisibleChanged += async (_, _) =>
        {
            if (IsVisible) await LoadAsync();
            else Clear();
        };
    }

    internal void Connect(AppServices services, Func<Guid, Task> openMeeting, Func<Guid, string, bool, Task> openEvidence, Action choosePerson)
    {
        _service = services.Profiles;
        _readOnly = services.IsReviewOnly;
        _openMeeting = openMeeting;
        _openEvidence = openEvidence;
        _choosePerson = choosePerson;
        if (IsVisible) _ = LoadAsync();
    }

    private void Clear()
    {
        _loading?.Cancel();
        _loading = null;
        _overview = null;
        Entries.Children.Clear();
        ProfileFields.IsEnabled = false;
        ChoosePerson.Visibility = Visibility.Collapsed;
        Person.Text = "";
    }

    private async Task LoadAsync(string? result = null)
    {
        if (!IsVisible || _service is not { } service) return;
        Clear();
        using var load = new CancellationTokenSource();
        _loading = load;
        UiFeedback.Show(Feedback, "正在读取档案…");
        try
        {
            var view = await Task.Run(() => service.GetAsync(load.Token), load.Token);
            if (!ReferenceEquals(_loading, load) || load.IsCancellationRequested || !IsVisible) return;
            _overview = view;
            Person.Text = view.Name ?? "请先确认本人的人物档案";
            ChoosePerson.Visibility = view.PersonId is null && !_readOnly ? Visibility.Visible : Visibility.Collapsed;
            ProfileFields.IsEnabled = view.PersonId.HasValue && !_readOnly;
            AllowMinutes.IsChecked = view.Sources.HasFlag(ProfileSources.Minutes);
            AllowTranscript.IsChecked = view.Sources.HasFlag(ProfileSources.Transcript);
            AllowCalendar.IsChecked = view.Sources.HasFlag(ProfileSources.Calendar);
            AllowManual.IsChecked = view.Sources.HasFlag(ProfileSources.Manual);
            AddNote.IsEnabled = AllowManual.IsChecked == true;
            ImportCalendar.IsEnabled = AllowCalendar.IsChecked == true;
            if (view.PersonId is null) UiFeedback.Show(Feedback, "在「人物」选择本人后，可为档案设置资料范围。");
            else if (result is not null) UiFeedback.Show(Feedback, result, StatusTone.Success);
            else if (view.Sources == ProfileSources.None) UiFeedback.Show(Feedback, "勾选允许使用的资料，再保存使用范围。");
            else if (view.Entries.Count == 0) UiFeedback.Show(Feedback, "当前资料没有足够证据形成条目。");
            else UiFeedback.Show(Feedback, $"共 {view.Entries.Count} 条，展开条目可查看出处和时间。");
            Render(view);
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(_loading, load) && IsVisible) UiFeedback.Show(Feedback, ex.Message, StatusTone.Error);
        }
        finally { if (ReferenceEquals(_loading, load)) _loading = null; }
    }

    private void Render(ProfileOverview view)
    {
        var zone = MeetingTime.GetTimeZone(view.TimeZoneId);
        foreach (var group in view.Entries.GroupBy(entry => entry.Section))
        {
            var section = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
            section.Children.Add(Text(SectionTitle(group.Key), "SectionTitle"));
            foreach (var entry in group) section.Children.Add(RenderEntry(entry, zone));
            Entries.Children.Add(section);
        }
    }

    private FrameworkElement RenderEntry(ProfileEntry entry, TimeZoneInfo zone)
    {
        var heading = new StackPanel();
        heading.Children.Add(Text(entry.Text, "BodyText"));
        heading.Children.Add(Text(Status(entry.Status) + (entry.UserEdited && entry.Status != ProfileEntryStatus.UserProvided ? " · 已修正" : "") +
            " · " + string.Join("、", entry.Evidence.Select(item => SourceTitle(item.Type)).Distinct()), "Caption"));

        var content = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var source in entry.Evidence)
        {
            var when = source.AllDay is { } day ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " 全天"
                : source.TimeUtc is { } instant ? TimeZoneInfo.ConvertTime(instant, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : "日期待确认";
            var offset = source.StartMs is { } start ? " · 录音 " + MainViewModel.FormatTime(start) : "";
            var meta = source.Source + " · " + when + offset;
            content.Children.Add(Text(meta, "Caption"));
            if (source.Text != entry.Text) content.Children.Add(Text(source.Text, "BodyText"));
            if (source.MeetingId is not { } meeting) continue;
            var links = new WrapPanel();
            if (source.UtteranceId is { } line)
            {
                links.Children.Add(ActionButton("查看原话", () => _openEvidence(meeting, line.ToString("N"), false), meta));
                if (source.StartMs is not null && source.EndMs > source.StartMs)
                    links.Children.Add(ActionButton("试听原话", () => _openEvidence(meeting, line.ToString("N"), true), meta));
            }
            else links.Children.Add(ActionButton("打开纪要", () => _openMeeting(meeting), meta));
            content.Children.Add(links);
        }
        if (!_readOnly)
        {
            var actions = new WrapPanel();
            actions.Children.Add(ActionButton("修改", () => EditAsync(entry), entry.Text));
            actions.Children.Add(ActionButton("删除", () => DeleteAsync(entry), entry.Text));
            content.Children.Add(actions);
        }

        var card = new Border { Child = new Expander { Header = heading, Content = content },
            Padding = new Thickness(13, 8, 13, 8), Margin = new Thickness(0, 0, 0, 8) };
        card.SetResourceReference(StyleProperty, "Panel");
        return card;
    }

    private async void SaveSources_Click(object sender, RoutedEventArgs e)
    {
        var sources = (AllowMinutes.IsChecked == true ? ProfileSources.Minutes : ProfileSources.None)
            | (AllowTranscript.IsChecked == true ? ProfileSources.Transcript : ProfileSources.None)
            | (AllowCalendar.IsChecked == true ? ProfileSources.Calendar : ProfileSources.None)
            | (AllowManual.IsChecked == true ? ProfileSources.Manual : ProfileSources.None);
        await ChangeAsync(async (service, id) => { await service.SaveSourcesAsync(id, sources); return "已保存资料使用范围。"; });
    }

    private async void AddNote_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ProfileEntryDialog { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
            await ChangeAsync(async (service, id) => { await service.AddManualAsync(id, dialog.Section, dialog.EntryText); return "已添加补充。"; });
    }

    private async void ImportCalendar_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog { Title = "选择本机日程文件", Filter = "iCalendar 文件 (*.ics)|*.ics" };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        await ChangeAsync(async (service, id) =>
        {
            var result = await service.ImportCalendarAsync(id, picker.FileName);
            return $"已读取 {result.Imported} 项安排。" + (result.Skipped == 0 ? "" : $" 跳过 {result.Skipped} 项已删除、循环或无有效日期的安排。");
        });
    }

    private Task EditAsync(ProfileEntry entry)
    {
        var dialog = new ProfileEntryDialog(entry) { Owner = Window.GetWindow(this) };
        return dialog.ShowDialog() == true
            ? ChangeAsync(async (service, id) => { await service.EditAsync(id, entry.Id, dialog.EntryText); return "已保存档案修正。"; })
            : Task.CompletedTask;
    }

    private async Task DeleteAsync(ProfileEntry entry)
    {
        if (!await DangerConfirmationDialog.ConfirmAsync(this, "删除后该条目将从档案中移除", entry.Text, "删除条目")) return;
        await ChangeAsync(async (service, id) => { await service.DeleteAsync(id, entry.Id); return "已删除档案条目。"; });
    }

    private async Task ChangeAsync(Func<ProfileService, Guid, Task<string>> change)
    {
        if (_writing || _readOnly || _service is not { } service || _overview?.PersonId is not { } personId) return;
        _writing = true;
        Clear();
        UiFeedback.Show(Feedback, "正在保存…");
        try { await LoadAsync(await Task.Run(() => change(service, personId))); }
        catch (Exception ex)
        {
            await LoadAsync();
            if (IsVisible) UiFeedback.Show(Feedback, ex.Message, StatusTone.Error);
        }
        finally { _writing = false; }
    }

    private async void RefreshProfile_Click(object sender, RoutedEventArgs e) => await LoadAsync();
    private void ChoosePerson_Click(object sender, RoutedEventArgs e) => _choosePerson();

    private Button ActionButton(string label, Func<Task> action, string description)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 8, 4) };
        button.SetResourceReference(StyleProperty, "Quiet");
        AutomationProperties.SetHelpText(button, description);
        button.Click += async (_, _) =>
        {
            if (_writing) return;
            try { await action(); }
            catch (Exception ex) { if (IsVisible) UiFeedback.Show(Feedback, ex.Message, StatusTone.Error); }
        };
        return button;
    }

    internal static TextBlock Text(string value, string style)
    {
        var block = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 5) };
        block.SetResourceReference(StyleProperty, style);
        return block;
    }

    internal static string SectionTitle(ProfileSection section) => section switch
    {
        ProfileSection.Work => "工作概况",
        ProfileSection.Project => "在跟项目",
        ProfileSection.Habit => "常见工作习惯",
        ProfileSection.Collaboration => "协作关系",
        ProfileSection.Schedule => "日程安排",
        _ => ""
    };

    private static string SourceTitle(ProfileEvidenceType source) => source switch
    {
        ProfileEvidenceType.Minutes => "纪要",
        ProfileEvidenceType.Transcript => "原话",
        ProfileEvidenceType.Calendar => "日程",
        ProfileEvidenceType.Manual => "手动",
        _ => ""
    };

    private static string Status(ProfileEntryStatus status) => status switch
    {
        ProfileEntryStatus.Statement => "会议原话",
        ProfileEntryStatus.RecordedAction => "纪要记录的待办",
        ProfileEntryStatus.Planned => "有过安排",
        ProfileEntryStatus.UserProvided => "本人补充",
        _ => ""
    };
}
