using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.Views;
using Panel = System.Windows.Controls.Panel;
using RadioButton = System.Windows.Controls.RadioButton;
using Button = System.Windows.Controls.Button;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Storage;
using NAudio.Wave;

namespace MeetingAudioAgent.App;

// Real controller/writer and WebView bridge; synthetic endpoints never open audio hardware.
internal static class CaptureUiActionsCheck
{
    internal static CapturePlatform SyntheticPlatform(string root, bool signal = false) => new(TimeProvider.System, new Endpoints(signal), _ => new([], true),
        _ => MeetingMuteState.Unknown, () => new Reservation(), () => false, () => false, Path.Combine(root, "legacy.json"));
    internal static async Task<bool> RunAsync(MainWindow window, AppServices services, string folder)
    {
        Directory.CreateDirectory(folder);
        var checks = new Dictionary<string, bool>();
        var root = Path.Combine(services.Paths.DataRoot, "capture-ui-fixture");
        Directory.CreateDirectory(root);
        var settingsPath = Path.Combine(root, "options.json");
        var options = new RecordingCaptureOptions { ArchiveRoot = root, AutoRecordMeetings = false };
        var saved = new List<CapturedRecording>();
        var platform = SyntheticPlatform(root, signal: true);
        var menu = window.TrayMenuForCheck;
        await using var capture = new RecordingCaptureController(() => options,
            value => { options = value; File.WriteAllText(settingsPath, JsonSerializer.Serialize(value)); },
            (recording, _) => { saved.Add(recording); return Task.CompletedTask; }, root, false, platform);
        try
        {
            using var motion = AppearanceResources.OverrideMotionForTesting(true);
            window.CaptureForCheck = capture;
            await window.InitializeCaptureAsync();
            await UiTourRunner.ResizeForTourAsync(window, 96, 1320, 880);
            window.Navigate(AppPage.Today);
            await Wait(() => window.TopRecord.IsEnabled);
            await Wait(() => window.TodayWeb is { IsShown: true });
            const string ready = "typeof state !== 'undefined' && !!state?.day && state.follow.items.length > 0";
            for (var tries = 0; tries < 100 && await window.TodayWeb!.EvalAsync(ready) != "true"; tries++) await Task.Delay(100);
            checks["today-fixture-ready"] = await window.TodayWeb!.EvalAsync(ready) == "true";
            var nav = ((Panel)window.NavToday.Parent).Children.OfType<RadioButton>().Select(b => b.Name).ToArray();
            checks["sidebar-four-items"] = nav.SequenceEqual(new[] { "NavToday", "NavRecordings", "NavAssistant", "NavPersons" });
            checks["settings-footer"] = window.NavSettings.IsVisible;
            var buttons = ((Panel)window.TopRecord.Parent).Children;
            checks["record-before-import"] = buttons.IndexOf(window.TopRecord) + 1 == buttons.IndexOf(window.ImportFolder);
            checks["idle-primary"] = window.CaptureAction.Text == "开始录音" && !window.CaptureRecordingDot.HasAnimatedProperties && HasIdleBrush();
            await Task.Delay(900);
            await Snapshot("topbar-idle.png");
            await Snapshot("nav.png");
            if (menu is not null)
            {
                checks["four-tray-actions"] = menu.Items.Cast<System.Windows.Forms.ToolStripItem>().Select(item => item.Text)
                    .SequenceEqual(["开始录音", "打开 Unmute", "暂停 Pip（1 小时）", "退出"]) && menu.Items[0].Enabled;
                menu.Items[0].PerformClick();
            }
            else window.TopRecord.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Wait(() => capture.Current.IsRecording && window.TopRecord.IsEnabled);
            checks["start-real-controller"] = window.CaptureAction.Text == "停止" && window.CaptureRecordingDot.IsVisible && window.CaptureRecordingDot.HasAnimatedProperties == (bool)window.FindResource("Motion.Enabled") && Equals(window.TopRecord.Background, window.FindResource("Brush.Danger.Background"));
            await Wait(() => window.CaptureElapsed.Text != "00:00:00");
            window.TodayWeb!.RequestRefresh(immediate: true);
            const string onAir = "!!document.querySelector('.tl-item.recording .wave i') && !!document.querySelector('#recElapsed')?.textContent";
            for (var tries = 0; tries < 100 && await window.TodayWeb.EvalAsync(onAir) != "true"; tries++) await Task.Delay(100);
            checks["elapsed-ticks"] = window.CaptureElapsed.IsVisible && await window.TodayWeb.EvalAsync(onAir) == "true";
            checks["today-recording-dot-color"] = await window.TodayWeb.EvalAsync("getComputedStyle($('.recording .route-node'),'::after').backgroundColor === 'rgb(229, 72, 77)'") == "true";
            await Wait(() => window.CaptureWave.IsLive && window.CaptureWave.HasSignal);
            checks["topbar-wave-matches-recording-dot"] = window.CaptureWave.FadeHistory &&
                Equals(window.CaptureWave.Fill, window.CaptureRecordingDot.Fill);
            await Snapshot("topbar-recording.png");
            window.WindowState = WindowState.Minimized;
            var minimized = !window.CaptureWave.IsLive;
            window.WindowState = WindowState.Normal;
            window.Hide();
            var hidden = !window.CaptureWave.IsLive;
            window.Show();
            checks["topbar-wave-follows-window"] = minimized && hidden && window.CaptureWave.IsLive;
            if (menu is not null)
                await CheckPipWaveAsync(window, services, folder, checks, menu);
            window.Navigate(AppPage.Settings);
            await Wait(() => window.SettingsSurface is { IsReady: true });
            var web = window.SettingsSurface!;
            await web.EvalAsync("document.querySelector('[data-group=recording]').click()");
            await WaitWeb("!document.querySelector('[data-capture=microphoneDeviceId]').disabled");
            checks["single-archive-setting"] = await web.EvalAsync("!!document.querySelector('#OutputDirectory') && !document.querySelector('[data-capture-action=archive]')") == "true";
            await Edit("muted", true);
            checks["mute-reaches-controller"] = capture.Current.ManualMicrophoneMute;
            if (menu is not null)
            {
                checks["tray-stop-labelled"] = menu.Items[0].Text == "停止录音" && menu.Items[0].Enabled;
                menu.Items[0].PerformClick();
            }
            else window.TopRecord.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Wait(() => !capture.Current.IsRecording && !capture.Current.IsSaving && window.TopRecord.IsEnabled);
            checks["stop-restores-primary"] = window.CaptureAction.Text == "开始录音" && !window.CaptureElapsed.IsVisible && !window.CaptureRecordingDot.HasAnimatedProperties && !window.CaptureWave.IsLive && HasIdleBrush();
            await Wait(() => !capture.Current.IsRegistering);
            checks["stop-saves-local-audio"] = saved.Count == 1 && File.Exists(saved[0].FilePath) && saved[0].FilePath.StartsWith(root, StringComparison.OrdinalIgnoreCase);
            await Edit("microphoneDeviceId", "fixture-mic");
            await Edit("rememberMicrophoneDevice", false);
            await Edit("followMeetingMicrophoneMute", false);
            await Edit("autoRecordMeetings", true);
            var persisted = JsonSerializer.Deserialize<RecordingCaptureOptions>(File.ReadAllText(settingsPath))!;
            checks["device-options-persist"] = persisted.MicrophoneDeviceId == "" && capture.Options.MicrophoneDeviceId == "fixture-mic" && !persisted.RememberMicrophoneDevice && !persisted.FollowMeetingMicrophoneMute && persisted.AutoRecordMeetings;
            await Edit("rememberMicrophoneDevice", true);
            checks["remember-device-persists-id"] = JsonSerializer.Deserialize<RecordingCaptureOptions>(File.ReadAllText(settingsPath))!.MicrophoneDeviceId == "fixture-mic";
            checks["one-speaker-label-switch"] = await web.EvalAsync(
                "document.querySelectorAll('[data-capture$=SpeakerLabelsEnabled]').length === 1") == "true";
            checks["meeting-page-attribution-and-learning-off-by-default"] =
                await web.EvalAsync("document.querySelector('[data-capture=meetingPageSpeakerLabelsEnabled]').checked || document.querySelector('[data-capture=learnVoiceFromMeetingPage]').checked") == "false";
            await Edit("meetingPageSpeakerLabelsEnabled", true);
            checks["attribution-independent-of-learning"] = capture.Options.MeetingPageSpeakerLabelsEnabled
                && !capture.Options.LearnVoiceFromMeetingPage;
            await Edit("learnVoiceFromMeetingPage", true);
            var enabledPageOptions = JsonSerializer.Deserialize<RecordingCaptureOptions>(File.ReadAllText(settingsPath))!;
            checks["meeting-page-attribution-and-learning-persist"] = enabledPageOptions.MeetingPageSpeakerLabelsEnabled
                && enabledPageOptions.LearnVoiceFromMeetingPage
                && capture.Options.MeetingPageSpeakerLabelsEnabled && capture.Options.LearnVoiceFromMeetingPage;
            checks["learning-starts-in-simulation"] = !enabledPageOptions.WriteMeetingPageVoices;
            await Edit("writeMeetingPageVoices", true);
            checks["writing-requires-explicit-opt-in"] = capture.Options.WriteMeetingPageVoices;
            await Edit("learnVoiceFromMeetingPage", false);
            checks["disable-resets-writing"] = !capture.Options.WriteMeetingPageVoices;
            checks["learning-off-keeps-attribution"] = capture.Options.MeetingPageSpeakerLabelsEnabled
                && !capture.Options.LearnVoiceFromMeetingPage;
            await Edit("meetingPageSpeakerLabelsEnabled", false);
            var disabledPageOptions = JsonSerializer.Deserialize<RecordingCaptureOptions>(File.ReadAllText(settingsPath))!;
            checks["meeting-page-attribution-and-learning-can-be-disabled"] = !disabledPageOptions.MeetingPageSpeakerLabelsEnabled
                && !disabledPageOptions.LearnVoiceFromMeetingPage;
            checks["recording-settings-not-draft"] = !window.Settings.HasUnsavedChanges;
            checks["recording-setting-switches"] = await web.EvalAsync("$$('input[type=checkbox]').every(input => input.getAttribute('role') === 'switch')") == "true";
            await Edit("autoRecordMeetings", false);
            await Snapshot("settings-recording.png");
            window.Navigate(AppPage.Today); window.Navigate(AppPage.Settings);
            await WaitWeb("document.querySelector('[data-capture=microphoneDeviceId]').value === 'fixture-mic'");
            checks["settings-reopen-persisted"] = true;
            await CheckMeetingPageLabelsAsync(window, services, folder, checks, Wait);
            bool HasIdleBrush() => Equals(window.TopRecord.Background, window.FindResource(
                window.TopRecord.IsMouseOver || window.TopRecord.IsPressed ? "Brush.Button.Primary.Hover" : "Brush.Button.Primary"));
            async Task Snapshot(string name)
            {
                window.WindowState = WindowState.Normal; window.Show(); if (window.ShowActivated) window.Activate();
                await UiTourRunner.ResizeForTourAsync(window, 96, 1366, 768); await Task.Delay(250);
                await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, name));
            }
            async Task WaitWeb(string script) { var watch = Stopwatch.StartNew(); while (await web.EvalAsync(script) != "true") { if (watch.Elapsed.TotalSeconds > 15) throw new TimeoutException(script); await Task.Delay(100); } }
            async Task Edit(string name, object value)
            {
                await WaitWeb($"!document.querySelector('[data-capture={name}]').disabled");
                await web.EvalAsync($"(() => {{ const e=document.querySelector('[data-capture={name}]'); e[e.type==='checkbox'?'checked':'value']={JsonSerializer.Serialize(value)}; e.dispatchEvent(new Event('input',{{bubbles:true}})); }})()");
                await Task.Delay(150);
                await WaitWeb($"!document.querySelector('[data-capture={name}]').disabled");
            }
        }
        catch (Exception error) { checks[error.ToString()] = false; }
        finally { if (capture.Current.IsRecording) await capture.StopAsync(); }
        var pipChecks = menu is null ? 0 : 3;
        var passed = checks.Count == 35 + (menu is null ? 0 : 2) + pipChecks && checks.Values.All(v => v);
        await File.WriteAllTextAsync(Path.Combine(folder, "ui-actions-capture.json"), JsonSerializer.Serialize(new { passed, checks }, new JsonSerializerOptions { WriteIndented = true }));
        return passed;
    }

    private static async Task CheckMeetingPageLabelsAsync(MainWindow window, AppServices services, string folder,
        Dictionary<string, bool> checks, Func<Func<bool>, Task> wait)
    {
        var archive = Directory.CreateDirectory(Path.Combine(folder, "page-attribution-fixture")).FullName;
        var fixtureId = Guid.NewGuid();
        var path = Path.Combine(archive, $"测试会议-{fixtureId:N}.mp3");
        const int duration = 4800, rate = 16000;
        var stereo = new byte[duration * 16 * 4];
        for (var frame = 400 * 16; frame < 3400 * 16; frame++)
            BinaryPrimitives.WriteInt16LittleEndian(stereo.AsSpan(frame * 4 + 2), (short)(frame % 2 == 0 ? 2300 : -2300));
        fixtureId.TryWriteBytes(stereo.AsSpan(stereo.Length - 16));
        WavePcm.Write(path, new(rate, 2, 16, stereo));
        const string pageName = "测试参会者";
        var samples = Enumerable.Range(0, 13).Select(step => new DingTalkSpeakerSample(step * 400, true,
            step is >= 4 and <= 8 ? pageName : null)
        {
            Provider = MeetingPageProvider.Feishu,
            ReliableName = step is >= 4 and <= 8,
            LaneHint = AudioChannel.Computer
        }).ToArray();
        var minimum = services.Settings.RecordingMinimumSeconds;
        var speechMinimum = services.Settings.RecordingSpeechMinimumSeconds;
        services.Settings.RecordingMinimumSeconds = services.Settings.RecordingSpeechMinimumSeconds = 0;
        try
        {
            var start = DateTimeOffset.UtcNow.AddMilliseconds(-duration);
            var id = await services.Engine.RegisterCapturedRecordingAsync(new CapturedAudio(fixtureId, path, archive,
                "飞书页面标注测试", start, start.AddMilliseconds(duration), TimeSpan.FromMilliseconds(duration), Interrupted: true)
            {
                DingTalkSpeakerSamples = samples
            });
            var store = new SqliteRepository(services.Paths);
            var chunk = (await new AudioService(services.Paths, services.Settings).PrepareAsync(store.GetRecording(id))).Single()
                with { State = ChunkState.Completed };
            store.SaveChunk(chunk);
            var manualPerson = await services.Voice.CreatePersonAsync("手动核对测试");
            var pageLine = new Utterance(Guid.NewGuid(), id, chunk.Id, 0, "页面标注发言", null, "test-remote", 550, 3200, 550, 3200);
            var manualLine = new Utterance(Guid.NewGuid(), id, chunk.Id, 1, "人工归属发言", null, "test-other", 3550, 4350, 3550, 4350,
                ManualPersonId: manualPerson.Id, IdentitySource: IdentitySource.Manual);
            store.SaveUtterances([pageLine, manualLine]);
            services.Engine.SetMeetingPageSpeakerLabelsEnabled(true);
            await window.OpenTranscriptAsync(id);
            var detail = window.Detail;
            if (detail.ReviewForChecks is { } reader)
            {
                await wait(() => detail.PresentedRevisionForChecks > 0);
                await reader.EvalAsync($"advanced(lines.findIndex(l => l.uid === '{pageLine.Id:D}'))");
                await wait(() => !detail.TranscriptWeb.IsVisible && detail.Sentences.IsVisible);
            }
            detail.SelectUtterance(pageLine.Id);
            checks["meeting-page-speaker-shows-name-and-source"] = detail.RevokePageSpeakerLabelsButton.IsVisible
                && detail.Sentences.SelectedItem is UtteranceRow { PersonName: pageName, Identity: "飞书会议", HasVoiceCandidate: false };
            var original = await services.Engine.GetReviewTranscriptAsync(id);
            detail.EditedText = "未保存的转写修订";
            detail.RevokePageSpeakerLabelsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await wait(() => detail.RevokePageSpeakerLabelsButton.IsEnabled &&
                detail.RevokePageSpeakerLabelsButton.Visibility == Visibility.Collapsed);
            var current = await services.Engine.GetReviewTranscriptAsync(id);
            var refreshed = current.Utterances;
            var rows = detail.Sentences.Items.OfType<UtteranceRow>().ToArray();
            await File.WriteAllTextAsync(Path.Combine(folder, "page-undo-evidence.json"), JsonSerializer.Serialize(new
            {
                hasLine = rows.Any(row => row.Model.Id == pageLine.Id),
                hasPageName = rows.Any(row => row.Model.Id == pageLine.Id && row.PersonName == pageName),
                refreshedHasLine = refreshed.Any(row => row.Id == pageLine.Id),
                refreshedHasLabel = refreshed.Any(row => row.Id == pageLine.Id && row.MeetingPageSpeakerName is not null),
                onScreen = detail.Sentences.IsVisible, rowCount = rows.Length, snapshotCount = refreshed.Count,
                detailVisible = detail.IsVisible, readerVisible = detail.TranscriptWeb.IsVisible,
                selectedPage = window.Pages.SelectedIndex, isTranscript = window.Pages.SelectedIndex == (int)AppPage.Transcript
            }));
            checks["page-undo-preserves-draft"] = detail.EditedText == "未保存的转写修订";
            checks["page-undo-preserves-manual-identity"] = detail.Sentences.Items.OfType<UtteranceRow>()
                .Any(row => row.Model.Id == manualLine.Id && row.Model.ManualPersonId == manualPerson.Id);
            checks["page-undo-removes-visible-label"] = detail.Sentences.Items.OfType<UtteranceRow>()
                .Any(row => row.Model.Id == pageLine.Id && row.Model.MeetingPageSpeakerName is null);
            checks["page-undo-persists"] = !(await services.Engine.GetTranscriptAsync(id)).HasMeetingPageAttribution;
            foreach (var backgroundFirst in new[] { true, false })
            {
                await detail.CheckReversedReadsAsync(original, current, backgroundFirst);
                checks[backgroundFirst ? "ignore-late-background" : "ignore-late-explicit"] =
                    original.HasMeetingPageAttribution && !current.HasMeetingPageAttribution
                    && detail.Sentences.Items.OfType<UtteranceRow>().Any(row =>
                        row.Model.Id == pageLine.Id && row.Model.MeetingPageSpeakerName is null && row.PersonName != pageName)
                    && detail.Sentences.Items.OfType<UtteranceRow>().Any(row =>
                        row.Model.Id == manualLine.Id && row.Model.ManualPersonId == manualPerson.Id)
                    && detail.EditedText == "未保存的转写修订";
            }
        }
        finally
        {
            services.Settings.RecordingMinimumSeconds = minimum;
            services.Settings.RecordingSpeechMinimumSeconds = speechMinimum;
            services.Engine.SetMeetingPageSpeakerLabelsEnabled(false);
        }
    }

    private static async Task CheckPipWaveAsync(MainWindow window, AppServices services, string folder,
        Dictionary<string, bool> checks, System.Windows.Forms.ContextMenuStrip menu)
    {
        services.Companion.SaveSettings(services.Companion.ReadSettings() with { FloatingPipEnabled = true });
        await window.RefreshPipPreferencesAsync();
        var pip = System.Windows.Application.Current.Windows.OfType<PipFloatWindow>().Single();
        pip.PipButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Wait(() => pip.PanelWave.IsLive && pip.PanelWave.HasSignal);
        checks["pip-wave-from-pcm"] = pip.IsVisible && pip.AllowsTransparency && window.CaptureWave.HasSignal;
        await Task.Delay(1900);
        var visual = pip.SnapshotVisual;
        var pixels = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth), (int)Math.Ceiling(visual.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        pixels.Render(visual);
        var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(pixels) } };
        using (var file = File.Create(Path.Combine(folder, "pip-panel-wave.png"))) encoder.Save(file);
        using (AppearanceResources.OverrideMotionForTesting(false))
            checks["reduced-motion-static-waves"] = pip.PanelWave.IsVisible && window.CaptureWave.IsVisible &&
                !pip.PanelWave.IsLive && !window.CaptureWave.IsLive && !pip.PanelWave.HasSignal && !window.CaptureWave.HasSignal;
        menu.Items[2].PerformClick();
        checks["tray-pause-hides-pip"] = !pip.IsVisible && !pip.PanelWave.IsLive && window.CaptureWave.IsLive;
    }
    private static async Task Wait(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition()) { if (watch.Elapsed.TotalSeconds > 20) throw new TimeoutException("capture UI state"); await Task.Delay(100); }
    }
    private sealed class Reservation : IDisposable { public void Dispose() { } }
    private sealed class Endpoints(bool signal) : ICaptureEndpoints
    {
        public IReadOnlyList<CaptureMicrophone> Microphones() => [new("", "系统默认 · 测试麦克风"), new("fixture-mic", "测试麦克风")];
        public string DefaultId(CaptureChannel channel) => channel.ToString();
        public ICaptureEndpoint Start(CaptureChannel channel, string? id) => new Endpoint(id ?? DefaultId(channel), channel, signal);
    }
    private sealed class Endpoint(string id, CaptureChannel channel, bool signal) : ICaptureEndpoint
    {
        private static readonly byte[][] Signal = new[] { 0, 600, 3400, 1200, 9600, 16900, 6100, 4400, 2000, 0, 0, 7000, 12100, 2000 }
            .Select(CreatePacket).ToArray();
        private long _next = (long)((Int128)Stopwatch.GetTimestamp() * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
        private int _packet;
        public string Id => id;
        public string Name => "合成静音端点";
        public WaveFormat Format { get; } = new(44100, 16, channel == CaptureChannel.Microphone ? 1 : 2);
        public bool IsMuted => false;
        public void Drain(Action<EndpointPacket> accept)
        {
            var now = (long)((Int128)Stopwatch.GetTimestamp() * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
            while (_next + TimeSpan.TicksPerMillisecond * 10 <= now)
            {
                var playing = signal && channel == CaptureChannel.Computer;
                var data = playing ? Signal[_packet / 8 % Signal.Length] : new byte[441 * Format.BlockAlign];
                accept(new(data, 441, _next, !playing, false, false));
                _packet++;
                _next += TimeSpan.TicksPerMillisecond * 10;
            }
        }
        private static byte[] CreatePacket(int peak)
        {
            var data = new byte[441 * 4];
            for (var frame = 0; frame < 441; frame++)
            {
                var value = (short)(peak * Math.Sin(frame * Math.PI / 50));
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(frame * 4), value);
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(frame * 4 + 2), value);
            }
            return data;
        }
        public void Stop() { }
        public void Dispose() { }
    }
}
