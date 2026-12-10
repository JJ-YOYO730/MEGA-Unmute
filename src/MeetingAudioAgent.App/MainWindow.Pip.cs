using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private PipFloatWindow? _floatingPip;
    private DispatcherTimer? _pipWake;
    private bool _pipQuiet, _pipEnabled, _pipStopped, _pipPresentation;
    private bool _pipMinutesInitialized;
    private DateTimeOffset? _pipHiddenUntil, _pipBubbleUntil;
    private MeetingSummary? _pipRecentMinutes;
    private (string Label, ProcessingEstimate? Estimate)? _pipProcessing;

    internal async Task RefreshPipPreferencesAsync()
    {
        if (_noTray || _services.IsReviewOnly || _pipStopped) return;
        try
        {
            var preferences = await Task.Run(() => (_services.Companion.ReadSettings().FloatingPipEnabled,
                _services.Companion.IsQuiet(isRecording: false)));
            if (_pipStopped) return;
            (_pipEnabled, _pipQuiet) = preferences;
            UpdateFloatingPip();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine("未能读取悬浮 Pip 设置：" + error.Message);
        }
    }

    private void UpdatePipMinutes()
    {
        if (_noTray || _pipStopped) return;
        var recent = ViewModel.Recordings.Select(row => row.Meeting)
            .OfType<MeetingSummary>().Where(item => item.HasMinutes && !item.IsProvisionalMinutes)
            .MaxBy(item => item.MinutesCreatedAtUtc ?? item.StartUtc);
        if (_pipMinutesInitialized && recent is not null && recent.CurrentVersionId != _pipRecentMinutes?.CurrentVersionId &&
            recent.MinutesCreatedAtUtc is { } created && created >= DateTimeOffset.UtcNow.AddMinutes(-3))
            _pipBubbleUntil = DateTimeOffset.UtcNow.AddSeconds(12);
        if (recent is null) _pipBubbleUntil = null;
        _pipRecentMinutes = recent;
        _pipMinutesInitialized = true;
        UpdateFloatingPip();
        RequestPipNotes();
    }

    private void SetPipPresentation(bool active)
    {
        _pipPresentation = active;
        UpdateFloatingPip();
    }

    private void PauseFloatingPip()
    {
        _pipHiddenUntil = DateTimeOffset.UtcNow.AddHours(1);
        UpdateFloatingPip();
    }

    private void UpdateFloatingPip()
    {
        if (_noTray || _pipStopped) return;
        var now = DateTimeOffset.UtcNow;
        var capture = Recorder?.Current;
        var silent = _pipPresentation;
        if (silent || !_pipEnabled || _pipQuiet || _pipHiddenUntil > now) _pipBubbleUntil = null;
        if (!_pipEnabled || _pipHiddenUntil > now || (silent && capture?.IsRecording != true))
        {
            _floatingPip?.Conceal();
            SchedulePipWake(now);
            return;
        }

        var hasRecent = _pipRecentMinutes is not null;
        var canStart = capture?.CanStart == true;
        var overview = Volatile.Read(ref _captureOverview)?.Phase;
        PipDisplay next = capture?.IsRecording == true ? new(PipFloatState.Recording, "正在录音",
                RecordingSince: capture.StartedAt, HasRecent: hasRecent, Silent: silent, Level: capture.Level)
            : _pipQuiet ? new PipDisplay(PipFloatState.Quiet, "勿扰")
            : capture?.IsStarting == true || capture?.IsSaving == true ? new(PipFloatState.Processing,
                capture.IsStarting ? "正在启动录音" : "正在保存录音", HasRecent: hasRecent)
            : _pipProcessing is { } job ? new(PipFloatState.Processing, job.Label, canStart,
                Progress: job.Estimate, HasRecent: hasRecent, ProcessingJob: true)
            : _pipBubbleUntil > now && hasRecent ? new(PipFloatState.Ready, "纪要已整理", canStart,
                Summary: OneLine(_pipRecentMinutes!.ShortSummary), HasRecent: true, BubbleVersion: _pipRecentMinutes.CurrentVersionId)
            : overview is CaptureOverviewPhase.Attention or CaptureOverviewPhase.Blocked
                || _trayCompanionPending || _queueNeedsAttention || _localComponentsNeedAttention || _followUpsDue
                ? new(PipFloatState.Attention, "有事项需要处理", canStart, HasRecent: hasRecent)
            : new(PipFloatState.Idle, "空闲", canStart, HasRecent: hasRecent,
                Busy: ViewModel.Recordings.Count(row => row.Meeting?.StartUtc?.ToLocalTime().Date == DateTime.Today) >= 4);
        // Three or more due follow-ups: Pip looks a little concerned (idle or attention only).
        next = next with { Backlog = _followUpsDueCount >= 3 };

        if (next.State != PipFloatState.Quiet || _floatingPip is not null)
        {
            if (_floatingPip is null)
            {
                _floatingPip = new(_services.Pip, RunPipCommandAsync);
                _floatingPip.PanelWave.IsVisibleChanged += (_, _) => RefreshRecordingWaveforms();
                _floatingPip.StateChanged += (_, _) => RefreshRecordingWaveforms();
                ApplyPipOutfit();
                RequestPipNotes();
            }
            _floatingPip.Present(next);
        }
        SchedulePipWake(now);
    }

    private static string? OneLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var first = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return first is { Length: > 100 } ? first[..99] + "…" : first;
    }

    private void SchedulePipWake(DateTimeOffset now)
    {
        _pipWake?.Stop();
        var due = new[] { _pipBubbleUntil, _pipHiddenUntil }.Where(time => time > now).Min();
        if (due is null) return;
        if (_pipWake is null)
        {
            _pipWake = new(DispatcherPriority.Background);
            _pipWake.Tick += (_, _) => { _pipWake.Stop(); UpdateFloatingPip(); };
        }
        _pipWake.Interval = due.Value - now;
        _pipWake.Start();
    }

    private async Task<PipCommandResult> RunPipCommandAsync(PipCommand action)
    {
        try
        {
            switch (action)
            {
                case PipCommand.Capture when _services.Capture is { } capture:
                    if (capture.Current.IsRecording) await capture.StopAsync();
                    else if (capture.Current.CanStart) await capture.StartManualAsync();
                    return new(capture.Current.Issue);
                case PipCommand.Mark when _services.Capture is { } source:
                    var mark = _services.Pip.Mark(source.Current, DateTimeOffset.UtcNow);
                    return mark is { } offset ? new("已记下 · " + MainViewModel.FormatTime(offset), Marked: true) : new("录音结束，未添加标记。");
                case PipCommand.Recent when _pipRecentMinutes is { } meeting:
                    _pipBubbleUntil = null;
                    UpdateFloatingPip();
                    ShowFromTray();
                    await RunAsync(() => OpenMeetingAsync(meeting.Id));
                    break;
                case PipCommand.CompletePromise or PipCommand.Letter:
                    return await RunPipNoteCommandAsync(action);
                case PipCommand.Hide:
                    PauseFloatingPip();
                    break;
                case PipCommand.Presentation:
                    SetPipPresentation(true);
                    break;
                case PipCommand.Main:
                    ShowFromTray();
                    break;
                case PipCommand.Settings:
                    ShowFromTray();
                    OpenCompanionSettings();
                    break;
            }
            return default;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            return new("悬浮 Pip 操作未完成：" + error.Message);
        }
    }

    private void CelebratePipCompletion() => _floatingPip?.Celebrate();

    private void PipTaskCompleted(object? sender, EventArgs e) =>
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(CelebratePipCompletion));

    private void StopFloatingPip()
    {
        _pipStopped = true;
        _pipWake?.Stop();
        _floatingPip?.Close();
        _floatingPip = null;
    }
}
