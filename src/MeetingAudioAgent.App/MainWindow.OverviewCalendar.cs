using System.Windows.Threading;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private DispatcherTimer? _overviewMarksTimer;
    private CancellationTokenSource? _overviewMarksRequest;

    private DateOnly OverviewToday() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now,
        MeetingTime.GetTimeZone(_services.Settings.MeetingsTimeZoneId)).DateTime);

    private void ConnectOverviewCalendar()
    {
        SyncOverviewCalendarSelection(Today.Day);
        Today.DaySelected += SyncOverviewCalendarSelection;
        OverviewCalendar.DateSelected += day => _ = OpenOverviewDateAsync(day);
        OverviewCalendar.MonthChanged += _ => RequestOverviewCalendarMarks();

        var marksTimer = _overviewMarksTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(160)
        };
        marksTimer.Tick += async (_, _) =>
        {
            marksTimer.Stop();
            await RefreshOverviewCalendarMarksAsync();
        };
        var dateClock = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(1) };
        dateClock.Tick += (_, _) => RefreshOverviewToday();
        dateClock.Start();
        Activated += (_, _) => RefreshOverviewToday();
        _services.Meetings.Changed += OverviewMeetingsChanged;
        _services.Calendar.Changed += OverviewMeetingsChanged;
        Closed += (_, _) =>
        {
            _services.Meetings.Changed -= OverviewMeetingsChanged;
            _services.Calendar.Changed -= OverviewMeetingsChanged;
            _overviewMarksTimer = null;
            marksTimer.Stop();
            dateClock.Stop();
            _overviewMarksRequest?.Cancel();
        };
        RequestOverviewCalendarMarks();
    }

    private void OverviewMeetingsChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_overviewMarksTimer is null) return;
            RefreshOverviewToday();
            RequestOverviewCalendarMarks();
        }, DispatcherPriority.Background);

    private void SyncOverviewCalendarSelection(DateOnly selected) =>
        OverviewCalendar.SetSelection(selected, OverviewToday(), followSelection: true);

    private void RefreshOverviewToday() =>
        OverviewCalendar.SetSelection(_todayWeb?.Day ?? Today.Day, OverviewToday(), followSelection: false);

    private Task OpenOverviewDateAsync(DateOnly day)
    {
        if (Pages.SelectedIndex != (int)AppPage.Today) Navigate(AppPage.Today);
        if (Pages.SelectedIndex != (int)AppPage.Today) return Task.CompletedTask;
        if (App.WebUiEnabled)
        {
            _todayWeb?.SelectDay(day, openOverview: true);
            return Task.CompletedTask;
        }
        return RunAsync(() => Today.SelectDayAsync(day));
    }

    private void RequestOverviewCalendarMarks()
    {
        _overviewMarksRequest?.Cancel();
        _overviewMarksTimer?.Start();
    }

    private async Task RefreshOverviewCalendarMarksAsync()
    {
        if (_overviewMarksRequest is not null)
        {
            _overviewMarksTimer?.Start();
            return;
        }
        var month = OverviewCalendar.DisplayedMonth;
        using var request = new CancellationTokenSource();
        _overviewMarksRequest = request;
        var token = request.Token;
        try
        {
            var dates = await Task.Run(async () =>
            {
                var recorded = await _services.Meetings.GetOverviewMarkedDatesAsync(month, token);
                if (!_services.Calendar.IsOverviewEnabled) return recorded;
                try
                {
                    return CalendarOverview.MergeMarkedDates(recorded, _services.Calendar.LoadSnapshot(), month,
                        MeetingTime.GetTimeZone(_services.Settings.MeetingsTimeZoneId), token);
                }
                catch (Exception error) when (error is not OutOfMemoryException and not OperationCanceledException)
                {
                    return recorded;
                }
            }, token);
            if (!token.IsCancellationRequested && OverviewCalendar.DisplayedMonth == month)
                OverviewCalendar.SetMarkedDates(dates);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!token.IsCancellationRequested) AppLog.Write("OverviewCalendar", error);
        }
        finally
        {
            _overviewMarksRequest = null;
        }
    }
}
