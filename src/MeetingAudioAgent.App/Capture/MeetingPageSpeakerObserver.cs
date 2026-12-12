using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Capture;

/// <summary>Reads the visible meeting surface belonging to the selected audio session.</summary>
internal sealed class MeetingPageSpeakerObserver(MeetingPageProvider provider)
{
    private static readonly Condition TextField = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text);
    private static readonly Condition WeComName = new PropertyCondition(AutomationElement.AutomationIdProperty, "user_name_");
    private static readonly Condition WeComSpeakingPanel = new PropertyCondition(AutomationElement.ClassNameProperty,
        "QtView::PureAudioSpeakingMembersTipsExtensionWidget");
    private static readonly Condition FeishuMini = new PropertyCondition(AutomationElement.ClassNameProperty, "MiniDialogContentView");
    private static readonly Condition FeishuStatus = new PropertyCondition(AutomationElement.ClassNameProperty, "VCBaseViewT<views::View>");
    private const string FeishuLabelClass = "VCBaseViewT<views::Label>";
    private static readonly Condition FeishuTile = new PropertyCondition(AutomationElement.ClassNameProperty, "VCAttendeeView");
    private readonly DingTalkSpeakerObserver _pixels = new();
    private readonly Dictionary<string, AudioChannel?> _seen = new(StringComparer.Ordinal);
    private int _audioProcessId;
    private int[] _meetingProcesses = [];
    private long _lastResolve;
    private long? _lastVisible;

    internal async Task<DingTalkWindowReading> ReadAsync(int audioProcessId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (audioProcessId <= 0 || provider is not (MeetingPageProvider.WeCom or MeetingPageProvider.Feishu)) return default;
        try
        {
            var now = TimeProvider.System.GetTimestamp();
            if (_audioProcessId != audioProcessId) _seen.Clear();
            if (_audioProcessId != audioProcessId || TimeProvider.System.GetElapsedTime(_lastResolve, now) >= TimeSpan.FromSeconds(1))
            {
                _audioProcessId = audioProcessId;
                _lastResolve = now;
                _meetingProcesses = FindMeetingProcesses(audioProcessId, provider);
            }
            if (_meetingProcesses.Length == 0) return default;
            var snapshot = DingTalkWindowSnapshot.Collect(_meetingProcesses, provider);
            // A visible small window over a visible main window is a layout transition, not speaker evidence.
            if (snapshot.MeetingProcessCount != 1 || snapshot.HasAmbiguousView) return default;
            var view = snapshot.Floating ?? snapshot.Main;
            if (view is not { } target || snapshot.Floating.HasValue && snapshot.Main.HasValue) return default;
            if (!snapshot.IsVisible(target, Rectangle.Inflate(target.Bounds, -4, -4))) return default;
            var root = AutomationElement.FromHandle(target.Handle);
            if (root is null || root.Current.ProcessId != target.ProcessId) return default;
            if (_lastVisible is { } last && TimeProvider.System.GetElapsedTime(last, now) >= TimeSpan.FromSeconds(5))
                _seen.Clear();
            _lastVisible = now;

            var result = snapshot.Floating.HasValue
                ? ReadFloating(root, target)
                : provider == MeetingPageProvider.WeCom
                    ? await ReadWeComMainAsync(snapshot, root, target, ct).ConfigureAwait(false)
                    : await ReadFeishuMainAsync(snapshot, root, target, ct).ConfigureAwait(false);
            if (result.Available && !snapshot.IsStillVisible(target, Rectangle.Inflate(target.Bounds, -4, -4)))
                return default;
            if (result.ReliableName && result.Name is { } exact && _seen.Count < 256)
            {
                if (_seen.TryGetValue(exact, out var lane) && lane.HasValue && result.LaneHint.HasValue && lane != result.LaneHint)
                    return default;
                _seen[exact] = result.LaneHint ?? _seen.GetValueOrDefault(exact);
            }
            return result;
        }
        catch (Exception error) when (error is COMException or Win32Exception or InvalidOperationException or ArgumentException
            or ExternalException or NotSupportedException or UnauthorizedAccessException or ElementNotAvailableException or IOException)
        {
            return default;
        }
    }

    private DingTalkWindowReading ReadFloating(AutomationElement root, DingTalkWindowView view)
    {
        AutomationElement container;
        if (provider == MeetingPageProvider.WeCom)
        {
            if (!string.Equals(root.Current.AutomationId, "FloatSpeakingWnd", StringComparison.OrdinalIgnoreCase)) return default;
            var fields = Visible(root, WeComName, view.ProcessId);
            if (fields.Length > 1) return default;
            if (fields is [var nameField])
                return WeComField(view, nameField.Current.Name, TimeProvider.System.GetTimestamp());
            container = root;
        }
        else
        {
            var containers = Visible(root, FeishuMini, view.ProcessId);
            if (containers is not [var mini]) return default;
            container = mini;
            var rows = Visible(container, FeishuStatus, view.ProcessId);
            var direct = rows.Select(row => row.Current.Name).Where(MeetingSpeakerLabel.HasSpeakingMarker).Take(2).ToArray();
            var split = ReadFeishuLabelRow(view, rows);
            if (direct.Length > 0)
            {
                var single = FloatingStatus(view, direct, TimeProvider.System.GetTimestamp(), trustedFeishuField: true);
                if (split is { } other && (!other.Available || other.Name != single.Name || other.LaneHint != single.LaneHint))
                    return default;
                return single;
            }
            if (split.HasValue) return split.Value;
        }

        // A renamed child control may still expose a complete speaking status. Restrict the
        // fallback to the verified mini container and never use it for speaker enrolment.
        var statuses = ReadStatusFields(container, TextField, view.ProcessId);
        return FloatingStatus(view, statuses, TimeProvider.System.GetTimestamp(), trustedFeishuField: false);
    }

    private static string[] ReadStatusFields(AutomationElement container, Condition condition, int processId) =>
        Visible(container, condition, processId).Select(element => element.Current.Name)
            .Where(MeetingSpeakerLabel.HasSpeakingMarker).Take(2).ToArray();

    // Feishu 7.75 exposes the speaking marker and person as two sibling text labels.
    // A visible marker alone is an empty state. Never search other rows for a name.
    private static DingTalkWindowReading? ReadFeishuLabelRow(DingTalkWindowView view, AutomationElement[] rows)
    {
        DingTalkWindowReading? result = null;
        foreach (var row in rows)
        {
            var fields = row.FindAll(TreeScope.Children, TextField).Cast<AutomationElement>()
                .Select(element => element.Current)
                .Where(field => field.ProcessId == view.ProcessId && !field.IsOffscreen &&
                    !field.BoundingRectangle.IsEmpty && !string.IsNullOrWhiteSpace(field.Name)).ToArray();
            if (!fields.Any(field => field.ClassName == FeishuLabelClass &&
                    MeetingSpeakerLabel.HasSpeakingMarker(field.Name))) continue;
            if (result.HasValue || fields.Any(field => field.ClassName != FeishuLabelClass))
                return default(DingTalkWindowReading);
            var labels = fields.Select(field =>
            {
                var b = field.BoundingRectangle;
                return new MeetingLabelLine(field.Name, new((float)b.X, (float)b.Y, (float)b.Width, (float)b.Height));
            }).ToArray();
            result = FeishuLabelRow(view, labels, TimeProvider.System.GetTimestamp());
        }
        return result;
    }

    internal static DingTalkWindowReading FeishuLabelRow(DingTalkWindowView view, MeetingLabelLine[] labels, long time)
    {
        if (labels is [var single])
            return FloatingStatus(view, [single.Text], time, trustedFeishuField: true);
        if (labels.Length != 2) return default;
        var (marker, person) = labels[0].Bounds.Left <= labels[1].Bounds.Left
            ? (labels[0], labels[1]) : (labels[1], labels[0]);
        var a = marker.Bounds;
        var b = person.Bounds;
        var height = Math.Min(a.Height, b.Height);
        if (a.IsEmpty || b.IsEmpty || !MeetingSpeakerLabel.FromControl(marker.Text).ExplicitEmpty ||
            Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top) < height * .75f ||
            b.Left < a.Right - 2 || b.Left - a.Right > height ||
            string.IsNullOrWhiteSpace(person.Text) || MeetingSpeakerLabel.HasSpeakingMarker(person.Text)) return default;
        return FloatingStatus(view, [marker.Text.TrimEnd() + person.Text.Trim()], time, trustedFeishuField: true);
    }

    internal static DingTalkWindowReading WeComField(DingTalkWindowView view, string raw, long time)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Empty(view, time);
        var status = MeetingSpeakerLabel.FromControl(raw);
        if (status.ExplicitEmpty) return Empty(view, time);
        var name = status.HasStatus ? status.Name : MeetingSpeakerLabel.CleanTileName(raw, fromOcr: false);
        return name is null ? default : Reading(view, time, name, reliable: true, status.Self ? AudioChannel.Microphone : null);
    }

    internal static DingTalkWindowReading FloatingStatus(DingTalkWindowView view, string[] statuses,
        long time, bool trustedFeishuField)
    {
        if (statuses is not [var status] || !TrySpeakingName(status, out var name, out var self)) return default;
        if (name is null) return Empty(view, time);
        if (!trustedFeishuField) return Reading(view, time, name, reliable: false);
        return Reading(view, time, name, reliable: true, self ? AudioChannel.Microphone : AudioChannel.Computer);
    }

    private async Task<DingTalkWindowReading> ReadWeComMainAsync(DingTalkWindowSnapshot snapshot,
        AutomationElement root, DingTalkWindowView view, CancellationToken ct)
    {
        if (!string.Equals(root.Current.AutomationId, "WeWorkMeetingWindow", StringComparison.OrdinalIgnoreCase))
            return default;
        var panels = Visible(root, WeComSpeakingPanel, view.ProcessId);
        if (panels.Length > 1) return default;
        if (panels is [var panel])
        {
            var fields = Visible(panel, TextField, view.ProcessId)
                .Where(element => IsWeComSpeakingField(element.Current.ClassName, element.Current.AutomationId)).Take(2).ToArray();
            if (fields.Length > 1) return default;
            if (fields is [var field])
            {
                if (!panel.Current.BoundingRectangle.Contains(field.Current.BoundingRectangle)) return default;
                var text = field.Current.Name;
                return WeComSpeakingStatus(view, text, TimeProvider.System.GetTimestamp());
            }
        }

        var usual = WeComStatusArea(view.Bounds);
        var region = WeComStatusArea(view.Bounds, expanded: true);
        if (!snapshot.IsVisible(view, region)) region = usual;
        using var image = DingTalkSpeakerObserver.Capture(snapshot, view, region, out var time);
        if (image is null) return default;
        usual.Offset(-region.Left, -region.Top);
        var (first, second) = await _pixels.ReadCaptionsAsync(image, usual, 2, ct, checkShortNames: true).ConfigureAwait(false);
        return WeComCaption(view, first, second, _seen.Keys, time);
    }

    internal static bool IsWeComSpeakingField(string className, string id) =>
        className == "QFLabel" && id.StartsWith("WeWorkMeetingWindow.", StringComparison.Ordinal) &&
        id.EndsWith(".SpeakingTipsContainer.PureAudioWidget.SpeakingMembersStatic", StringComparison.Ordinal);

    internal static DingTalkWindowReading WeComSpeakingStatus(DingTalkWindowView view, string raw, long time)
    {
        // QFLabel terminates even a single speaker with "; ". An interior separator still
        // denotes a list. Never strip separators from arbitrary labels or OCR text.
        var text = raw.TrimEnd();
        var terminated = text.EndsWith(';') || text.EndsWith('；');
        if (terminated) text = text[..^1].TrimEnd();
        if (text.IndexOfAny([';', '；']) >= 0) return default;
        var status = MeetingSpeakerLabel.FromControl(text);
        if (status.ExplicitEmpty && !terminated) return Empty(view, time);
        return status.Name is { } name
            ? Reading(view, time, name, reliable: true, status.Self ? AudioChannel.Microphone : null)
            : default;
    }

    internal static DingTalkWindowReading WeComCaption(DingTalkWindowView view, MeetingSpeakerLabel first,
        MeetingSpeakerLabel second, IReadOnlyCollection<string> seen, long time)
    {
        if (first.ExplicitEmpty && second.ExplicitEmpty) return Empty(view, time);
        if (first.NeedsStatusConfirmation || second.NeedsStatusConfirmation)
        {
            var verified = MeetingSpeakerLabel.Resolve(first, second, time);
            return verified.Name is null ? default : verified with { ViewHandle = view.Handle };
        }
        var name = ConfirmOcr(first.Name, second.Name, seen, requireKnown: false);
        if (name is null || first.Incomplete || second.Incomplete || first.Ambiguous || second.Ambiguous ||
            first.Self != second.Self) return default;
        return Reading(view, time, name, reliable: false, first.Self ? AudioChannel.Microphone : null) with
        {
            NameEvidence = first.Name != second.Name ? MeetingNameEvidence.None
                : seen.Contains(name) ? MeetingNameEvidence.OcrWithDirectName : MeetingNameEvidence.CaptionOcr
        };
    }

    internal static Rectangle WeComStatusArea(Rectangle bounds, bool expanded = false)
    {
        var left = expanded ? 18 : 29;
        var right = expanded ? 83 : 72;
        var top = expanded ? 75 : 107;
        var bottom = expanded ? 220 : 183;
        return Rectangle.FromLTRB(bounds.Left + bounds.Width * left / 100, bounds.Top + bounds.Height * top / 1000,
            bounds.Left + bounds.Width * right / 100, bounds.Top + bounds.Height * bottom / 1000);
    }

    private async Task<DingTalkWindowReading> ReadFeishuMainAsync(DingTalkWindowSnapshot snapshot,
        AutomationElement root, DingTalkWindowView view, CancellationToken ct)
    {
        var area = Rectangle.Inflate(view.Bounds, -5, -6);
        using var image = DingTalkSpeakerObserver.Capture(snapshot, view, area, out var time);
        if (image is null) return default;
        var finding = DingTalkWindowGreenBorder.Find(image, roundedCorners: true);
        if (finding.Bounds is not { } tile) return finding.Ambiguous ? default : Empty(view, time);
        var screenTile = tile;
        screenTile.Offset(area.Location);
        var accessibleName = ReadFeishuTileName(root, view, screenTile, out var ambiguous);
        if (ambiguous) return default;
        if (accessibleName is not null)
            return Reading(view, time, accessibleName, reliable: true, _seen.GetValueOrDefault(accessibleName));

        // In the normal large window the remote tile may not expose its name to accessibility.
        // An approximate image reading must identify one exact name already seen in this recording.
        if (_seen.Count == 0) return default;
        var label = Rectangle.FromLTRB(tile.Left + 3, tile.Bottom - Math.Clamp(tile.Height / 5, 18, 44),
            tile.Left + Math.Min(tile.Width - 2, Math.Max(120, tile.Width * 3 / 5)), tile.Bottom - 2);
        if (label.Width <= 0 || label.Height <= 0 || !new Rectangle(Point.Empty, image.Size).Contains(label)) return default;
        using var crop = image.Clone(label, PixelFormat.Format32bppRgb);
        var (match, exact) = await ReadFeishuLabelAsync(crop, _seen.Keys, ct).ConfigureAwait(false);
        return match is null ? default : Reading(view, time, match, reliable: false, _seen.GetValueOrDefault(match)) with
        {
            NameEvidence = exact ? MeetingNameEvidence.OcrWithDirectName : MeetingNameEvidence.None
        };
    }

    private async Task<(string? Name, bool Exact)> ReadFeishuLabelAsync(Bitmap crop, IReadOnlyCollection<string> seen, CancellationToken ct)
    {
        var scale = DingTalkSpeakerObserver.FirstOcrScale(crop, 2);
        var first = await ReadFeishuOcrAsync(crop, scale, ct).ConfigureAwait(false);
        if (first.Ambiguous) return default;
        var second = await ReadFeishuOcrAsync(crop, scale + 1, ct).ConfigureAwait(false);
        var match = ConfirmFeishuOcr(first, second, seen);
        return (match, match is not null && first.Name == second.Name);
    }

    private async Task<MeetingSpeakerLabel> ReadFeishuOcrAsync(Bitmap crop, int scale, CancellationToken ct)
    {
        var ocr = await _pixels.ReadAvailableTextAsync(crop, ct, scale).ConfigureAwait(false);
        if (ocr is null) return new(null, Incomplete: true);
        if (ocr.Lines.Count == 0) return default;
        var labels = ocr.Lines.Select(line => MeetingSpeakerLabel.CleanTileName(line.Text.Trim(' ', '。', ';', '；', '，')))
            .Distinct(StringComparer.Ordinal).ToArray();
        return labels is [string name] ? new(name) : new(null, Ambiguous: true);
    }

    internal static string? ConfirmFeishuOcr(MeetingSpeakerLabel first, MeetingSpeakerLabel second,
        IReadOnlyCollection<string> seen)
    {
        if (first.Ambiguous || second.Ambiguous || first.Incomplete || second.Incomplete) return null;
        // No glyphs at one scale is common on small tiles. The other scale still needs
        // an exact name from this meeting, never a one-character approximation.
        if (first.Name is null || second.Name is null)
            return (first.Name ?? second.Name) is { } only && seen.Contains(only) ? only : null;
        return ConfirmOcr(first.Name, second.Name, seen, requireKnown: true);
    }

    private static string? ReadFeishuTileName(AutomationElement root, DingTalkWindowView view, Rectangle tile, out bool ambiguous)
    {
        ambiguous = false;
        var window = root.Current.BoundingRectangle;
        if (window.IsEmpty || window.Width <= 0 || window.Height <= 0) return null;
        var candidates = Visible(root, FeishuTile, view.ProcessId).Select(element => element.Current)
            .Where(item =>
            {
                var bounds = item.BoundingRectangle;
                // Compare using window-relative units because UI Automation may report a different DPI scale.
                var actual = RectangleF.FromLTRB(
                    view.Bounds.Left + (float)((bounds.Left - window.Left) * view.Bounds.Width / window.Width),
                    view.Bounds.Top + (float)((bounds.Top - window.Top) * view.Bounds.Height / window.Height),
                    view.Bounds.Left + (float)((bounds.Right - window.Left) * view.Bounds.Width / window.Width),
                    view.Bounds.Top + (float)((bounds.Bottom - window.Top) * view.Bounds.Height / window.Height));
                var intersection = RectangleF.Intersect(actual, tile);
                var overlap = intersection.Width * intersection.Height;
                return overlap >= 0.70 * tile.Width * tile.Height && overlap >= 0.70 * actual.Width * actual.Height;
            })
            .Select(item => MeetingSpeakerLabel.CleanTileName(item.Name, fromOcr: false))
            .Where(name => name is not null).Distinct(StringComparer.Ordinal)
            .ToArray();
        ambiguous = candidates.Length > 1;
        return candidates is [var name] ? name : null;
    }

    private static AutomationElement[] Visible(AutomationElement parent, Condition condition, int pid) =>
        parent.FindAll(TreeScope.Descendants, condition).Cast<AutomationElement>()
            .Where(element =>
            {
                var current = element.Current;
                var bounds = current.BoundingRectangle;
                return current.ProcessId == pid && !current.IsOffscreen && !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0;
            }).ToArray();

    internal static bool TrySpeakingName(string label, out string? name, out bool self)
    {
        var status = MeetingSpeakerLabel.FromControl(label);
        name = status.Name;
        self = status.Self;
        return status.ExplicitEmpty || name is not null;
    }

    internal static string? ConfirmOcr(string? first, string? second, IReadOnlyCollection<string> seen, bool requireKnown)
    {
        if (first is null || second is null) return null;
        // Do not "correct" a consistent new WeCom name to a similar person seen earlier.
        if (first == second) return !requireKnown || seen.Contains(first) ? first : null;
        // A fuzzy match alone cannot establish a speaker. One scale must match a direct
        // name exactly, and the other must resolve uniquely to that very same name.
        if (!seen.Contains(first) && !seen.Contains(second)) return null;
        var known = ResolveSeenName(first, seen);
        return known is not null && known == ResolveSeenName(second, seen) ? known : null;
    }

    internal static string? ResolveSeenName(string? name, IEnumerable<string> seen)
    {
        if (name is null) return null;
        var candidates = seen.Distinct(StringComparer.Ordinal).ToArray();
        if (candidates.Contains(name, StringComparer.Ordinal)) return name;
        if (name.Length < 4) return null;
        var near = candidates.Where(person => person.Length == name.Length &&
            person.Zip(name, (left, right) => left != right).Count(different => different) == 1).ToArray();
        return near is [var match] ? match : null;
    }

    private static DingTalkWindowReading Empty(DingTalkWindowView view, long time) =>
        new(true, null, time) { ViewHandle = view.Handle };

    private static DingTalkWindowReading Reading(DingTalkWindowView view, long time, string name,
        bool reliable, AudioChannel? lane = null) =>
        new(true, name, time) { ViewHandle = view.Handle, ReliableName = reliable, LaneHint = lane };

    private static int[] FindMeetingProcesses(int audioProcessId, MeetingPageProvider provider)
    {
        using var source = Process.GetProcessById(audioProcessId);
        var path = source.MainModule?.FileName;
        if (path is null || !Path.IsPathFullyQualified(path)) return [];
        var session = source.SessionId;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var weComRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "WXWork") + Path.DirectorySeparatorChar;
        var fromExecutable = provider == MeetingPageProvider.Feishu
            ? WindowsMeetingMute.IsTrustedFeishuExecutable(path, local)
            : path.StartsWith(weComRoot, StringComparison.OrdinalIgnoreCase) &&
                (path.EndsWith(@"\WeMeet\wwmapp.exe", StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(path).Equals("WXWork.exe", StringComparison.OrdinalIgnoreCase));
        if (!fromExecutable) return [];

        var candidates = Process.GetProcessesByName(provider == MeetingPageProvider.Feishu ? "Feishu" : "wwmapp");
        try
        {
            return candidates.Where(candidate => Matches(candidate, path, session, provider, weComRoot))
                .Select(candidate => candidate.Id).ToArray();
        }
        finally
        {
            foreach (var candidate in candidates) candidate.Dispose();
        }
    }

    private static bool Matches(Process candidate, string path, int session, MeetingPageProvider provider, string weComRoot)
    {
        try
        {
            var executable = candidate.MainModule?.FileName;
            if (candidate.SessionId != session || executable is null) return false;
            if (provider == MeetingPageProvider.Feishu || path.EndsWith(@"\WeMeet\wwmapp.exe", StringComparison.OrdinalIgnoreCase))
                return string.Equals(executable, path, StringComparison.OrdinalIgnoreCase);
            return executable.StartsWith(weComRoot, StringComparison.OrdinalIgnoreCase) &&
                executable.EndsWith(@"\WeMeet\wwmapp.exe", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }
}
