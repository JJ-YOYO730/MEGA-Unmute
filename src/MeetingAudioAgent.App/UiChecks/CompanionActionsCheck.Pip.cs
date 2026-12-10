using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Assistant;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App;

internal sealed partial class CompanionActionsCheck
{
    internal static async Task<bool> RunPipAsync(MainWindow window, AppServices services, string folder, Clock clock,
        CompanionActionsFixture.FixtureMinutesGenerator? generator)
    {
        Directory.CreateDirectory(folder);
        var run = new CompanionActionsCheck(window, services, folder, clock, generator);
        try { await run.CheckPipAsync(); }
        catch (Exception error) { run.Record(run.diagnosticPhase, false, error.ToString()); }
        await SaveAsync(Path.Combine(folder, "ui-actions-pip.json"), new { results = run.checks, externalModelRequests = 0, simulatedCaptureState = true });
        return run.checks.Count > 0 && run.checks.All(check => check.Pass);
    }

    private async Task CheckPipAsync()
    {
        Require(!services.IsReviewOnly && !services.SettingsService.HasApiKey && !services.SettingsService.HasTextApiKey
            && !services.Settings.AutoGenerateMinutes && !services.Settings.AutoProcessNewRecordings
            && File.Exists(Path.Combine(services.Paths.DataRoot, "fixture-media", "synthetic-silence.wav")),
            "An isolated profile with synthetic audio is required.");
        var now = DateTimeOffset.UtcNow;
        clock.Set(now);
        Record("float-enabled-on-existing-profile", Companion.ReadSettings().FloatingPipEnabled);
        var self = await services.Voice.CreatePersonAsync("李予安");
        var colleague = await services.Voice.CreatePersonAsync("张晓蕾");
        await services.FollowUps.SaveSettingsAsync(new() { SelfPersonId = self.Id });
        var start = now.AddMinutes(-3);
        var meeting = CompanionActionsFixture.AddMeeting(services, self, colleague, 1, start);
        await GenerateLocallyAsync([meeting]);
        var task = (await services.FollowUps.GetCenterAsync()).Tasks.First(item =>
            item.Direction == FollowUpDirection.Promised && item.Evidence.Any(source => source.MeetingId == meeting));
        await services.FollowUps.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, null);
        await services.FollowUps.SetTaskStateAsync(task.Id, FollowUpTaskState.Completed);

