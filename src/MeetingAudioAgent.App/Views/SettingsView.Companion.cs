using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Assistant;
using TextBox = System.Windows.Controls.TextBox;

namespace MeetingAudioAgent.App.Views;

public partial class SettingsView
{
    private CompanionSettings? _savedCompanion;
    private bool _savedWeekdaysOnly = true;
    private Dictionary<string, object>? _savedCompanionForm;
    private bool _companionBusy;
    private long _companionLoadRevision;
    internal event EventHandler? CompanionSettingsChanged;

    private bool HasUnsavedCompanionChanges => CountChangedFields(_savedCompanionForm) != 0;

    private void UpdateCompanionActionAvailability()
    {
        if (SaveCompanionSettings is null) return;
        var optionsAvailable = _savedCompanion is not null && !_companionBusy && !_services.IsReviewOnly;
        CompanionOptions.IsEnabled = optionsAvailable;
        optionsAvailable &= !_saving;
        SaveCompanionSettings.IsEnabled = optionsAvailable && HasUnsavedCompanionChanges;
        ClearCompanionMemories.IsEnabled = optionsAvailable;
    }

    internal void RefreshCompanionPreferences(bool discardChanges = false)
    {
        if (_services is null || _companionBusy || HasUnsavedCompanionChanges && !discardChanges) return;
        _ = LoadCompanionPreferencesAsync(++_companionLoadRevision, discardChanges);
    }

    private async Task LoadCompanionPreferencesAsync(long revision, bool discardChanges)
    {
        try
        {
            var (saved, weekdaysOnly) = await Task.Run(async () => (_services.Companion.ReadSettings(),
                (await _services.FollowUps.ReadStoredCenterAsync()).Settings.WeekdaysOnly));
            if (revision != _companionLoadRevision || _companionBusy || HasUnsavedCompanionChanges && !discardChanges) return;
            _savedWeekdaysOnly = weekdaysOnly;
            ApplyCompanionForm(saved);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            UiFeedback.Show(CompanionSettingsNotice, "未能读取助理设置：" + error.Message, StatusTone.Error);
        }
    }

    private void ApplyCompanionForm(CompanionSettings settings)
    {
        _loading = true;
        try
        {
            _savedCompanion = settings;
            CompanionAfterMeetingEnabled.IsChecked = settings.AfterMeeting.Enabled;
            CompanionAfterMeetingLimit.Text = settings.AfterMeeting.DailyLimit.ToString(CultureInfo.InvariantCulture);
            CompanionQuestionEnabled.IsChecked = settings.Question.Enabled;
            CompanionQuestionLimit.Text = settings.Question.DailyLimit.ToString(CultureInfo.InvariantCulture);
            CompanionWrapUpEnabled.IsChecked = settings.WrapUp.Enabled;
            CompanionWrapUpTime.Text = FormatClock(settings.WrapUpTime);
            CompanionWeekdaysOnly.IsChecked = _savedWeekdaysOnly;
            CompanionHabitsEnabled.IsChecked = settings.HabitsEnabled;
            CompanionPersonMemoryEnabled.IsChecked = settings.PersonMemoryEnabled;
            CompanionWeeklyPraiseEnabled.IsChecked = settings.WeeklyPraiseEnabled;
            CompanionFloatingPipEnabled.IsChecked = settings.FloatingPipEnabled;
            CompanionWeeklyReviewEnabled.IsChecked = settings.WeeklyReviewEnabled;
            CompanionWeeklyReviewTime.Text = FormatClock(settings.WeeklyReviewTime);
            CompanionQuietEnabled.IsChecked = settings.QuietStart.HasValue && settings.QuietEnd.HasValue;
            CompanionQuietStart.Text = FormatClock(settings.QuietStart) ?? "20:00";
            CompanionQuietEnd.Text = FormatClock(settings.QuietEnd) ?? "09:00";
            _savedCompanionForm = SnapshotFields(CompanionFields);
        }
        finally { _loading = false; }
        MarkChanged();
    }

