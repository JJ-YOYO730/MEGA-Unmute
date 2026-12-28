using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using MeetingAudioAgent.Core.Domain;
using Element = System.Windows.Automation.AutomationElement;

namespace MeetingAudioAgent.App.Capture;

internal sealed partial class MeetingPageSpeakerObserver
{
    private readonly WeComSpeakerSignals? _weCom = provider == MeetingPageProvider.WeCom ? new() : null;
    internal WeComSpeakerSignals? WeComSignals => _weCom;

    private async Task<DingTalkWindowReading> ReadWeComAsync(DingTalkWindowSnapshot snapshot, CancellationToken ct)
    {
        var signals = _weCom!;
        if (snapshot.MeetingProcessCount > 1 || snapshot.HasAmbiguousView) return default;
        var surfaces = new List<(DingTalkWindowView View, Element Root, string Kind)>();
        foreach (var view in snapshot.MeetingSurfaces(_meetingProcesses))
        {
            ct.ThrowIfCancellationRequested();
            var root = Element.FromHandle(view.Handle);
            if (root is null || root.Current.ProcessId != view.ProcessId) continue;
            var kind = WeComSpeakerSignals.Surface(root.Current.AutomationId, root.Current.ClassName);
            if (kind is not null) surfaces.Add((view, root, kind));
        }
        if (surfaces.Count == 0 || surfaces.Count > 8 || surfaces.Select(x => x.View.ProcessId).Distinct().Count() != 1
            || surfaces.Count(x => x.Kind == "main") > 1 || surfaces.Count(x => x.Kind == "float") > 1) return default;
        var primary = surfaces.OrderBy(x => x.Kind switch { "main" => 0, "float" => 1, "share" => 2, _ => 3 }).First();
        if (primary.Kind == "members") return default;
        var observed = new WeComObservation();
        var start = TimeProvider.System.GetTimestamp();
        foreach (var (view, root, kind) in surfaces)
        {
            signals.Read(root, view, kind, observed, ct);
            if (observed.Invalid) return default;
        }
        var time = TimeProvider.System.GetTimestamp();
        if (TimeProvider.System.GetElapsedTime(start, time).TotalMilliseconds > 680
            || surfaces.Any(x => !DingTalkWindowSnapshot.StillPresent(x.View))) return default;
        var main = primary.View;
        var trustedSurface = primary.Kind switch
        {
            "main" => snapshot.Main?.Handle == main.Handle && primary.Root.Current.AutomationId == "WeWorkMeetingWindow",
            "float" => snapshot.Floating?.Handle == main.Handle && primary.Root.Current.AutomationId == "FloatSpeakingWnd",
            _ => false
        };
        var reading = observed.Resolve(main, time, surfaces.Count == 1 &&
            snapshot.IsVisible(main, Rectangle.Inflate(main.Bounds, -4, -4)), trustedSurface);
        if (reading.Available || observed.HasEvidence || !trustedSurface || primary.Kind != "main" || surfaces.Count > 1
            || !snapshot.IsVisible(main, Rectangle.Inflate(main.Bounds, -4, -4))) return reading;
        // The pixel fallback still requires an unobscured screen before and after OCR.
        var ocr = await ReadWeComOcrAsync(snapshot, main, ct).ConfigureAwait(false);
        return snapshot.IsStillVisible(main, Rectangle.Inflate(main.Bounds, -4, -4)) ? ocr : default;
    }
}

// All candidates for one frame are resolved together, including floating and shared-screen views.
internal sealed class WeComObservation
{
    private readonly List<(DingTalkWindowReading Reading, bool Explicit)> _items = [];
    internal bool Sharing { get; set; }
    internal bool Invalid { get; set; }
    internal bool HasEvidence => Invalid || Sharing || _items.Count != 0;

    internal void Add(string raw, bool field = false, bool verified = false)
    {
        if (DingTalkSpeakerAlignment.IsWeComShareText(raw)) { Sharing = true; return; }
        bool marker = MeetingSpeakerLabel.HasSpeakingMarker(raw);
        if (!marker && !field) return;
        var reading = field ? MeetingPageSpeakerObserver.WeComField(default, raw, 0)
            : MeetingPageSpeakerObserver.WeComSpeakingStatus(default, raw, 0);
        if (!reading.Available) { Invalid = true; return; }
        _items.Add((reading with { ReliableName = reading.ReliableName && verified }, marker));
    }

    internal static bool IsMarkerOnly(string text) => text.TrimEnd(':', '：', ' ') is
        "正在讲话" or "正在说话" or "正在发言" or "讲话中" or "发言中" or "说话中";

    internal void AddNameWithStatus(string raw, string status, string help)
    {
        if (DingTalkSpeakerAlignment.IsWeComShareText(raw) || DingTalkSpeakerAlignment.IsWeComShareText(status)
            || DingTalkSpeakerAlignment.IsWeComShareText(help)) { Sharing = true; return; }
        if (string.IsNullOrWhiteSpace(raw) || status is "已静音" or "静音中" or "未发言"
            || help is "已静音" or "静音中" or "未发言") { Invalid = true; return; }
        if (MeetingSpeakerLabel.HasSpeakingMarker(raw)) Add(raw);
        else if (MeetingSpeakerLabel.CleanTileName(raw, fromOcr: false) is not null) Add("正在讲话：" + raw);
        else Invalid = true;
        if (MeetingSpeakerLabel.HasSpeakingMarker(status) && !IsMarkerOnly(status)) Add(status);
        if (MeetingSpeakerLabel.HasSpeakingMarker(help) && !IsMarkerOnly(help)) Add(help);
    }

