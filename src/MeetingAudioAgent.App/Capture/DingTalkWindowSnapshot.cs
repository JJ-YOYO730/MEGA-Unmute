using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Capture;

internal readonly record struct DingTalkWindowView(nint Handle, nint Owner, int ProcessId, Rectangle Bounds,
    string ClassName, string Title);

internal sealed class DingTalkWindowSnapshot
{
    private static readonly Regex WeComMeetingTitle = new(
        @"(?:^|[-–—|｜])\s*企业微信\s*[-–—·|｜]?\s*会议\s*(?:$|[-–—|｜]|[（(]\d+[）)]$)", RegexOptions.CultureInvariant);
    private static readonly Regex FeishuMeetingTitle = new(
        @"(?:^|[-–—|｜])\s*飞书会议\s*(?:$|[-–—|｜])", RegexOptions.CultureInvariant);
    private readonly IReadOnlyList<DingTalkWindowView> _topToBottom;
    internal DingTalkWindowView? Floating { get; }
    internal DingTalkWindowView? Main { get; }
    internal int MeetingProcessCount { get; }
    internal bool HasAmbiguousView { get; }

    internal DingTalkWindowSnapshot(IReadOnlyList<DingTalkWindowView> topToBottom, int[] meetingProcesses, MeetingPageProvider provider)
    {
        _topToBottom = topToBottom;
        var views = topToBottom.Where(view => meetingProcesses.Contains(view.ProcessId));
        var main = views.Where(view => IsMain(view, provider)).ToArray();
        var floating = views.Where(view => IsFloating(view, provider));
        if (provider == MeetingPageProvider.DingTalk)
        {
            // Participant cards use the same Qt class and title as the stand-alone mini window.
            // Only discard owned surfaces inside the one meeting that we can identify.
            if (main is [var host])
                floating = floating.Where(view => !IsEmbeddedIn(view, host, topToBottom));
            // One mini window can have several coincident rendering layers.
            floating = floating.DistinctBy(view => (view.ProcessId, view.Bounds));
        }
        var small = floating.ToArray();
        MeetingProcessCount = small.Concat(main).Select(view => view.ProcessId).Distinct().Count();
        HasAmbiguousView = small.Length > 1 || main.Length > 1;
        Floating = small is [var tool] ? tool : null;
        Main = main is [var full] ? full : null;
    }

    private static bool IsEmbeddedIn(DingTalkWindowView view, DingTalkWindowView host,
        IReadOnlyList<DingTalkWindowView> windows)
    {
        if (view.ProcessId != host.ProcessId || !host.Bounds.Contains(view.Bounds)) return false;
        var owner = view.Owner;
        for (var depth = 0; depth < 6 && owner != nint.Zero; depth++)
        {
            if (owner == host.Handle) return true;
            owner = windows.FirstOrDefault(parent => parent.Handle == owner && parent.ProcessId == host.ProcessId).Owner;
        }
        return false;
    }

    internal static DingTalkWindowSnapshot Collect(int[] meetingProcesses, MeetingPageProvider provider = MeetingPageProvider.DingTalk)
    {
        var windows = new List<DingTalkWindowView>();
        EnumWindows((handle, _) =>
        {
            if (!TryReadBounds(handle, out var bounds)) return true;
            GetWindowThreadProcessId(handle, out var processId);
            var relevant = meetingProcesses.Contains((int)processId);
            windows.Add(new(handle, GetWindow(handle, 4), (int)processId, bounds,
                relevant ? ReadName(handle, className: true) : "", relevant ? ReadName(handle, className: false) : ""));
            return true;
        }, nint.Zero);
        return new(windows, meetingProcesses, provider);
    }

    internal static bool IsFloating(DingTalkWindowView view, MeetingPageProvider provider)
    {
        var aspect = (double)view.Bounds.Width / view.Bounds.Height;
        return provider switch
        {
            MeetingPageProvider.Feishu => IsFeishuMeeting(view) &&
                view.Bounds.Width is >= 175 and <= 960 && view.Bounds.Height is >= 60 and <= 270 &&
                aspect >= 1.7,
            MeetingPageProvider.DingTalk or MeetingPageProvider.WeCom =>
                view.ClassName.EndsWith("QWindowToolSaveBits", StringComparison.Ordinal) &&
                view.Bounds.Width is >= 150 and <= 950 && view.Bounds.Height is >= 80 and <= 630 &&
                aspect is >= 1.35 and <= 2.2 && (provider == MeetingPageProvider.DingTalk
                    ? view.Title.Trim().Equals("tblive", StringComparison.OrdinalIgnoreCase)
                    : WeComMeetingTitle.IsMatch(view.Title)),
            _ => false
        };
    }