    private static string? FormatClock(TimeOnly? value) => value?.ToString("HH:mm", CultureInfo.InvariantCulture);

    private CompanionSettings ReadCompanionForm()
    {
        var saved = _savedCompanion ?? new CompanionSettings();
        var quiet = CompanionQuietEnabled.IsChecked == true;
        TimeOnly? start = quiet ? ReadClock(CompanionQuietStart, "勿扰开始时间") : null;
        TimeOnly? end = quiet ? ReadClock(CompanionQuietEnd, "勿扰结束时间") : null;
        if (quiet && start == end)
            throw new ArgumentException("勿扰开始和结束时间需要不同。");
        return saved with
        {
            AfterMeeting = new CompanionReminder(CompanionAfterMeetingEnabled.IsChecked == true,
                CompanionAfterMeetingEnabled.IsChecked == true ? ReadLimit(CompanionAfterMeetingLimit, 10, "会后小结") : saved.AfterMeeting.DailyLimit),
            Question = new CompanionReminder(CompanionQuestionEnabled.IsChecked == true,
                CompanionQuestionEnabled.IsChecked == true ? ReadLimit(CompanionQuestionLimit, 3, "不确定就问") : saved.Question.DailyLimit),
            WrapUp = saved.WrapUp with { Enabled = CompanionWrapUpEnabled.IsChecked == true },
            WrapUpTime = CompanionWrapUpEnabled.IsChecked == true ? ReadClock(CompanionWrapUpTime, "下班收尾时间") : saved.WrapUpTime,
            WeeklyPraiseEnabled = CompanionWeeklyPraiseEnabled.IsChecked == true,
            FloatingPipEnabled = CompanionFloatingPipEnabled.IsChecked == true,
            WeeklyReviewEnabled = CompanionWeeklyReviewEnabled.IsChecked == true,
            WeeklyReviewTime = CompanionWeeklyReviewEnabled.IsChecked == true ? ReadClock(CompanionWeeklyReviewTime, "每周回看时间") : saved.WeeklyReviewTime,
            HabitsEnabled = CompanionHabitsEnabled.IsChecked == true,
            PersonMemoryEnabled = CompanionPersonMemoryEnabled.IsChecked == true,
            QuietStart = start,
            QuietEnd = end
        };
    }