    internal void AddRow(IReadOnlyCollection<string> names, bool speaking, bool muted)
    {
        if (!speaking) return;
        if (muted || names.Count != 1) { Invalid = true; return; }
        Add("正在讲话：" + names.Single());
    }

    internal DingTalkWindowReading Resolve(DingTalkWindowView view, long time, bool uncovered, bool trustedSurface = false)
    {
        if (Invalid) return default;
        var items = _items.Where(x => x.Explicit || !Sharing && uncovered).ToArray();
        if (items.Length == 0 || items.Any(x => x.Reading.Name != items[0].Reading.Name ||
            x.Reading.LaneHint != items[0].Reading.LaneHint)) return default;
        // New or occluded control paths can annotate a turn but do not certify a voice for enrolment.
        var best = items.OrderByDescending(x => x.Reading.ReliableName).First().Reading;
        return best with { ViewHandle = view.Handle, FrameTimestamp = time,
            ReliableName = best.ReliableName && trustedSurface && uncovered && !Sharing };
    }
}

internal sealed class WeComSpeakerSignals
{
    private readonly SemaphoreSlim _pulse = new(0, 1);
    private readonly Dictionary<string, Element> _tracked = new();
    private readonly HashSet<string> _current = new();
    private static readonly Regex Excluded = new("chat|message|caption|translation|transcript|document|whiteboard|webview|subtitle|history|richtext|editor|searchbox|notice|browser|comment", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Speakers = new("Speaking|ActiveSpeaker|Talker|Talking|SpeakerTips|SpeakerName|SpeakName|MemberStatus|VoiceStatus|AudioStatus|VoiceLevel|AudioLevel|MicIcon|VoiceWave|AudioWave", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Rows = new("Member(Item|Cell)|Participant(Item|Cell)|Video(Tile|Item|Cell)|Attendee(View|Cell)|User(Tile|Item)|MemberTile|SpeakerTile|GalleryItem|AvatarItem", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Share = new("ScreenShareView|ShareScreenView|ShareToolbar|ShareBar|ShareView|SharingView|ShareContent|ShareWindow|ScreenSharing|ShareFloat|ShareTitle|SharingLabel", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NameField = new("^(user_name_|UserName|MemberName|UserNameLabel|user_name_label|nick_name_|NameLabel|name_label_|DisplayName|UserNameText|NickNameLabel|ParticipantName)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsStandaloneField(string kind, string id, bool insideRow) =>
        kind == "float" && id == "user_name_" && !insideRow;

    internal static string? Surface(string id, string cls)
    {
        if (Excluded.IsMatch(id + "|" + cls)) return null;
        if (id == "WeWorkMeetingWindow" || cls == "QtView::WeWorkMeetingWindow") return "main";
        if (id == "FloatSpeakingWnd" || cls == "QtView::FloatSpeakingWnd") return "float";
        if (Share.IsMatch(id + "|" + cls)) return "share";
        return id is "MeetingMemberPanel" or "MemberListWindow" or "ParticipantsWnd" or "MemberManageWindow"
            || cls is "QtView::MeetingMemberPanel" or "QtView::MemberListWindow" or "QtView::ParticipantsWnd" ? "members" : null;
    }

    internal async Task<bool> WaitAsync(CancellationToken token)
    {
        // Providers may omit UIA notifications. Keep the 200 ms poll and coalesce event bursts.
        if (await _pulse.WaitAsync(200, token).ConfigureAwait(false))
            await Task.Delay(60, token).ConfigureAwait(false);
        return true;
    }

    private void Changed(object sender, AutomationPropertyChangedEventArgs args)
    {
        try { _pulse.Release(); } catch (SemaphoreFullException) { }
    }

    private void Watch(Element element)
    {
        try
        {
            var id = string.Join(".", element.GetRuntimeId());
            _current.Add(id);
            if (_tracked.Count >= 16 || _tracked.ContainsKey(id)) return;
            Automation.AddAutomationPropertyChangedEventHandler(element, TreeScope.Element, Changed,
                Element.NameProperty, Element.ItemStatusProperty, Element.HelpTextProperty, Element.IsOffscreenProperty);
            _tracked.Add(id, element);
        }
        catch (Exception e) when (e is COMException or InvalidOperationException or ElementNotAvailableException or NotSupportedException) { }
    }

    internal void BeginFrame() => _current.Clear();
    internal void Reset()
    {
        BeginFrame();
        EndFrame();
    }

    internal void EndFrame()
    {
        foreach (var id in _tracked.Keys.Where(id => !_current.Contains(id)).ToArray())
        {
            var control = _tracked[id];
            _tracked.Remove(id);
            try { Automation.RemoveAutomationPropertyChangedEventHandler(control, Changed); }
            catch (Exception e) when (e is COMException or InvalidOperationException or ElementNotAvailableException or ArgumentException or NotSupportedException) { }
        }

    }

    private sealed class Row
    {
        internal readonly HashSet<string> Names = new(StringComparer.Ordinal);
        internal bool Active, Muted;
    }


    internal void Read(Element root, DingTalkWindowView view, string kind, WeComObservation frame, CancellationToken ct)
    {
        var cache = new CacheRequest { TreeScope = TreeScope.Subtree, TreeFilter = Automation.RawViewCondition };
        foreach (var property in new[] { Element.AutomationIdProperty, Element.ClassNameProperty, Element.IsOffscreenProperty,
            Element.ProcessIdProperty, Element.ControlTypeProperty, Element.BoundingRectangleProperty }) cache.Add(property);
        var rows = new List<Row>();
        var budget = 2600;
        var reads = 80;
        frame.Sharing |= kind == "share" || DingTalkSpeakerAlignment.IsWeComShareText(view.Title);
        Visit(root.GetUpdatedCache(cache), 0, null, false);
        foreach (var row in rows) frame.AddRow(row.Names, row.Active, row.Muted);

        void Visit(Element parent, int depth, Row? row, bool panel)
        {
            if (depth > 48) { frame.Invalid = true; return; }
            if (parent.CachedChildren is not { } children) return;
            foreach (Element element in children)
            {
                ct.ThrowIfCancellationRequested();
                if (--budget < 0) { frame.Invalid = true; return; }
                var info = element.Cached;
                var cls = info.ClassName ?? "";
                var id = info.AutomationId ?? "";
                if (info.ProcessId != view.ProcessId || Excluded.IsMatch(id + "|" + cls)
                    || info.ControlType == ControlType.Edit || info.ControlType == ControlType.Document
                    || info.ControlType == ControlType.Menu) continue;
                var leaf = id[(id.LastIndexOf('.') + 1)..];
                var tag = leaf + " " + cls;
                var next = row;
                var isRow = Rows.IsMatch(tag) || kind == "members" && info.ControlType == ControlType.ListItem;
                if (isRow) rows.Add(next = new());
                var dedicated = panel || cls == "QtView::PureAudioSpeakingMembersTipsExtensionWidget";
                var bounds = info.BoundingRectangle;
                if (!info.IsOffscreen && !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0
                    && bounds.Right > view.Bounds.Left && bounds.Left < view.Bounds.Right
                    && bounds.Bottom > view.Bounds.Top && bounds.Top < view.Bounds.Bottom)
                {
                    bool title = Share.IsMatch(tag), field = IsStandaloneField(kind, id, next is not null);
                    bool name = next is not null && NameField.IsMatch(leaf);
                    bool status = Speakers.IsMatch(tag) || dedicated && info.ControlType == ControlType.Text;
                    if (title) frame.Sharing = true;
                    if (field || name || status || isRow)
                    {
                        if (--reads < 0) { frame.Invalid = true; return; }
                        if (field || status) Watch(element);
                        var current = element.Current;
                        if (current.ProcessId != view.ProcessId || current.IsOffscreen) continue;
                        var raw = current.Name?.Trim() ?? "";
                        var state = current.ItemStatus?.Trim() ?? "";
                        var help = current.HelpText?.Trim() ?? "";
                        var paired = next is null && (field || leaf == "SpeakingMembersStatic"
                            || NameField.IsMatch(leaf)) && (WeComObservation.IsMarkerOnly(state) || WeComObservation.IsMarkerOnly(help));
                        if (paired) frame.AddNameWithStatus(raw, state, help);
                        else if (DingTalkSpeakerAlignment.IsWeComShareText(raw)) frame.Sharing = true;
                        else if (field) frame.Add(raw, field: true, verified: true);
                        else if (name && !MeetingSpeakerLabel.HasSpeakingMarker(raw))
                        {
                            if (MeetingSpeakerLabel.CleanTileName(raw, fromOcr: false) is not null) next!.Names.Add(raw);
                        }
                        else Check(raw, dedicated && MeetingPageSpeakerObserver.IsWeComSpeakingField(cls, id));
                        if (!paired)
                        {
                            Check(state, false);
                            Check(help, false);
                        }
                    }
                }
                Visit(element, depth + 1, next, dedicated);

                void Check(string text, bool trusted)
                {
                    if (text.Length == 0 || text.Length > 110) return;
                    if (DingTalkSpeakerAlignment.IsWeComShareText(text)) { frame.Sharing = true; return; }
                    if (text is "已静音" or "静音中" or "未发言")
                    {
                        if (next is not null) next.Muted = true;
                        else if (IsStandaloneField(kind, id, false) || leaf == "SpeakingMembersStatic") frame.Invalid = true;
                        return;
                    }
                    if (!MeetingSpeakerLabel.HasSpeakingMarker(text)) return;
                    if (next is not null && WeComObservation.IsMarkerOnly(text))
                        next.Active = true;
                    else frame.Add(text, verified: trusted);
                }
            }
        }
    }
}
