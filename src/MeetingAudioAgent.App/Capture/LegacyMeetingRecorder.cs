using System.Diagnostics;
using System.Text.Json;

namespace MeetingAudioAgent.App.Capture;

internal static class LegacyMeetingRecorder
{
    internal const string FormalMutexName = "MeetingRecorderUniqueMutexName_f197da08";

    internal static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeetingRecorder", "settings.json");

    private static readonly string FormalExecutable = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "MeetingRecorder", "MeetingRecorder.exe");

    internal static RecordingCaptureOptions ReadPreferences(RecordingCaptureOptions current, string path)
    {
        if (current.LegacySettingsMigrated) return current;
        if (!File.Exists(path)) return current with { LegacySettingsMigrated = true };

        using var stream = File.OpenRead(path);
        using var document = JsonDocument.Parse(stream);
        var preferences = document.RootElement;
        var remember = ReadFlag(preferences, "RememberMicrophoneDevice", current.RememberMicrophoneDevice);
        var microphone = preferences.TryGetProperty("MicrophoneDeviceId", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString() ?? "" : current.MicrophoneDeviceId;
        var processes = preferences.TryGetProperty("WhitelistedProcesses", out var names) && names.ValueKind == JsonValueKind.Array
            ? names.EnumerateArray().Where(name => name.ValueKind == JsonValueKind.String).Select(name => name.GetString()!).ToArray()
            : current.AllowedProcesses;
        var debounce = preferences.TryGetProperty("DebounceSeconds", out var seconds) && seconds.ValueKind == JsonValueKind.Number &&
            seconds.TryGetInt32(out var duration) ? duration : current.EndDebounceSeconds;

        return (current with
        {
            LegacySettingsMigrated = true,
            RememberMicrophoneDevice = remember,
            MicrophoneDeviceId = remember ? microphone : "",
            FollowMeetingMicrophoneMute = ReadFlag(preferences, "FollowMeetingMicrophoneMute", current.FollowMeetingMicrophoneMute),
            AllowedProcesses = processes,
            EndDebounceSeconds = debounce
        }).Normalize();
    }

    internal static IDisposable? TryReserve()
    {
        if (AnotherRecorderProcessExists()) return null;
        try
        {
            // The legacy launcher checks whether this named object already exists. An open handle
            // reserves capture without relying on the owning thread of a mutex acquisition.
            var reservation = new Mutex(initiallyOwned: false, FormalMutexName, out var created);
            if (created && !AnotherRecorderProcessExists()) return reservation;
            reservation.Dispose();
            return null;
        }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static bool IsRunning()
    {
        if (AnotherRecorderProcessExists()) return true;
        try
        {
            if (!Mutex.TryOpenExisting(FormalMutexName, out var existing)) return false;
            existing.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }
    }

    internal static bool AnotherRecorderProcessExists() => FindLegacyProcess(hasReservation: false);

    internal static bool CompetingRecorderProcessExists() => FindLegacyProcess(hasReservation: true);

    private static bool FindLegacyProcess(bool hasReservation)
    {
        foreach (var name in new[] { "MeetingRecorder", "MeetingRecorder.Trial" })
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                if (processes.Any(process => process.Id != Environment.ProcessId && !HasExited(process) &&
                    !(hasReservation && IsFormalInstallation(process)))) return true;
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }
        return false;
    }

    private static bool IsFormalInstallation(Process process)
    {
        // The installed launcher may briefly show its already-running dialog while the
        // reserved formal mutex prevents it from creating capture services.
        try { return FormalExecutable.Equals(process.MainModule?.FileName, StringComparison.OrdinalIgnoreCase); }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch (InvalidOperationException) { return true; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static bool ReadFlag(JsonElement preferences, string name, bool fallback) =>
        preferences.TryGetProperty(name, out var property) && property.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? property.GetBoolean() : fallback;
}
