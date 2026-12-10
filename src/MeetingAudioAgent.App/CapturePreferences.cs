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
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MeetingRecordings");
        return new RecordingCaptureOptions { ArchiveRoot = root, AutoRecordMeetings = false };
    }

    public void Save(RecordingCaptureOptions options)
    {
        var root = Path.GetFullPath(options.ArchiveRoot);
        if (MeetingAudioAgent.Core.Intake.PathPolicy.IsWithin(root, paths.DataRoot)
            || MeetingAudioAgent.Core.Intake.PathPolicy.IsWithin(root, settings.OutputDirectory))
            throw new InvalidOperationException("请选择单独的录音总目录。");
        AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(options, IndentedJson));
    }
}
