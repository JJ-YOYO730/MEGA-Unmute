using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Tests;

public sealed class FfmpegLocatorTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "ffmpeg-locator-tests-" + Guid.NewGuid());
    private string ApplicationDirectory => Path.Combine(root, "application");
    private AppPaths Paths => AppPaths.CreateDefault(Path.Combine(root, "data"));

    [Fact]
    public void Bundled_component_is_found_without_system_installation_or_configuration()
    {
        var bundledPath = CreateExecutable("application", "components", "ffmpeg", "ffmpeg.exe");
        CreateExecutable("application", "tools", "ffmpeg.exe");
        CreateExecutable("data", "tools", "ffmpeg.exe");

        Assert.Equal(bundledPath, FfmpegLocator.Resolve(Paths, new(), ApplicationDirectory));
    }

    [Fact]
    public void Explicit_custom_path_takes_precedence_over_bundled_component()
    {
        var customPath = CreateExecutable("custom", "ffmpeg.exe");
        CreateExecutable("application", "components", "ffmpeg", "ffmpeg.exe");

        Assert.Equal(customPath, FfmpegLocator.Resolve(Paths, new() { FfmpegPath = customPath }, ApplicationDirectory));
    }

    [Fact]
    public void Invalid_explicit_path_reports_error_even_when_bundled_component_exists()
    {
        CreateExecutable("application", "components", "ffmpeg", "ffmpeg.exe");
        var customPath = Path.Combine(root, "missing-custom", "ffmpeg.exe");

        var error = Assert.Throws<FileNotFoundException>(() => FfmpegLocator.Resolve(Paths, new() { FfmpegPath = customPath }, ApplicationDirectory));

        Assert.Equal(customPath, error.FileName);
        Assert.Contains("自定义 FFmpeg 路径无效", error.Message);
    }

    [Theory]
    [InlineData("application")]
    [InlineData("data")]
    public void Legacy_local_component_remains_available_for_existing_and_development_installs(string location)
    {
        var legacyPath = CreateExecutable(location, "tools", "ffmpeg.exe");

        Assert.Equal(legacyPath, FfmpegLocator.Resolve(Paths, new(), ApplicationDirectory));
    }

    [Fact]
    public void Missing_component_reports_how_to_restore_complete_application()
    {
        var error = Assert.Throws<FileNotFoundException>(() => FfmpegLocator.Resolve(Paths, new(), ApplicationDirectory));

        Assert.Equal(Path.Combine(ApplicationDirectory, "components", "ffmpeg", "ffmpeg.exe"), error.FileName);
        Assert.Contains("内置音频组件 FFmpeg 缺失", error.Message);
        Assert.Contains("重新完整解压", error.Message);
        Assert.Contains("重新安装", error.Message);
    }

    private string CreateExecutable(params string[] relativeParts)
    {
        var path = Path.Combine([root, .. relativeParts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "test placeholder; this file is never executed");
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
