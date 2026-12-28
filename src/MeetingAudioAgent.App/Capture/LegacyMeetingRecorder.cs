using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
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
        Mutex? candidate = null;
        try
        {
            // The legacy launcher checks whether this named object already exists. An open handle
            // reserves capture without relying on the owning thread of a mutex acquisition.
            candidate = new Mutex(initiallyOwned: false, FormalMutexName, out var created);
            if (!created || AnotherRecorderProcessExists()) return null;
            var reservation = candidate;
            candidate = null;
            return reservation;
        }
        catch (UnauthorizedAccessException) { return null; }
        finally { candidate?.Dispose(); }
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
        // Avoid constructing Process objects for every running app just to find two
        // names. Start still samples both sides of the formal recorder reservation.
        const uint processesOnly = 2;
        using var snapshot = CreateToolhelp32Snapshot(processesOnly, 0);
        if (snapshot.IsInvalid) throw new Win32Exception();
        var entry = new ProcessEntry { Size = (uint)Unsafe.SizeOf<ProcessEntry>() };
        for (var hasData = Process32FirstW(snapshot, ref entry); hasData; hasData = Process32NextW(snapshot, ref entry))
        {
            var file = MemoryMarshal.Cast<ushort, char>(entry.Image[..]);
            var end = file.IndexOf('\0');
            if (entry.Id == Environment.ProcessId || entry.Id > int.MaxValue || !IsLegacyImage(end >= 0 ? file[..end] : file)) continue;
            try
            {
                using var process = Process.GetProcessById((int)entry.Id);
                // A legacy process may exit between snapshot and lookup.
                if (IsLegacyImage(process.ProcessName) && !HasExited(process) && !(hasReservation && IsFormalInstallation(process)))
                    return true;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        const int noMoreFiles = 18;
        if (Marshal.GetLastPInvokeError() != noMoreFiles) throw new Win32Exception();
        return false;
    }

    internal static bool IsLegacyImage(ReadOnlySpan<char> image)
    {
        if (image.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) image = image[..^4];
        return image.Equals("MeetingRecorder", StringComparison.OrdinalIgnoreCase) ||
               image.Equals("MeetingRecorder.Trial", StringComparison.OrdinalIgnoreCase);
    }

    [InlineArray(260)]
    private struct ImageBuffer { private ushort _first; }

    // PROCESSENTRY32W. The fixed UTF-16 buffer avoids allocating a string for every row.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessEntry
    {
        internal uint Size, Usage, Id;
        internal nuint Heap;
        internal uint Module, Threads, Parent;
        internal int Priority;
        internal uint Flags;
        internal ImageBuffer Image;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);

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
