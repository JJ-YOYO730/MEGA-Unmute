using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace MeetingAudioAgent.App.Capture;

internal enum MeetingMuteState { Unknown, Muted, Unmuted, Disabled, UnverifiedInstallation }

internal sealed record MeetingMuteObservation(MeetingMuteState State, long ObservedAt, string Message)
{
    internal static readonly TimeSpan MaximumAge = TimeSpan.FromSeconds(2);
    internal const string RecordingFirstHint = "，录音优先，联动不会关闭麦克风。可手动关闭麦克风录音。";

    internal MeetingMuteObservation Fresh(TimeProvider clock) => State is MeetingMuteState.Muted or MeetingMuteState.Unmuted &&
        clock.GetElapsedTime(ObservedAt) > MaximumAge
            ? new(MeetingMuteState.Unknown, ObservedAt, "会议静音状态已过期" + RecordingFirstHint) : this;
}

internal sealed class MeetingMuteMonitor(TimeProvider clock, Func<AudioMeeting, MeetingMuteState> read)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(350);
    private ProbeRequest? _request;
    private Task<MeetingMuteObservation>? _task;
    private MeetingMuteObservation? _last;
    private AudioMeeting? _meeting;
    private Guid _recording;
    private bool _enabled;
    private long _generation;

    internal MeetingMuteObservation Poll(Guid recordingId, AudioMeeting? meeting, AudioSessionScan scan, bool enabled)
    {
        var now = clock.GetTimestamp();
        if (_enabled != enabled || _recording != recordingId || !(meeting?.InSameSession(_meeting) ?? _meeting is null))
        {
            _enabled = enabled;
            _recording = recordingId;
            _meeting = meeting;
            _generation++;
            _last = null;
        }
        var active = meeting is null ? null : scan.Meetings.FirstOrDefault(item => item.InSameSession(meeting));
        var supported = active is not null && WindowsMeetingMute.IsSupported(active.ProcessName);
        var unique = supported && scan.Reliable && scan.Meetings.All(item => item.InSameSession(active));
        if (_task is { IsCompletedSuccessfully: true })
        {
            if (enabled && unique && _request?.Generation == _generation)
                _last = _task.Result.Fresh(clock);
            _task = null;
        }

        if (!enabled || !unique)
        {
            // A probe that spans an ambiguous context cannot confirm mute when the context recovers.
            if (_request?.Generation == _generation) _generation++;
            _last = null;
            if (!enabled) return new(MeetingMuteState.Disabled, now, "会议静音跟随已关闭");
            if (active is null) return new(MeetingMuteState.Unknown, now, "未确认当前会议客户端" + MeetingMuteObservation.RecordingFirstHint);
            if (!supported) return new(MeetingMuteState.Unknown, now, "当前会议客户端未验证静音联动" + MeetingMuteObservation.RecordingFirstHint);
            return new(MeetingMuteState.Unknown, now, "会议上下文无法唯一确认" + MeetingMuteObservation.RecordingFirstHint);
        }

        if (_task is null && (_request?.Generation != _generation || clock.GetElapsedTime(_request.StartedAt, now) >= Interval))
        {
            var request = new ProbeRequest(active!, now, _generation);
            _request = request;
            // A UI Automation provider can block. At most one query may be outstanding,
            // and stale data expires independently on the recording thread.
            _task = Task.Run(() => Observe(request));
        }

        var observation = _last?.Fresh(clock);
        if (_task is not null && _request is { } pending && clock.GetElapsedTime(pending.StartedAt, now) > MeetingMuteObservation.MaximumAge &&
            observation is null or { State: MeetingMuteState.Unknown })
            return new(MeetingMuteState.Unknown, now, "读取会议静音状态超时" + MeetingMuteObservation.RecordingFirstHint);
        return observation ?? new(MeetingMuteState.Unknown, now, "正在确认会议静音状态");
    }

    private MeetingMuteObservation Observe(ProbeRequest request)
    {
        MeetingMuteState state;
        try { state = read(request.Meeting); }
        catch (Exception) { state = MeetingMuteState.Unknown; }
        return new(state, request.StartedAt, state switch
        {
            MeetingMuteState.Muted => "已确认会议客户端静音",
            MeetingMuteState.Unmuted => "已确认会议客户端麦克风开启",
            MeetingMuteState.UnverifiedInstallation => "客户端安装路径未通过验证" + MeetingMuteObservation.RecordingFirstHint,
            _ => "无法确认会议客户端静音状态" + MeetingMuteObservation.RecordingFirstHint
        });
    }

    private sealed record ProbeRequest(AudioMeeting Meeting, long StartedAt, long Generation);
}

