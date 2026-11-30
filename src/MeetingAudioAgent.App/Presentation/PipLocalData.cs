using System.IO;
using System.Text.Json;
using MeetingAudioAgent.App.Capture;

namespace MeetingAudioAgent.App.Presentation;

internal sealed record PipDock(string? Display = null, bool Left = false, double HeightFraction = 0.64);

internal sealed class PipLocalData(string profile)
{
    private string DockPath => Path.Combine(profile, "pip-position.json");
    private string MarkPath(Guid meeting) => Path.Combine(profile, "pip-marks", meeting.ToString("N") + ".json");

    internal PipDock ReadDock()
    {
        try { return Read<PipDock>(DockPath) ?? new(); }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    internal void SaveDock(PipDock dock) => Write(DockPath, dock);

    internal bool TryShowBubble(Guid version, DateOnly day)
    {
        var path = Path.Combine(profile, "pip-bubbles.json");
        try
        {
            var days = Read<Dictionary<DateOnly, Guid[]>>(path) ?? [];
            var versions = days.GetValueOrDefault(day) ?? [];
            if (versions.Length >= 3 || versions.Contains(version)) return false;
            days[day] = [.. versions, version];
            Write(path, days);
            return true;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return false; }
    }

    internal long? Mark(CaptureStatus recording, DateTimeOffset now)
    {
        if (!recording.IsRecording || recording.Report is not { Id: var id, EndedAt: null, StartedAt: var start }
            || id == Guid.Empty || now < start) return null;
        var offset = (long)(now - start).TotalMilliseconds;
        var path = MarkPath(id);
        var offsets = Read<long[]>(path) ?? [];
        Write(path, offsets.Append(offset).Distinct().Order().ToArray());
        return offset;
    }

    internal IReadOnlyList<long> ReadMarks(Guid meeting)
    {
        try { return Read<long[]>(MarkPath(meeting)) ?? []; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    private static T? Read<T>(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path)) : default;

    private static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(value));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