    internal static bool IsMain(DingTalkWindowView view, MeetingPageProvider provider) => provider switch
    {
        MeetingPageProvider.Feishu => IsFeishuMeeting(view) && view.Bounds.Width >= 420 && view.Bounds.Height > 270,
        MeetingPageProvider.WeCom => view.ClassName.EndsWith("QWindowIcon", StringComparison.Ordinal) &&
            view.Title.Contains("会议", StringComparison.Ordinal) && view.Bounds.Width >= 480 && view.Bounds.Height >= 300,
        MeetingPageProvider.DingTalk => view.ClassName.Contains("QWindowIcon", StringComparison.Ordinal) &&
            IsDingTalkMeetingTitle(view.Title) &&
            view.Bounds.Width >= 360 && view.Bounds.Height >= 220,
        _ => false
    };

    private static bool IsDingTalkMeetingTitle(string title)
    {
        const string suffix = "钉钉会议";
        var text = title.AsSpan().Trim();
        if (!text.EndsWith(suffix, StringComparison.Ordinal)) return false;
        var prefix = text[..^suffix.Length].TrimEnd();
        return prefix.IsEmpty || prefix[^1] is '-' or '–' or '—' or '|' or '｜';
    }

    private static bool IsFeishuMeeting(DingTalkWindowView view) =>
        view.ClassName is "Chrome_WidgetWin_0" or "Chrome_WidgetWin_1" && FeishuMeetingTitle.IsMatch(view.Title);

    // Overlap changes pixels, but does not necessarily stop the meeting's own UIA provider.
    // Never use this weaker check for screenshots.
    internal static bool StillPresent(DingTalkWindowView view)
    {
        if (!TryReadBounds(view.Handle, out var current) || current != view.Bounds) return false;
        GetWindowThreadProcessId(view.Handle, out var process);
        return process == view.ProcessId;
    }

    internal IEnumerable<DingTalkWindowView> MeetingSurfaces(int[] pids) =>
        _topToBottom.Where(v => pids.Contains(v.ProcessId) && v.Bounds.Width >= 60 && v.Bounds.Height >= 18
            && v.ClassName.StartsWith("Qt", StringComparison.Ordinal));

    internal bool IsVisible(DingTalkWindowView target, Rectangle area)
    {
        if (!target.Bounds.Contains(area) || !IsStillVisible(target, area)) return false;
        foreach (var window in _topToBottom)
        {
            if (window.Handle == target.Handle) return true;
            if (!window.Bounds.IntersectsWith(area)) continue;
            if (window.ProcessId == target.ProcessId && (window.Bounds == target.Bounds || IsOwnedBy(window, target.Handle)))
                continue;
            return false;
        }
        return false;
    }

    internal bool IsStillVisible(DingTalkWindowView target, Rectangle area)
    {
        if (!TryReadBounds(target.Handle, out var current) || current != target.Bounds) return false;
        GetWindowThreadProcessId(target.Handle, out var processId);
        if (processId != target.ProcessId) return false;
        foreach (var point in new[] { new Point(area.Left + 2, area.Top + 2), new Point(area.Right - 3, area.Top + 2),
                     new Point(area.Left + 2, area.Bottom - 3), new Point(area.Right - 3, area.Bottom - 3),
                     new Point(area.Left + area.Width / 2, area.Top + area.Height / 2) })
        {
            GetWindowThreadProcessId(WindowFromPoint(new(point.X, point.Y)), out var visibleProcess);
            if (visibleProcess != target.ProcessId) return false;
        }
        return true;
    }

    private static bool IsOwnedBy(DingTalkWindowView window, nint target)
    {
        var owner = window.Owner;
        for (var depth = 0; depth < 6 && owner != nint.Zero; depth++, owner = GetWindow(owner, 4))
            if (owner == target) return true;
        return false;
    }

    private static bool TryReadBounds(nint handle, out Rectangle bounds)
    {
        bounds = default;
        if (!IsWindowVisible(handle) || IsIconic(handle)
            || (ReadCloaked(handle, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
            || ReadFrame(handle, 9, out var frame, Marshal.SizeOf<NativeRect>()) != 0) return false;
        bounds = Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom);
        return bounds.Width > 0 && bounds.Height > 0;
    }

    private static string ReadName(nint handle, bool className)
    {
        var value = new StringBuilder(256);
        _ = className ? GetClassName(handle, value, value.Capacity) : GetWindowText(handle, value, value.Capacity);
        return value.ToString();
    }

    private delegate bool WindowEnumerator(nint handle, nint parameter);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativePoint(int x, int y)
    {
        private readonly int _x = x;
        private readonly int _y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { internal int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowEnumerator callback, nint parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint handle);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint handle);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint handle, uint command);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativePoint point);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint handle, StringBuilder text, int capacity);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint handle, StringBuilder text, int capacity);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int ReadFrame(nint handle, int attribute, out NativeRect value, int size);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int ReadCloaked(nint handle, int attribute, out int value, int size);
}
