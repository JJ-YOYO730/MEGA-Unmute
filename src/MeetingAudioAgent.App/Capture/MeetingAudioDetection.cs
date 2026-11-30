using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace MeetingAudioAgent.App.Capture;

internal sealed record AudioMeeting(int ProcessId, string ProcessName, string? WindowTitle, string OutputDeviceId)
{
    internal bool InSameSession(AudioMeeting? other) => other is not null && ProcessId == other.ProcessId &&
        ProcessName.Equals(other.ProcessName, StringComparison.OrdinalIgnoreCase);
}

internal sealed record AudioSessionScan(IReadOnlyList<AudioMeeting> Meetings, bool Reliable,
    IReadOnlySet<string>? CompleteEndpointIds = null)
{
    internal static AudioSessionScan Unavailable { get; } = new([], false);
    internal bool CanConfirmAbsence(AudioMeeting meeting) => Reliable || CompleteEndpointIds?.Contains(meeting.OutputDeviceId) == true;
}

// Adapts the upstream MeetingRecorder audio-session detector. Endpoint and process identity
// travel with the detection so the recorder and mute probe can verify the same meeting.
internal static class WindowsMeetingAudio
{
    internal static AudioSessionScan Scan(IReadOnlyList<string> processNames)
    {
        if (processNames.Count == 0) return new([], true);

        using var enumerator = new MMDeviceEnumerator();
        var allowed = processNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var checkedDevices = new HashSet<string>(StringComparer.Ordinal);
        var completeDevices = new HashSet<string>(StringComparer.Ordinal);
        var meetings = new List<AudioMeeting>();
        var reliable = true;
        foreach (var role in new[] { Role.Communications, Role.Console })
        {
            try
            {
                using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, role);
                if (!checkedDevices.Add(device.ID)) continue;

                var sessions = device.AudioSessionManager.Sessions;
                var endpointReliable = true;
                for (var index = 0; index < sessions.Count; index++)
                {
                    using var session = sessions[index];
                    if (session.State != AudioSessionState.AudioSessionStateActive) continue;
                    var pid = session.GetProcessID;
                    if (pid is 0 or > int.MaxValue) continue;
                    var result = FindAllowedProcess((int)pid, allowed);
                    endpointReliable &= result.Reliable;
                    if (result.Match is not { } match || meetings.Any(meeting => meeting.ProcessId == match.Id && meeting.OutputDeviceId == device.ID)) continue;
                    meetings.Add(new(match.Id, match.Name, ReadWindowTitle(match.Id), device.ID));
                }
                reliable &= endpointReliable;
                if (endpointReliable) completeDevices.Add(device.ID);
            }
            catch (COMException ex) when (ex.HResult == unchecked((int)0x80070490)) { }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
            {
                Debug.WriteLine("读取会议音频会话失败：" + ex.Message);
                reliable = false;
            }
        }
        return new(meetings, reliable && checkedDevices.Count > 0, completeDevices);
    }

    internal static bool MatchesProcess(uint pid, ISet<string> allowed) =>
        allowed.Count > 0 && pid is > 0 and <= int.MaxValue && FindAllowedProcess((int)pid, allowed).Match is not null;

    private static (ProcessIdentity? Match, bool Reliable) FindAllowedProcess(int pid, ISet<string> allowed)
    {
        var visited = new HashSet<int>();
        for (var depth = 0; depth < 5 && pid > 4 && visited.Add(pid); depth++)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                var name = process.ProcessName;
                if (pid == Environment.ProcessId || name.Equals("MeetingRecorder", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("explorer", StringComparison.OrdinalIgnoreCase)) break;
                if (allowed.Contains(name)) return (new(pid, name), true);
                pid = GetParent(process);
            }
            catch (ArgumentException) { return (null, true); }
            catch (InvalidOperationException) { return (null, false); }
            catch (System.ComponentModel.Win32Exception) { return (null, false); }
        }
        return (null, true);
    }

    private static string? ReadWindowTitle(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var title = process.MainWindowTitle.Trim();
            if (title.Length > 0) return title;
            if (process.ProcessName.Equals("ms-teams_modulehost", StringComparison.OrdinalIgnoreCase))
            {
                var processes = Process.GetProcessesByName("ms-teams");
                try { return processes.Select(item => item.MainWindowTitle.Trim()).FirstOrDefault(item => item.Length > 0); }
                finally { foreach (var item in processes) item.Dispose(); }
            }
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        return null;
    }

    internal static int GetParent(Process process)
    {
        if (NtQueryInformationProcess(process.Handle, 0, out var info, Marshal.SizeOf<ProcessBasicInformation>(), out _) != 0)
            throw new InvalidOperationException("无法读取进程父项。");
        return info.ParentProcessId.ToInt32();
    }

    private sealed record ProcessIdentity(int Id, string Name);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        internal IntPtr Reserved1, PebBaseAddress, Reserved2, Reserved3, UniqueProcessId, ParentProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr processHandle, int informationClass,
        out ProcessBasicInformation information, int length, out int returnedLength);
}

internal sealed class MeetingAudioDetection(TimeProvider clock)
{
    private static readonly TimeSpan MinimumUncertainCoverage = TimeSpan.FromSeconds(30);
    private AudioMeeting? _candidate;
    private long _candidateSince;
    private long? _missingSince;
    private long? _unverifiedSince;

    internal AudioMeeting? Active { get; private set; }
    internal AudioMeeting? LostTracking { get; private set; }

    internal void Observe(AudioSessionScan scan, TimeSpan endDebounce)
    {
        var now = clock.GetTimestamp();
        LostTracking = null;
        var active = scan.Meetings.FirstOrDefault(meeting => meeting.InSameSession(Active));
        if (active is not null)
        {
            _missingSince = null;
            _unverifiedSince = null;
            Active = active;
            return;
        }

        if (Active is not null)
        {
            if (scan.CanConfirmAbsence(Active)) _missingSince ??= now;
            else
            {
                _missingSince = null;
                _unverifiedSince ??= now;
            }
            var confirmedEnd = _missingSince.HasValue && clock.GetElapsedTime(_missingSince.Value, now) >= endDebounce;
            var maximumUncertainty = endDebounce > MinimumUncertainCoverage ? endDebounce : MinimumUncertainCoverage;
            var timedOut = _unverifiedSince.HasValue && clock.GetElapsedTime(_unverifiedSince.Value, now) >= maximumUncertainty;
            if (confirmedEnd || timedOut)
            {
                if (!confirmedEnd) LostTracking = Active;
                Active = null;
                _missingSince = null;
                _unverifiedSince = null;
            }
        }

        var candidate = scan.Meetings.FirstOrDefault(meeting => meeting.InSameSession(_candidate)) ?? scan.Meetings.FirstOrDefault();
        if (candidate is null || !candidate.InSameSession(_candidate)) _candidateSince = now;
        _candidate = candidate;
        if (Active is null && candidate is not null && clock.GetElapsedTime(_candidateSince, now) >= TimeSpan.FromSeconds(4))
            Active = candidate;
    }
}
