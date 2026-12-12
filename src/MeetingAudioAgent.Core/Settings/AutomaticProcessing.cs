namespace MeetingAudioAgent.Core.Settings;

/// <summary>What is configured to run for new work, independent of meeting capture.</summary>
public sealed record AutomaticProcessing(string Label, string Details, bool? Enabled, bool NeedsSetup)
{
    public static AutomaticProcessing Describe(AppSettings settings, bool speechReady, bool textReady,
        bool paused, bool readOnly = false)
    {
        if (readOnly) return new("离线预览", "此窗口不运行处理任务。", false, false);
        var speech = settings.AutoProcessNewRecordings;
        var text = settings.AutoGenerateMinutes;
        bool? enabled = speech == text ? speech : null;
        var missing = new List<string>();
        if (speech && !speechReady) missing.Add("语音转写");
        if (text && !textReady) missing.Add("文字整理");
        var label = (speech && speechReady, text && textReady) switch
        {
            (true, _) when paused => "转写已暂停",
            (true, true) => "全自动运行",
            (true, false) => "仅自动转写",
            (false, true) => "仅自动整理纪要",
            _ => missing.Count > 0 ? "等待配置" : "自动运行已关闭"
        };
        var description = missing.Count > 0 ? $"请在设置中核对{string.Join("和", missing)}的地址、模型和密钥。"
            : enabled == true ? "新录音完成后会自动转写并整理纪要。"
            : enabled == false ? "可手动转写或整理纪要。"
            : speech ? "新录音完成后会自动转写。纪要需手动整理。" : "新转写完成后会自动整理纪要。转写需手动开始。";
        if (paused) description += "转写队列已暂停，已发出的请求仍会保存结果，纪要队列独立运行。";
        if (enabled is null) description += "点此可同时开启两项，也可在设置中分别调整。";
        return new(label, description + "关闭自动运行不取消已排队任务。会议自动录音另行设置。", enabled, missing.Count > 0);
    }
}