// Read-only adaptation of the verified MeetingRecorder WeCom and Feishu selectors. A window
// must belong to the active audio process or its validated executable ancestry.
internal static class WindowsMeetingMute
{
    private const string WeComWindow = "WeWorkMeetingWindow";
    private const string WeComToolbar = "WeWorkMeetingWindow.DialogWidget.MainWidget.LeftStackedWidget.MediaRoomWidget.MeetingStageWidget.ToolbarContainer";
    private static readonly string[] FeishuHierarchy =
        ["RootView", "NonClientView", "ShadowBorderFrameView", "ClientView", "MiniDialog", "ContainerView", "MiniDialogMicrophoneButton"];

    internal static bool IsSupported(string processName) => processName.Equals("wwmapp", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("WXWork", StringComparison.OrdinalIgnoreCase) || processName.Equals("Feishu", StringComparison.OrdinalIgnoreCase);

    internal static MeetingMuteState Read(AudioMeeting meeting)
    {
        var feishu = meeting.ProcessName.Equals("Feishu", StringComparison.OrdinalIgnoreCase);
        var family = GetTrustedAncestry(meeting.ProcessId, feishu);
        if (family.Count == 0) return MeetingMuteState.UnverifiedInstallation;

        var windows = new List<(IntPtr Window, int Pid)>();
        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out var pid);
            if (pid <= int.MaxValue && family.Contains((int)pid) && IsWindowVisible(handle) && (!feishu || !IsIconic(handle)))
                windows.Add((handle, (int)pid));
            return windows.Count < 32;
        }, IntPtr.Zero);
        if (windows.Count >= 32) return MeetingMuteState.Unknown;

        MeetingMuteState? evidence = null;
        foreach (var (handle, pid) in windows)
        {
            var root = AutomationElement.FromHandle(handle);
            if (root is null || root.Current.ProcessId != pid) return MeetingMuteState.Unknown;
            var state = feishu ? ReadFeishuWindow(root, pid) : ReadWeComWindow(root, pid);
            if (state is null) continue;
            GetWindowThreadProcessId(handle, out var currentPid);
            if (evidence.HasValue || currentPid != (uint)pid || !IsWindowVisible(handle) || feishu && IsIconic(handle))
                return MeetingMuteState.Unknown;
            evidence = state;
        }
        return evidence ?? MeetingMuteState.Unknown;
    }

    private static MeetingMuteState? ReadWeComWindow(AutomationElement root, int pid)
    {
        if (root.Current.AutomationId != WeComWindow) return null;
        var toolbar = Unique(root, TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, WeComToolbar), pid);
        var audio = Unique(toolbar, TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "AudioExtensionButton"), pid);
        var button = Unique(audio, TreeScope.Children, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, "选择音频")), pid);
        var label = Unique(button, TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
            new PropertyCondition(AutomationElement.AutomationIdProperty, "text_lbl_")), pid);
        return label?.Current.Name switch
        {
            "解除静音" => MeetingMuteState.Muted,
            "静音" => MeetingMuteState.Unmuted,
            _ => MeetingMuteState.Unknown
        };
    }

    private static MeetingMuteState? ReadFeishuWindow(AutomationElement root, int pid)
    {
        var rootProperties = root.Current;
        if (rootProperties.ClassName != "Chrome_WidgetWin_0" || rootProperties.AutomationId.Length != 0 || rootProperties.ControlType != ControlType.Pane)
            return null;

        AutomationElement? element = root;
        var meetingWindow = false;
        foreach (var className in FeishuHierarchy)
        {
            var type = className == "MiniDialogMicrophoneButton" ? ControlType.Button : ControlType.Pane;
            element = Unique(element, TreeScope.Children, new AndCondition(
                new PropertyCondition(AutomationElement.ClassNameProperty, className),
                new PropertyCondition(AutomationElement.AutomationIdProperty, ""),
                new PropertyCondition(AutomationElement.ControlTypeProperty, type)), pid);
            if (element is null) return meetingWindow ? MeetingMuteState.Unknown : null;
            if (className == "MiniDialog") meetingWindow = true;
        }
        if (element is null || !element.Current.IsEnabled) return MeetingMuteState.Unknown;
        return element.Current.Name switch
        {
            "打开麦克风" => MeetingMuteState.Muted,
            "关闭麦克风" => MeetingMuteState.Unmuted,
            _ => MeetingMuteState.Unknown
        };
    }

    private static AutomationElement? Unique(AutomationElement? element, TreeScope scope, Condition condition, int pid)
    {
        if (element is null) return null;
        var matches = element.FindAll(scope, condition);
        return matches.Count == 1 && matches[0].Current.ProcessId == pid ? matches[0] : null;
    }

    private static HashSet<int> GetTrustedAncestry(int processId, bool feishu)
    {
        var result = new HashSet<int>();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var weComRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "WXWork") + Path.DirectorySeparatorChar;
        for (var depth = 0; depth < 8 && processId > 4 && !result.Contains(processId); depth++)
        {
            using var process = Process.GetProcessById(processId);
            var path = process.MainModule?.FileName;
            if (path is null || !Path.IsPathFullyQualified(path)) break;
            var verified = feishu ? IsTrustedFeishuExecutable(path, localAppData) :
                path.StartsWith(weComRoot, StringComparison.OrdinalIgnoreCase) && path.EndsWith("\\WeMeet\\wwmapp.exe", StringComparison.OrdinalIgnoreCase);
            if (!verified) break;
            result.Add(processId);
            if (!feishu) break;
            processId = WindowsMeetingAudio.GetParent(process);
        }
        return result;
    }

    internal static bool IsTrustedFeishuExecutable(string path, string localAppData, Func<string, FileAttributes>? readAttributes = null)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(localAppData)) return false;
        try
        {
            var normalized = Path.GetFullPath(path);
            if (!string.Equals(normalized, path, StringComparison.OrdinalIgnoreCase)) return false;

            var root = Path.Combine(Path.GetFullPath(localAppData), "Feishu");
            var versionDirectory = Path.GetDirectoryName(normalized);
            var version = Path.GetFileName(versionDirectory);
            // Feishu ships both a fixed "app" directory and versioned "app.<build>" directories.
            var supportedDirectory = string.Equals(version, "app", StringComparison.OrdinalIgnoreCase) ||
                version is { Length: > 4 } && version.StartsWith("app.", StringComparison.OrdinalIgnoreCase) &&
                !version.EndsWith('.') && !version.EndsWith(' ') && !version.Contains(':');
            if (!string.Equals(Path.GetDirectoryName(versionDirectory), root, StringComparison.OrdinalIgnoreCase) ||
                !supportedDirectory ||
                !string.Equals(Path.GetFileName(normalized), "Feishu.exe", StringComparison.OrdinalIgnoreCase)) return false;

            readAttributes ??= File.GetAttributes;
            const FileAttributes relevant = FileAttributes.Directory | FileAttributes.ReparsePoint;
            return (readAttributes(root) & relevant) == FileAttributes.Directory &&
                (readAttributes(versionDirectory!) & relevant) == FileAttributes.Directory &&
                (readAttributes(normalized) & relevant) == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private delegate bool WindowEnumerator(IntPtr handle, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowEnumerator callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);
}
