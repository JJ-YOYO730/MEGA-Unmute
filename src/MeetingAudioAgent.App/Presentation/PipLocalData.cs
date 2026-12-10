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

    /// <summary>True the first time <paramref name="moment"/> is asked for on <paramref name="day"/> (greeting, wave, page flip).</summary>
    internal bool TryOnce(string moment, DateOnly day)
    {
        var path = Path.Combine(profile, "pip-moments.json");
        try
        {
            var moments = Read<Dictionary<string, DateOnly>>(path) ?? [];
            if (moments.GetValueOrDefault(moment) == day) return false;
            moments[moment] = day;
            Write(path, moments);
            return true;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The user's birthday (month and day, stored with year 2000), entered on the Me card.</summary>
    internal DateOnly? ReadBirthday()
    {
        try { return Read<DateOnly?>(Path.Combine(profile, "pip-birthday.json")); }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    internal void SaveBirthday(DateOnly? birthday)
    {
        var path = Path.Combine(profile, "pip-birthday.json");
        if (birthday is null) { if (File.Exists(path)) File.Delete(path); return; }
        Write(path, new DateOnly(2000, birthday.Value.Month, birthday.Value.Day));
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

    private string LetterPath => Path.Combine(profile, "pip-letter-read.txt");
    private string StickerPath => Path.Combine(profile, "pip-stickers.json");

    /// <summary>Whether the weekly letter for the week starting <paramref name="week"/> has been opened.</summary>
    internal bool LetterRead(DateOnly week)
    {
        try { return File.Exists(LetterPath) && File.ReadAllText(LetterPath).Trim() == week.ToString("yyyy-MM-dd"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    internal void MarkLetterRead(DateOnly week)
    {
        Directory.CreateDirectory(profile);
        File.WriteAllText(LetterPath, week.ToString("yyyy-MM-dd"));
    }

    /// <summary>Saves the sticker levels and returns the stickers that went up since last time (none on the very first run).</summary>
    internal IReadOnlyList<string> RaiseStickers(IReadOnlyDictionary<string, int> levels)
    {
        Dictionary<string, int>? before;
        try { before = Read<Dictionary<string, int>>(StickerPath); }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return []; }
        var raised = before is null ? [] : levels.Where(item => item.Value > before.GetValueOrDefault(item.Key)).Select(item => item.Key).ToArray();
        if (before is null || raised.Length > 0 || levels.Count != before.Count)
        {
            try { Write(StickerPath, levels); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return raised;
    }
}
