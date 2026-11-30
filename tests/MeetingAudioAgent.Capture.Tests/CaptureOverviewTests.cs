using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.App.Views;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class CaptureOverviewTests
{
    [Fact]
    public void KeepsPendingRecoveryInCaptureControlAndShowsCurrentCaptureState()
    {
        Assert.Equal(CaptureOverviewPhase.Preparing, CaptureOverview.From(new()).Phase);
        var idle = new CaptureStatus { IsInitialized = true, CanStart = true };
        Assert.Equal(CaptureOverviewPhase.Idle, CaptureOverview.From(idle).Phase);
        var monitoring = idle with { IsMonitoring = true };
        Assert.Equal(CaptureOverviewPhase.Monitoring, CaptureOverview.From(monitoring).Phase);
        Assert.Equal(CaptureOverviewPhase.Starting, CaptureOverview.From(monitoring with { IsStarting = true, IsSaving = true }).Phase);
        var pending = new CapturePending(Guid.NewGuid(), "测试录音", DateTimeOffset.UnixEpoch, "local.mp3.partial",
            "录音中断，暂存在本地。", false, true);
        var withPending = monitoring with { Pending = [pending] };
        var overview = CaptureOverview.From(withPending);
        Assert.Equal(CaptureOverviewPhase.Monitoring, overview.Phase);
        Assert.Null(overview.Detail);
        Assert.Null(overview.Explanation);
        var recoveryFailure = withPending with { Issue = "无法恢复本地录音。", IsRecoveryIssue = true };
        Assert.Equal(overview, CaptureOverview.From(recoveryFailure));
        var deviceFailure = withPending with { Issue = "麦克风不可用。" };
        Assert.Equal(CaptureOverviewPhase.Attention, CaptureOverview.From(deviceFailure).Phase);
        Assert.Equal(deviceFailure.Issue, CaptureOverview.From(deviceFailure).Explanation);
        Assert.Same(pending, Assert.Single(recoveryFailure.Pending));
        Assert.Equal(CaptureOverviewPhase.Saving, CaptureOverview.From(withPending with { IsSaving = true }).Phase);
        Assert.Equal(CaptureOverviewPhase.Recording, CaptureOverview.From(withPending with { IsRecording = true }).Phase);

        var legacyBlocked = CaptureOverview.From(withPending with { IsMonitoring = false, BlockedByLegacyRecorder = true });
        Assert.Equal(CaptureOverviewPhase.Blocked, legacyBlocked.Phase);
        Assert.Equal("旧版 MeetingRecorder 正在运行", legacyBlocked.Detail);
    }

    [Fact]
    public void RecordingReportTicksAndSavedHistoryDoNotChangeTheOverviewPhaseOrCaption()
    {
        var report = new CaptureReport(Guid.NewGuid(), "测试录音", DateTimeOffset.UnixEpoch, null, TimeSpan.Zero,
            false, null, null, null, "无法确认会议静音", 0, 0, 0, 0, 0, []);
        var first = new CaptureStatus { IsInitialized = true, IsRecording = true, Report = report };
        var later = first with { Report = report with { Duration = TimeSpan.FromSeconds(3) } };
        Assert.Equal(CaptureOverview.From(first), CaptureOverview.From(later));

        var stopped = later with { IsRecording = false, Message = "录音已保存并加入录音列表。", LastSavedPath = "local.mp3" };
        Assert.Equal(CaptureOverviewPhase.Idle, CaptureOverview.From(stopped).Phase);
        Assert.Equal(CaptureOverviewPhase.Monitoring, CaptureOverview.From(stopped with { IsMonitoring = true }).Phase);
    }
}
