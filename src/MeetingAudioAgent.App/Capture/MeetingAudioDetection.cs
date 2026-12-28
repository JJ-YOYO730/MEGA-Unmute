using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace MeetingAudioAgent.App.Capture;

internal sealed record AudioMeeting(int ProcessId, string ProcessName, string? WindowTitle, string OutputDeviceId)
{
    internal bool HasSignal { get; init; }
    internal long CreatedAt { get; init; }

    internal bool InSameSession(AudioMeeting? other) => other is not null && ProcessId == other.ProcessId &&
        CreatedAt == other.CreatedAt && ProcessName.Equals(other.ProcessName, StringComparison.OrdinalIgnoreCase);
}

internal sealed record AudioSessionScan(IReadOnlyList<AudioMeeting> Meetings, bool Reliable,
    IReadOnlySet<string>? CompleteEndpointIds = null)
{
    internal static AudioSessionScan Unavailable { get; } = new([], false);
    internal bool CanConfirmAbsence(AudioMeeting meeting) => Reliable || CompleteEndpointIds?.Contains(meeting.OutputDeviceId) == true;

    // A handoff may briefly expose two active sessions for the same process. A changed
    // enumeration order alone must never cause the loopback device to oscillate.
    internal AudioMeeting? Match(AudioMeeting? previous)
    {
        if (previous is null) return null;
        AudioMeeting? other = null;
        foreach (var meeting in Meetings)
        {
            if (!meeting.InSameSession(previous)) continue;
            if (meeting.OutputDeviceId == previous.OutputDeviceId) return meeting;
            if (other is null || !other.HasSignal && meeting.HasSignal) other = meeting;
        }
        // A partial scan can prove that B exists, but not that A stopped. An audible
        // alternative is debounced by the detector rather than accepted on a single poll.
        return CanConfirmAbsence(previous) ? other : null;
    }
}

// Adapts the upstream MeetingRecorder audio-session detector. Endpoint and process identity
// travel with the detection so the recorder and mute probe can verify the same meeting.
internal static class WindowsMeetingAudio
{
    internal readonly record struct EndpointSessions(string DeviceId, IReadOnlyList<AudioMeeting> Meetings, bool Reliable);