        const long offset = 5000;
        var capture = new CaptureStatus { IsRecording = true, StartedAt = start,
            Report = new(meeting, "合成录音", start, null, TimeSpan.Zero, false, null, null, null, "", 0, 0, 0, 0, 0, []) };
        var commands = new List<PipCommand>();
        var pip = new PipFloatWindow(services.Pip, command =>
        {
            commands.Add(command);
            if (command == PipCommand.Mark)
            {
                Require(services.Pip.Mark(capture, start.AddMilliseconds(offset)) == offset, "Mark was not created.");
                return Task.FromResult(new PipCommandResult("已记下 · 00:05", Marked: true));
            }
            return Task.FromResult(default(PipCommandResult));
        });
        try
        {
            diagnosticPhase = "native-float";
            using var motion = AppearanceResources.OverrideMotionForTesting(true);
            pip.Present(new(PipFloatState.Idle, "空闲", CanStart: true));
            await Dispatcher.Yield(DispatcherPriority.Render);
            Require(pip.IsVisible, "The floating Pip did not show.");
            Record("transparent-idle-window", pip.ActualWidth == 32 && pip.AllowsTransparency &&
                pip.Background is SolidColorBrush { Color.A: 0 } && pip.Frame.Background is SolidColorBrush { Color.A: 0 } &&
                pip.PipButton.Background is SolidColorBrush { Color.A: 0 });
            PipSnapshot(pip, "pip-idle.png");
            var blink = pip.BlinkInterval ?? TimeSpan.Zero;
            Require(blink.TotalMilliseconds is >= 8000 and <= 15000, "Idle blink needs a random 8–15 second delay.");
            pip.Avatar.Look(new System.Windows.Point(232, 118), true);
            await UntilAsync(() => pip.Avatar.Gaze.X == 1, "gaze animation finished");
            Record("gaze-tracks-in-range", true);
            pip.Avatar.Look(null, true);
            await Task.Delay(blink - TimeSpan.FromMilliseconds(500));
            await UntilAsync(() => pip.Avatar.BlinkScale.ScaleY < 0.9, "visible idle blink");
            PipSnapshot(pip, "pip-blink.png");
            pip.Conceal();
            Record("idle-blink-and-hide-cancellation", pip.BlinkInterval is null && !pip.Avatar.EyesClosed);
            pip.Present(new(PipFloatState.Idle, "空闲", CanStart: true));
            var recording = new PipDisplay(PipFloatState.Recording, "正在录音", RecordingSince: now.AddMinutes(-8), HasRecent: true);
            pip.Present(recording);
            await Dispatcher.Yield(DispatcherPriority.Render);
            // Recording reads differently from idle at a glance: red ring plus a running timer under the character.
            Record("recording-character", pip.Avatar.IsVisible && !pip.RecordingDot.IsVisible && pip.Width == 64
                && pip.RecordingRing.IsVisible && pip.Badge.IsVisible && pip.Badge.Text.StartsWith("08:", StringComparison.Ordinal));
            await PipFrameAsync(pip, "record-start-2.png", 55);
            await Task.Delay(330);
            Record("headset-seated-and-lit", pip.Avatar.HeadsetPosition.Y == 0 && pip.Avatar.HeadsetLight.Opacity == 0.28);
            PipSnapshot(pip, "pip-float.png");
            foreach (var (sample, opacity) in new[] { (0f, 0.28), (-0.125f, 0.62), (0.75f, 1.0) })
            {
                var timeline = new CaptureTimeline();
                timeline.Put(CaptureChannel.Computer, 0, [sample]);
                timeline.WriteUntil(1, (_, _) => { });
                pip.Present(recording with { Level = timeline.TakeLevel() });
                await PipFrameAsync(pip, $"a2-level-{opacity * 100:0}.png", 225);
                Record($"pcm-lamp-{opacity * 100:0}", pip.Avatar.HeadsetLight.Opacity == opacity && timeline.TakeLevel() == RecordingLevel.Low);
            }
            pip.PipButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => pip.MarkButton.IsVisible && pip.MarkButton.IsEnabled, "recording panel");
            Record("expanded-panel-surface", pip.Frame.Background is SolidColorBrush { Color.A: 255 });
            PipSnapshot(pip, "jot-1.png");
            pip.MarkButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => pip.Feedback.IsVisible && pip.Feedback.Text.Contains("已记下"), "mark feedback");
            await PipFrameAsync(pip, "jot-2.png", 135);
            await Task.Delay(250);
            Record("mark-feedback-and-restart-persistence", commands.SequenceEqual([PipCommand.Mark]) &&
                new PipLocalData(services.Paths.DataRoot).ReadMarks(meeting).SequenceEqual([offset]) &&
                services.Pip.Mark(capture with { IsRecording = false }, now) is null && pip.Avatar.Count.Opacity == 0);
            PipSnapshot(pip, "pip-panel.png");
            pip.PipButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await CheckSilentPipAsync(pip, recording);
            pip.Present(new(PipFloatState.Processing, "正在整理纪要", Progress: new("整理", 42, 62), HasRecent: true));
            Record("processing-character", pip.Avatar.IsVisible && pip.ProgressRing.IsVisible && pip.Badge.IsVisible && pip.Badge.Text == "42%");
            pip.Present(new(PipFloatState.Attention, "有事项需要处理", HasRecent: true));
            Record("attention-indicator", pip.Badge.Text == "待处理" && !pip.ProgressRing.IsVisible && !pip.Badge.IsVisible);
            await PipFrameAsync(pip, "pip-attention.png", 280);
            pip.Celebrate();
            await PipFrameAsync(pip, "pip-completed.png", 230);
            await PipFrameAsync(pip, "ready-1.png", 560);
            var ready = new PipDisplay(PipFloatState.Ready, "纪要已整理", Summary: "安装包验收已完成，待核对发布记录。",
                HasRecent: true, BubbleVersion: Guid.NewGuid());
            pip.Present(ready);
            Record("ready-without-automatic-bubble", pip.Avatar.IsVisible && !pip.Bubble.IsVisible);
            pip.PipButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => pip.RecentButton.IsVisible && pip.RecentButton.IsEnabled, "recent minutes panel");
            PipSnapshot(pip, "pip-ready.png");
            pip.RecentButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Record("ready-panel-opens-recent", commands.LastOrDefault() == PipCommand.Recent && !pip.RecentButton.IsVisible);
            var local = new PipLocalData(services.Paths.DataRoot);
            var day = DateOnly.FromDateTime(DateTime.Now);
            Record("quota-persists-and-resets-at-local-midnight",
                Enumerable.Range(0, 3).All(_ => local.TryShowBubble(Guid.NewGuid(), day)) &&
                !new PipLocalData(services.Paths.DataRoot).TryShowBubble(Guid.NewGuid(), day) &&
                local.TryShowBubble(Guid.NewGuid(), day.AddDays(1)));
            pip.Present(new(PipFloatState.Quiet, "勿扰"));
            await PipFrameAsync(pip, "pip-quiet.png", 290);
            await UntilAsync(() => !pip.IsVisible, "quiet fade hid the float");
            pip.Present(new(PipFloatState.Idle, "空闲", CanStart: true, Backlog: true));
            Record("backlog-brows", pip.Avatar.Concerned && !pip.RecordingRing.IsVisible);
            // A two-hour meeting fills the notebook and tips the headset; a minute of near silence turns Pip into "listening".
            pip.Present(new(PipFloatState.Recording, "正在录音", RecordingSince: DateTimeOffset.UtcNow.AddHours(-2.2), HasRecent: true));
            pip.SimulateSilenceForTesting();
            await Task.Delay(700);
            PipSnapshot(pip, "pip-long-listening.png");
            var longMeeting = pip.Avatar.Listening && pip.Avatar.NotebookLines.Opacity > 0.9 && Math.Abs(pip.Avatar.HeadsetTilt.Angle - 6) < 0.5;
            pip.Present(new(PipFloatState.Recording, "正在录音", RecordingSince: DateTimeOffset.UtcNow.AddHours(-2.2), HasRecent: true, Level: RecordingLevel.High));
            Record("long-meeting-and-listening", longMeeting && !pip.Avatar.Listening);
            pip.Present(new(PipFloatState.Idle, "空闲", CanStart: true));
            await Task.Delay(600);
            Record("long-meeting-clears-after-recording", pip.Avatar.NotebookLines.Opacity < 0.1 && Math.Abs(pip.Avatar.HeadsetTilt.Angle) < 0.5);
            pip.Present(new(PipFloatState.Idle, "空闲", CanStart: true));
            Record("quiet-and-transparent-restore", pip.IsVisible && pip.AllowsTransparency &&
                pip.Frame.Background is SolidColorBrush { Color.A: 0 });
            using (AppearanceResources.OverrideMotionForTesting(false))
            {
                Record("reduced-motion-stops-blink", pip.BlinkInterval is null);
                pip.Present(new(PipFloatState.Attention, "有事项需要处理", HasRecent: true));
                Record("reduced-motion-static-pose", pip.Avatar.Tilt.Angle == -7 &&
                    !pip.Avatar.Tilt.HasAnimatedProperties && pip.Avatar.Question.Opacity == 1);
                PipSnapshot(pip, "pip-reduced.png");
            }
            var left = PipFloatWindow.SnapPosition(new(-1920, -200, 1920, 1040), 95, 250, new(null, true, 1));
            var right = PipFloatWindow.SnapPosition(new(1920, 50, 1600, 960), 385, 320, new(null, false, 0.5));
            Record("snap-negative-origin-and-expanded-panel", left is { X: -1920, Y: 590 } && right is { X: 3135, Y: 498 });
        }
        finally { pip.Close(); }

        diagnosticPhase = "today-pip-activity";
        window.Activate();
        window.Navigate(AppPage.Today);
        await UntilAsync(async () =>
        {
            if (window.TodayWeb is not { IsShown: true } today) return false;
            today.FollowUpsChanged();
            return await today.EvalAsync("""
                !document.querySelector('#pipActivity').hidden &&
                document.querySelector('#pipActivityFacts').textContent === '这周答应的 1 件做完了 1 件'
                """) == "true";
        }, "Today shows the completion rate for this week's confirmed promises");
        Record("activity-card-with-local-counts", true);
        await CapturePageAsync("pip-today.png");

        diagnosticPhase = "minutes-marks";
        await window.OpenMeetingAsync(meeting);
        await UntilAsync(async () => window.MinutesWeb is { IsShown: true } web &&
            await web.EvalAsync("!!document.querySelector('[data-mark-offset], #minutes-marks:not([hidden]) .minutes-mark button')") == "true",
            "highlighted recording mark on the minutes reader");
        await CapturePageAsync("pip-marks.png");
        await window.MinutesWeb!.EvalAsync("document.querySelector('[data-mark-offset], #minutes-marks .minutes-mark button').click()");
        await UntilAsync(() => CurrentPage == AppPage.Transcript, "mark opens the original transcript");
        Record("highlighted-mark-links-to-transcript", true);
    }

    private async Task CheckSilentPipAsync(PipFloatWindow pip, PipDisplay recording)
    {
        pip.Present(recording with { Silent = true });
        await Dispatcher.Yield(DispatcherPriority.Render);
        Record("silent-recording-status-only", pip.IsVisible && !pip.Avatar.IsVisible && pip.RecordingDot.IsVisible &&
            pip.Badge.IsVisible && pip.Badge.Text.Contains(':') && !pip.Bubble.IsVisible && pip.BlinkInterval is null);
        PipSnapshot(pip, "pip-silent-recording.png");
        pip.Present(recording);
        Record("silent-exit-restores-avatar", pip.IsVisible && pip.Avatar.IsVisible);
    }

    private async Task PipFrameAsync(PipFloatWindow pip, string name, int delay)
    {
        await Task.Delay(delay);
        await Dispatcher.Yield(DispatcherPriority.Render);
        PipSnapshot(pip, name);
    }

    private void PipSnapshot(PipFloatWindow pip, string name)
    {
        var surface = pip.SnapshotVisual;
        var width = (int)Math.Ceiling(surface.ActualWidth);
        var height = (int)Math.Ceiling(surface.ActualHeight);
        Require(width > 0 && height > 0, "Pip did not render.");
        var pixels = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        pixels.Render(surface);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(pixels));
        using var stream = File.Create(Path.Combine(folder, name));
        encoder.Save(stream);
    }
}
