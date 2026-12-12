using System.Text.Json;
using System.Windows.Threading;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private void RefreshRecordingSettings()
    {
        if (_settingsSurface is not { IsReady: true } || !SettingsWebHost.IsVisible) return;
        var capture = Recorder;
        var microphones = capture?.Microphones.ToList() ?? [];
        if (capture is not null && !microphones.Any(m => m.Id == capture.Options.MicrophoneDeviceId))
            microphones.Add(new(capture.Options.MicrophoneDeviceId, "已选麦克风暂不可用"));
        _settingsSurface.Push("capture-settings", new { available = capture is not null && !_services.IsReviewOnly,
            options = capture?.Options, microphones, saving = capture?.Current.IsSaving == true,
            recording = capture?.Current.IsRecording == true, muted = capture?.Current.ManualMicrophoneMute == true });
    }

    private async Task<object?> EditRecordingSettingsAsync(string method, JsonElement args)
    {
        if (_services.IsReviewOnly || Recorder is not { } capture) throw new InvalidOperationException("当前录音不可用。");
        if (capture.Current.IsSaving) throw new InvalidOperationException("正在保存录音，请稍后再试。");
        if (method == "capture-edit")
        {
            var name = args.GetProperty("name").GetString();
            var value = args.GetProperty("value");
            if (name == "muted") await capture.SetManualMicrophoneMutedAsync(value.GetBoolean());
            else await capture.UpdateOptionsAsync(options => name switch
            {
                "autoRecordMeetings" => options with { AutoRecordMeetings = value.GetBoolean() },
                "microphoneDeviceId" => options with { MicrophoneDeviceId = value.GetString() ?? "" },
                "rememberMicrophoneDevice" => options with { RememberMicrophoneDevice = value.GetBoolean() },
                "followMeetingMicrophoneMute" => options with { FollowMeetingMicrophoneMute = value.GetBoolean() },
                "meetingPageSpeakerLabelsEnabled" => options with { MeetingPageSpeakerLabelsEnabled = value.GetBoolean(),
                    WriteMeetingPageVoices = value.GetBoolean() && options.WriteMeetingPageVoices },
                "learnVoiceFromMeetingPage" => options with { LearnVoiceFromMeetingPage = value.GetBoolean(),
                    WriteMeetingPageVoices = value.GetBoolean() && options.WriteMeetingPageVoices },
                "writeMeetingPageVoices" => options with { WriteMeetingPageVoices = value.GetBoolean()
                    && options.LearnVoiceFromMeetingPage && options.MeetingPageSpeakerLabelsEnabled },
                _ => throw new ArgumentException("未知录音设置。")
            });
        }
        else if (args.GetString() == "archive")
        {
            if (capture.Current.IsRecording || capture.Current.IsStarting) throw new InvalidOperationException("录音结束后可更改归档目录。");
            await Dispatcher.Yield(DispatcherPriority.Background);
            var picker = new Microsoft.Win32.OpenFolderDialog { Title = "选择录音归档文件夹", InitialDirectory = capture.Options.ArchiveRoot };
            if (picker.ShowDialog(this) == true) await capture.UpdateOptionsAsync(options => options with { ArchiveRoot = picker.FolderName });
        }
        else if (args.GetString() == "open-archive")
        {
            if (!Directory.Exists(capture.Options.ArchiveRoot)) throw new IOException("归档文件夹暂不存在。");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(capture.Options.ArchiveRoot) { UseShellExecute = true });
        }
        else if (args.GetString() == "status") Navigate(AppPage.Capture);
        RefreshRecordingSettings();
        return null;
    }
}
