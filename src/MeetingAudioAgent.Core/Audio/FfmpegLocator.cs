using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Core.Audio;

public static class FfmpegLocator
{
    public static string Resolve(AppPaths paths, AppSettings settings, string applicationDirectory)
    {
        if (!string.IsNullOrWhiteSpace(settings.FfmpegPath))
        {
            var configuredPath = settings.FfmpegPath.Trim();
            if (!File.Exists(configuredPath))
                throw new FileNotFoundException("自定义 FFmpeg 路径无效。请修正此路径，或清除自定义路径以使用内置音频组件。", configuredPath);
            return Path.GetFullPath(configuredPath);
        }

        foreach (var candidate in new[]
        {
            Path.Combine(applicationDirectory, "components", "ffmpeg", "ffmpeg.exe"),
            Path.Combine(applicationDirectory, "tools", "ffmpeg.exe"),
            Path.Combine(paths.ToolsDirectory, "ffmpeg.exe")
        })
        {
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }

        throw new FileNotFoundException("内置音频组件 FFmpeg 缺失。请重新完整解压便携包或重新安装 Unmute。", Path.Combine(applicationDirectory, "components", "ffmpeg", "ffmpeg.exe"));
    }
}
