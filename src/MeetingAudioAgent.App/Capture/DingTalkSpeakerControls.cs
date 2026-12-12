using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Capture;

internal static class DingTalkSpeakerControls
{
    private static readonly Condition MiniOverlay = new PropertyCondition(AutomationElement.ClassNameProperty, "qui::MvpLiteOverlayView");
    private static readonly Condition MiniField = new PropertyCondition(AutomationElement.AutomationIdProperty, "MvpLiteOverlayView.labelSpeakTips");

    // Null means this version did not expose the expected control. An invalid reading is
    // different: don't let OCR override an ambiguous status or a known empty field.
    internal static DingTalkWindowReading? ReadMini(DingTalkWindowView view)
    {
        try
        {
            var root = AutomationElement.FromHandle(view.Handle);
            if (root is null || root.Current.ProcessId != view.ProcessId || root.Current.ClassName != "QDialog") return null;
            var overlays = Visible(root, MiniOverlay, view.ProcessId);
            if (overlays.Length == 0) return null;
            if (overlays.Length != 1) return default(DingTalkWindowReading);
            var fields = Visible(root, MiniField, view.ProcessId);
            if (fields.Length == 0) return null;
            if (fields.Length != 1) return default(DingTalkWindowReading);
            var field = fields[0].Current;
            if (field.ControlType != ControlType.Text || field.ClassName != "QLabel" ||
                !root.Current.BoundingRectangle.Contains(field.BoundingRectangle) ||
                !overlays[0].Current.BoundingRectangle.Contains(field.BoundingRectangle)) return default(DingTalkWindowReading);
            var text = field.Name;
            return ParseMini(view, text, TimeProvider.System.GetTimestamp());
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static AutomationElement[] Visible(AutomationElement parent, Condition condition, int pid) =>
        parent.FindAll(TreeScope.Descendants, condition).Cast<AutomationElement>()
            .Where(el => el.Current.ProcessId == pid && !el.Current.IsOffscreen && !el.Current.BoundingRectangle.IsEmpty)
            .Take(2).ToArray();

    internal static DingTalkWindowReading ParseMini(DingTalkWindowView view, string text, long timestamp)
    {
        if (string.IsNullOrWhiteSpace(text)) return new(true, null, timestamp) { ViewHandle = view.Handle };
        var label = MeetingSpeakerLabel.FromControl(text);
        if (label.ExplicitEmpty) return new(true, null, timestamp) { ViewHandle = view.Handle };
        if (label.Name is null) return default;
        return new(true, label.Name, timestamp)
        {
            ViewHandle = view.Handle, ReliableName = true, LaneHint = label.Self ? AudioChannel.Microphone : null
        };
    }

    // The large view and a thumbnail can carry the same name. Match the active outline
    // to its overlay first, then read the dedicated name field inside that overlay only.
    private static readonly Condition CardOverlay = new PropertyCondition(AutomationElement.ClassNameProperty, "qui::CellOverlayWidget");
    private static readonly Condition CardField = new PropertyCondition(AutomationElement.AutomationIdProperty, "StatusPanel.DescriptionText");

    internal static (int Index, bool Ambiguous) MatchCard(RectangleF outline, IReadOnlyList<RectangleF> cards)
    {
        var index = -1;
        for (var i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            if (card.IsEmpty || outline.IsEmpty) continue;
            var overlap = RectangleF.Intersect(card, outline);
            if (overlap.Width * overlap.Height < .8f * Math.Max(card.Width * card.Height, outline.Width * outline.Height)) continue;
            if (index >= 0) return (-1, true);
            index = i;
        }
        return (index, false);
    }

    internal static (string? Name, bool Ambiguous) ReadCardField(DingTalkWindowView view, Rectangle screenTile)
    {
        try
        {
            var root = AutomationElement.FromHandle(view.Handle);
            if (root is null || root.Current.ProcessId != view.ProcessId || root.Current.ClassName != "qui::MainWindow") return default;
            var window = root.Current.BoundingRectangle;
            if (window.IsEmpty || window.Width <= 0 || window.Height <= 0) return default;
            RectangleF Bounds(AutomationElement element)
            {
                var properties = element.Current;
                var b = properties.BoundingRectangle;
                if (properties.ProcessId != view.ProcessId || properties.IsOffscreen || b.IsEmpty) return RectangleF.Empty;
                return new(view.Bounds.Left + (float)((b.Left - window.Left) * view.Bounds.Width / window.Width),
                    view.Bounds.Top + (float)((b.Top - window.Top) * view.Bounds.Height / window.Height),
                    (float)(b.Width * view.Bounds.Width / window.Width), (float)(b.Height * view.Bounds.Height / window.Height));
            }

            var cards = root.FindAll(TreeScope.Children, CardOverlay).Cast<AutomationElement>().ToArray();
            var bounds = cards.Select(Bounds).ToArray();
            var (index, conflict) = MatchCard(screenTile, bounds);
            if (index < 0) return (null, conflict);
            var fields = cards[index].FindAll(TreeScope.Descendants, CardField).Cast<AutomationElement>()
                .Where(field => !Bounds(field).IsEmpty).Take(2).ToArray();
            if (fields is not [var field]) return (null, fields.Length > 1);
            var box = Bounds(field);
            var value = field.Current;
            if (value.ControlType != ControlType.Text || value.ClassName != "QLabel" ||
                !bounds[index].Contains(box) || box.Top < bounds[index].Top + bounds[index].Height / 2 ||
                Bounds(cards[index]) != bounds[index]) return (null, true);
            var name = MeetingSpeakerLabel.CleanTileName(value.Name, fromOcr: false);
            return (name, name is null);
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException or InvalidOperationException or ArgumentException)
        {
            return default;
        }
    }
}