    private static int ReadLimit(TextBox field, int max, string label)
    {
        if (int.TryParse(field.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= 1 && value <= max)
            return value;
        field.Focus();
        throw new ArgumentException($"{label}每天上限须为 1 至 {max}。");
    }

    private static TimeOnly ReadClock(TextBox field, string label)
    {
        if (TimeOnly.TryParseExact(field.Text.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
            return value;
        field.Focus();
        throw new ArgumentException($"{label}请按 HH:mm 填写。");
    }

    private async void SaveCompanion_Click(object sender, RoutedEventArgs e) => await _run(async () =>
    {
        try { await SaveCompanionPreferencesAsync(ReadCompanionForm(), mergeDraft: true); }
        catch (ArgumentException error) { UiFeedback.Show(CompanionSettingsNotice, error.Message, StatusTone.Error); }
    });

    internal Task SaveCompanionPreferencesAsync(CompanionSettings settings) =>
        SaveCompanionPreferencesAsync(settings, mergeDraft: false);

    private async Task SaveCompanionPreferencesAsync(CompanionSettings settings, bool mergeDraft)
    {
        if (_services.IsReviewOnly || _companionBusy) return;
        var baseline = mergeDraft ? _savedCompanion : null;
        var weekdaysOnly = CompanionWeekdaysOnly.IsChecked == true;
        _companionLoadRevision++;
        _companionBusy = true;
        UpdateCompanionActionAvailability();
        try
        {
            if (mergeDraft && weekdaysOnly != _savedWeekdaysOnly)
            {
                await Task.Run(async () =>
                {
                    var profile = (await _services.FollowUps.ReadStoredCenterAsync()).Settings;
                    await _services.FollowUps.SaveSettingsAsync(profile with { WeekdaysOnly = weekdaysOnly });
                });
                _savedWeekdaysOnly = weekdaysOnly;
                if (_savedCompanionForm is not null) _savedCompanionForm[nameof(CompanionWeekdaysOnly)] = weekdaysOnly;
            }
            var saved = await Task.Run(() =>
            {
                var service = _services.Companion;
                return baseline is null
                    ? service.UpdateSettings(_ => settings)
                    : service.UpdateSettings(latest => MergeCompanionDraft(settings, baseline, latest));
            });
            ApplyCompanionForm(saved);
            UiFeedback.Show(CompanionSettingsNotice, "已保存助理设置。", StatusTone.Success);
            CompanionSettingsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally { _companionBusy = false; MarkChanged(); }
    }

    private static CompanionSettings MergeCompanionDraft(CompanionSettings edited, CompanionSettings before, CompanionSettings latest)
    {
        static T Choice<T>(T value, T original, T current) =>
            EqualityComparer<T>.Default.Equals(value, original) ? current : value;

        static CompanionReminder Reminder(CompanionReminder value, CompanionReminder original, CompanionReminder current) => new(
            Choice(value.Enabled, original.Enabled, current.Enabled),
            Choice(value.DailyLimit, original.DailyLimit, current.DailyLimit));

        var quietEdited = edited.QuietStart != before.QuietStart || edited.QuietEnd != before.QuietEnd;
        return latest with
        {
            AfterMeeting = Reminder(edited.AfterMeeting, before.AfterMeeting, latest.AfterMeeting),
            WrapUp = Reminder(edited.WrapUp, before.WrapUp, latest.WrapUp),
            Question = Reminder(edited.Question, before.Question, latest.Question),
            WrapUpTime = Choice(edited.WrapUpTime, before.WrapUpTime, latest.WrapUpTime),
            WeeklyPraiseEnabled = Choice(edited.WeeklyPraiseEnabled, before.WeeklyPraiseEnabled, latest.WeeklyPraiseEnabled),
            FloatingPipEnabled = Choice(edited.FloatingPipEnabled, before.FloatingPipEnabled, latest.FloatingPipEnabled),
            WeeklyReviewEnabled = Choice(edited.WeeklyReviewEnabled, before.WeeklyReviewEnabled, latest.WeeklyReviewEnabled),
            WeeklyReviewTime = Choice(edited.WeeklyReviewTime, before.WeeklyReviewTime, latest.WeeklyReviewTime),
            HabitsEnabled = Choice(edited.HabitsEnabled, before.HabitsEnabled, latest.HabitsEnabled),
            PersonMemoryEnabled = Choice(edited.PersonMemoryEnabled, before.PersonMemoryEnabled, latest.PersonMemoryEnabled),
            QuietStart = quietEdited ? edited.QuietStart : latest.QuietStart,
            QuietEnd = quietEdited ? edited.QuietEnd : latest.QuietEnd
        };
    }

    private async void ClearCompanion_Click(object sender, RoutedEventArgs e) => await _run(ConfirmClearCompanionAsync);

    private async Task ConfirmClearCompanionAsync()
    {
        if (await DangerConfirmationDialog.ConfirmAsync(this, "清空后无法恢复已保存的记忆",
                "本机记录的习惯和人物相处记忆将被清除。", "清空记忆"))
            await ClearCompanionMemoriesAsync();
    }

    internal async Task ClearCompanionMemoriesAsync()
    {
        if (_services.IsReviewOnly || _companionBusy) return;
        _companionBusy = true;
        UpdateCompanionActionAvailability();
        try
        {
            await Task.Run(_services.Companion.ClearMemories);
            UiFeedback.Show(CompanionSettingsNotice, "已清空本机记忆。", StatusTone.Success);
            CompanionSettingsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally { _companionBusy = false; UpdateCompanionActionAvailability(); }
    }
}
