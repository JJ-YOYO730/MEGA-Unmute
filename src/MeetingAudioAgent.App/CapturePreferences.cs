using System.Text.Json;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.App;

internal sealed class CapturePreferences(AppPaths paths, AppSettings settings)
{
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    private readonly string _path = Path.Combine(paths.DataRoot, "capture-settings.json");

    public RecordingCaptureOptions Load()
    {
        if (File.Exists(_path))
            return JsonSerializer.Deserialize<RecordingCaptureOptions>(File.ReadAllText(_path))
                ?? throw new InvalidDataException("本机录音设置为空。");

        var root = settings.InputDirectories.FirstOrDefault(Directory.Exists)
            ?? MeetingAudioAgent.Core.Export.UnifiedArchiveLayout.DefaultRootPath;
        return new RecordingCaptureOptions { ArchiveRoot = root, AutoRecordMeetings = false };
    }

    public void Save(RecordingCaptureOptions options)
    {
        var root = Path.GetFullPath(options.ArchiveRoot);
        if (MeetingAudioAgent.Core.Intake.PathPolicy.IsWithin(root, paths.DataRoot))
            throw new InvalidOperationException("请选择软件数据目录以外的归档文件夹。");
        AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(options, IndentedJson));
    }
}