    internal static AudioSessionScan Scan(IReadOnlyList<string> processNames)
    {
        if (processNames.Count == 0) return new([], true);

        using var enumerator = new MMDeviceEnumerator();
        var allowed = processNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Cache process lookups only within this scan. PIDs can be recycled between polls.
        var processes = new Dictionary<int, ProcessIdentity?>();
        ProcessIdentity? Lookup(int pid)
        {
            if (!processes.TryGetValue(pid, out var process)) processes[pid] = process = ReadIdentity(pid);
            return process;
        }
        var titles = new Dictionary<int, string?>();
        EndpointSessions Read(MMDevice endpoint)
        {
            using var device = endpoint;
            var id = device.ID;
            var meetings = new List<AudioMeeting>();
            var reliable = true;
            var sessions = device.AudioSessionManager.Sessions;
            var count = sessions.Count;
            for (var index = 0; index < count; index++)
            {
                try
                {
                    using var session = sessions[index];
                    if (session.State != AudioSessionState.AudioSessionStateActive) continue;
                    var raw = session.GetProcessID;
                    if (raw is 0 or > int.MaxValue) continue;
                    var pid = (int)raw;
                    var result = FindAllowedProcess(pid, allowed, Lookup);
                    reliable &= result.Reliable;
                    if (result.Match is not { } match) continue;
                    if (!titles.TryGetValue(match.Id, out var title)) titles[match.Id] = title = ReadWindowTitle(match);
                    var signal = false;
                    try { signal = session.AudioMeterInformation?.MasterPeakValue > 0; }
                    catch (Exception ex) when (ProbeFailed(ex)) { /* Some drivers expose sessions without meters. */ }
                    var prior = meetings.FindIndex(meeting => meeting.ProcessId == match.Id);
                    if (prior < 0) meetings.Add(new(match.Id, match.Name, title, id) { HasSignal = signal, CreatedAt = match.CreatedAt });
                    else if (signal) meetings[prior] = meetings[prior] with { HasSignal = true };
                }
                catch (Exception ex) when (ProbeFailed(ex)) { reliable = false; }
            }
            return new(id, meetings, reliable);
        }

        try
        {
            // A meeting application can be routed to USB or Bluetooth independently of
            // both Windows defaults. Query the active render devices, never open audio here.
            var outputs = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            var scan = ScanEndpoints(outputs.Count, index => Read(outputs[index]));
            if (scan.Meetings.Count < 2 || scan.Meetings[0].HasSignal != scan.Meetings[1].HasSignal) return scan;
            // Preserve the original communications/console priority when several
            // sessions are equally plausible. No default lookups on the idle path.
            foreach (var role in new[] { Role.Communications, Role.Console })
            {
                try
                {
                    using var preferred = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, role);
                    var id = preferred.ID;
                    if (scan.Meetings.Any(item => item.OutputDeviceId == id && item.HasSignal == scan.Meetings[0].HasSignal))
                        return scan with { Meetings = scan.Meetings.OrderByDescending(item => item.HasSignal)
                            .ThenByDescending(item => item.OutputDeviceId == id).ToArray() };
                }
                catch (Exception ex) when (ProbeFailed(ex)) { }
            }
            return scan;
        }
        catch (Exception ex) when (ProbeFailed(ex))
        {
            // Keep the previous default-device path when enumeration itself is unavailable.
            return ScanEndpoints(2, index => Read(enumerator.GetDefaultAudioEndpoint(DataFlow.Render,
                index == 0 ? Role.Communications : Role.Console))) with { Reliable = false };
        }
    }

    private static bool ProbeFailed(Exception error) => error is COMException or InvalidOperationException
        or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception
        or InvalidCastException or NotSupportedException or IndexOutOfRangeException;

    internal static AudioSessionScan ScanEndpoints(int count, Func<int, EndpointSessions> read)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var complete = new HashSet<string>(StringComparer.Ordinal);
        var meetings = new List<AudioMeeting>();
        var reliable = count > 0;
        for (var index = 0; index < count; index++)
        {
            try
            {
                var endpoint = read(index);
                if (!seen.Add(endpoint.DeviceId)) continue;
                if (endpoint.Reliable) complete.Add(endpoint.DeviceId);
                else reliable = false;
                meetings.AddRange(endpoint.Meetings);
            }
            catch (Exception ex) when (ProbeFailed(ex))
            {
                Debug.WriteLine("读取会议音频会话失败：" + ex.Message);
                reliable = false;
            }
        }
        if (meetings.Count > 1) meetings = meetings.OrderByDescending(item => item.HasSignal).ToList();
        return new(meetings, reliable, complete);
    }

    internal static bool MatchesProcess(uint pid, ISet<string> allowed) =>
        allowed.Count > 0 && pid is > 0 and <= int.MaxValue && FindAllowedProcess((int)pid, allowed, ReadIdentity).Match is not null;

    internal static (ProcessIdentity? Match, bool Reliable) FindAllowedProcess(int pid, ISet<string> allowed, Func<int, ProcessIdentity?> read)
    {
        var childCreatedAt = long.MaxValue;
        for (var depth = 0; depth < 5 && pid > 4 && pid != Environment.ProcessId; depth++)
        {
            try
            {
                var process = read(pid);
                // A reused PID is not the parent of a process that predates it.
                if (process is null || process.CreatedAt > childCreatedAt ||
                    process.Name.Equals("MeetingRecorder", StringComparison.OrdinalIgnoreCase) ||
                    process.Name.Equals("explorer", StringComparison.OrdinalIgnoreCase)) break;
                if (allowed.Contains(process.Name)) return (process, true);
                if (process.ParentId is not { } parent) return (null, false);
                pid = parent;
                childCreatedAt = process.CreatedAt;
            }
            catch (ArgumentException) { return (null, true); }
            catch (InvalidOperationException) { return (null, false); }
            catch (System.ComponentModel.Win32Exception) { return (null, false); }
        }
        return (null, true);
    }

    private static string? ReadWindowTitle(ProcessIdentity identity)
    {
        try
        {
            using var process = Process.GetProcessById(identity.Id);
            if (process.StartTime.ToFileTimeUtc() != identity.CreatedAt) return null;
            var title = process.MainWindowTitle.Trim();
            if (title.Length > 0) return title;
            if (identity.Name.Equals("ms-teams_modulehost", StringComparison.OrdinalIgnoreCase))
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
        if (NtQueryInformationProcess(process.SafeHandle, 0, out var info, Marshal.SizeOf<ProcessBasicInformation>(), out _) != 0)
            throw new InvalidOperationException("无法读取进程父项。");
        return info.ParentProcessId.ToInt32();
    }

    internal sealed record ProcessIdentity(int Id, string Name, long CreatedAt, int? ParentId);

    // Query just the image, creation time and parent with one limited-access handle.
    // Resolve each ancestor once per scan even when several sessions share a host.
    internal static ProcessIdentity? ReadIdentity(int pid)
    {
        const int queryLimitedInformation = 0x1000;
        using var handle = OpenProcess(queryLimitedInformation, false, pid);
        if (handle.IsInvalid)
        {
            if (Marshal.GetLastPInvokeError() == 87) return null; // Process exited.
            throw new System.ComponentModel.Win32Exception();
        }
        if (!GetProcessTimes(handle, out var created, out var exited, out _, out _))
            throw new System.ComponentModel.Win32Exception();
        if (exited != 0) return null;
        var path = System.Buffers.ArrayPool<char>.Shared.Rent(512);
        try
        {
            var length = path.Length;
            if (!QueryFullProcessImageName(handle, 0, path, ref length))
            {
                if (Marshal.GetLastPInvokeError() != 122) throw new System.ComponentModel.Win32Exception();
                var longPath = System.Buffers.ArrayPool<char>.Shared.Rent(32768);
                System.Buffers.ArrayPool<char>.Shared.Return(path);
                path = longPath;
                length = path.Length;
                if (!QueryFullProcessImageName(handle, 0, path, ref length)) throw new System.ComponentModel.Win32Exception();
            }
            var file = Path.GetFileName(path.AsSpan(0, length));
            var name = (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file).ToString();
            int? parent = NtQueryInformationProcess(handle, 0, out var info,
                Marshal.SizeOf<ProcessBasicInformation>(), out _) == 0 ? info.ParentProcessId.ToInt32() : null;
            return new(pid, name, created, parent);
        }
        finally { System.Buffers.ArrayPool<char>.Shared.Return(path); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(int access, bool inheritHandle, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle handle, int flags, [Out] char[] path, ref int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle handle, out long created, out long exited, out long kernel, out long user);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        internal IntPtr Reserved1, PebBaseAddress, Reserved2, Reserved3, UniqueProcessId, ParentProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle processHandle, int informationClass,
        out ProcessBasicInformation information, int length, out int returnedLength);
}

internal sealed class MeetingAudioDetection(TimeProvider clock)
{
    private static readonly TimeSpan MinimumUncertainCoverage = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ActivationTime = TimeSpan.FromSeconds(4);
    private AudioMeeting? _candidate;
    private AudioMeeting? _unresolvedRoute;
    private long _candidateSince;
    private long? _previousScan;
    private string? _newRoute;
    private long _routeSince;
    private long? _missingSince;
    private long? _unverifiedSince;

    internal AudioMeeting? Active { get; private set; }
    internal AudioMeeting? LostTracking { get; private set; }

    internal void Reset()
    {
        Active = LostTracking = _candidate = _unresolvedRoute = null;
        _newRoute = null;
        _previousScan = _missingSince = _unverifiedSince = null;
    }

    internal void Observe(AudioSessionScan scan, TimeSpan endDebounce)
    {
        var now = clock.GetTimestamp();
        // A long suspension is not evidence of uninterrupted activation.
        if (_previousScan.HasValue && clock.GetElapsedTime(_previousScan.Value, now) > ActivationTime + ActivationTime)
        {
            _candidate = null;
            _newRoute = null;
        }
        _previousScan = now;
        LostTracking = null;
        var active = scan.Match(Active);
        // An absent but unreadable old endpoint has no current meter reading. Preserve
        // its route unless another endpoint for this exact process stays audible.
        var audible = Active is not null && active?.HasSignal != true
            ? scan.Meetings.FirstOrDefault(item => item.HasSignal && item.InSameSession(Active)) : null;
        if (audible is null) _newRoute = null;
        else if (_newRoute != audible.OutputDeviceId)
        {
            _newRoute = audible.OutputDeviceId;
            _routeSince = now;
        }
        else if (clock.GetElapsedTime(_routeSince, now) >= TimeSpan.FromSeconds(1))
        {
            active = audible;
            _newRoute = null;
        }
        if (active is not null)
        {
            _candidate = null;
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
                if (!confirmedEnd) _unresolvedRoute = LostTracking = Active;
                Active = null;
                _missingSince = null;
                _unverifiedSince = null;
            }
        }

        // A timeout must not immediately start a second recording on the same silent
        // fallback. Allow a fresh activation after recovery or sustained audible evidence.
        // A manual recording can already be using the first candidate before the
        // automatic four-second activation window closes. Don't transfer that window.
        var observedCandidate = scan.Match(_candidate);
        if (Active is null && _candidate is not null && observedCandidate is null && !scan.CanConfirmAbsence(_candidate))
        {
            _unresolvedRoute ??= _candidate;
            _candidate = null;
        }
        var recovered = scan.Match(_unresolvedRoute);
        if (_unresolvedRoute is not null && (recovered is not null || scan.CanConfirmAbsence(_unresolvedRoute)))
            _unresolvedRoute = null;
        bool Eligible(AudioMeeting meeting) => !meeting.InSameSession(Active) &&
            (!meeting.InSameSession(_unresolvedRoute) || meeting.HasSignal);
        var candidate = observedCandidate is { } current && Eligible(current) ? current
            : recovered ?? scan.Meetings.FirstOrDefault(Eligible);
        if (candidate is null || !candidate.InSameSession(_candidate)) _candidateSince = now;
        _candidate = candidate;
        if (Active is null && candidate is not null && clock.GetElapsedTime(_candidateSince, now) >= ActivationTime)
        {
            Active = candidate;
            if (candidate.InSameSession(_unresolvedRoute)) _unresolvedRoute = null;
        }
    }
}
