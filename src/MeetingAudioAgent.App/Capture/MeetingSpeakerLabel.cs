using System.Drawing;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App.Capture;

internal readonly record struct MeetingLabelLine(string Text, RectangleF Bounds = default);

/// <summary>Interpret an explicit speaking status, never a participant name on its own.</summary>
internal readonly record struct MeetingSpeakerLabel(string? Name, bool Incomplete = false, bool Ambiguous = false)
{
    internal bool Self { get; init; }
    internal bool ExplicitEmpty { get; init; }
    internal bool NeedsStatusConfirmation { get; init; }
    internal bool HasStatus => Name is not null || Incomplete || Ambiguous || ExplicitEmpty;

    private static readonly Regex CjkSpacing = new(
        @"(?<=[\u3400-\u9fff])\s+(?=[\u3400-\u9fff])", RegexOptions.CultureInvariant);
    private static readonly Regex SelfSuffix = new(@"\s*[（(]\s*(?:我|本人)\s*[）)]\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex Status = new(
        @"正\s*在\s*(?:发\s*言|讲\s*话|说\s*话)中?|(?:发\s*言|讲\s*话|说\s*话)\s*中", RegexOptions.CultureInvariant);
    private static readonly Regex MultiplePeople = new(
        @"(?:^|等)\s*[0-9一二三四五六七八九十多]*\s*人$|[、，,;；+＋&＆/／|｜…]|\.\.|。{2}", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> MeetingControls = new(StringComparer.Ordinal)
    {
        "钉钉会议", "飞书会议", "企业微信会议", "企业微信-会议", "共享屏幕", "屏幕共享", "静音", "解除静音", "摄像头",
        "更多", "成员", "退出会议", "结束会议", "我", "本人", "自己", "主持人", "发言人", "发言", "讲话", "说话", "多人", "其他人", "正在"
    };

    private static string Normalize(string text) =>
        CjkSpacing.Replace(text.Replace("\u200b", "").Replace('\u3000', ' ').Trim(), "");

    internal static string? CleanTileName(string text, bool fromOcr = true)
    {
        var name = SelfSuffix.Replace(fromOcr ? Normalize(text) : text.Trim(), "").Trim();
        return name is { Length: > 0 and <= 80 } && name.Any(char.IsLetterOrDigit) && !name.Any(char.IsControl)
            && !MeetingControls.Contains(name) && !MultiplePeople.IsMatch(name)
            && !name.Contains("正在", StringComparison.Ordinal) && !Status.IsMatch(name)
            && name.IndexOfAny([':', '：']) < 0 ? name : null;
    }

    internal static MeetingSpeakerLabel FromControl(string text) => Parse([new(text)], fromOcr: false);

    internal static bool HasSelfSuffix(string text) => SelfSuffix.IsMatch(text.Trim());

    internal static bool HasSpeakingMarker(string text) => Status.IsMatch(text);

    internal static MeetingSpeakerLabel Parse(IReadOnlyList<MeetingLabelLine> lines, int width = int.MaxValue, bool fromOcr = true)
    {
        string? name = null;
        var self = false;
        var incomplete = false;
        var needsConfirmation = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var text = fromOcr ? Normalize(lines[i].Text) : lines[i].Text.Trim();
            // Windows OCR sometimes reads 讲话 as 讲活. Only correct the status token,
            // and require an intact status and the identical name at the other scale.
            if (fromOcr && text.Contains("正在讲活", StringComparison.Ordinal))
            {
                text = text.Replace("正在讲活", "正在讲话", StringComparison.Ordinal);
                needsConfirmation = true;
            }
            var status = Status.Match(text);
            if (!status.Success)
            {
                incomplete |= (fromOcr ? text : Normalize(text)).Contains("正在", StringComparison.Ordinal);
                continue;
            }
            if (status.NextMatch().Success) return new(null, Ambiguous: true);
            if (TouchesEdge(lines[i].Bounds, width)) incomplete = true;

            // Accept both "正在发言：姓名" and "姓名正在发言". OCR can read a colon as a full-width dot.
            var before = text[..status.Index].TrimEnd(' ', ':', '：', '—', '-', '（', '(', '【', '[');
            var after = text[(status.Index + status.Length)..].TrimStart(' ', ':', '：', '．', '，', '—', '-', '）', ')', '】', ']');
            var trailingSelf = before.Length > 0 && SelfSuffix.Match(after) is { Success: true, Index: 0 };
            if (trailingSelf) after = "";
            if (before.Length > 0) after = after.TrimEnd(' ', '…', '.', '。');
            if (before.Length > 0 && after.Length > 0) return new(null, Ambiguous: true);
            var candidate = before.Length > 0 ? before : after;
            if (candidate.Length == 0)
            {
                // A visible, empty status field establishes the start of a speaking interval.
                // Missing text or an unreadable frame is a gap instead.
                if (lines.Count == 1 && !incomplete && !needsConfirmation && (text.EndsWith(':') || text.EndsWith('：')))
                    return new(null) { ExplicitEmpty = true };
                // Do not join a detached avatar, toolbar or another card to a partial label.
                if (lines.Count != 2 || !Adjacent(lines[0].Bounds, lines[1].Bounds))
                {
                    incomplete = true;
                    continue;
                }
                if (TouchesEdge(lines[1 - i].Bounds, width)) incomplete = true;
                candidate = lines[1 - i].Text;
            }

            var current = CleanTileName(candidate, fromOcr);
            var currentSelf = trailingSelf || SelfSuffix.IsMatch(candidate);
            if (current is null || name is not null && (current != name || self != currentSelf)) return new(null, Ambiguous: true);
            name = current;
            self = currentSelf;
        }
        return incomplete ? new(null, Incomplete: true) : new(name) { Self = self, NeedsStatusConfirmation = needsConfirmation };
    }

    private static bool TouchesEdge(RectangleF box, int width) => !box.IsEmpty &&
        (box.Top <= 1 || box.Right >= width - Math.Max(2, box.Height / 3));

    private static bool Adjacent(RectangleF a, RectangleF b)
    {
        var height = Math.Min(a.Height, b.Height);
        if (height <= 0 || Math.Max(a.Height, b.Height) > 1.8f * height) return false;
        // The OCR engine can also split one visual line into two boxes at a colon.
        var horizontalGap = Math.Max(a.Left, b.Left) - Math.Min(a.Right, b.Right);
        if (horizontalGap >= 0 && horizontalGap <= 1.5f * height &&
            Math.Abs((a.Top + a.Bottom) - (b.Top + b.Bottom)) <= height) return true;
        var gap = Math.Max(a.Top, b.Top) - Math.Min(a.Bottom, b.Bottom);
        var aligned = Math.Abs(a.Left - b.Left) <= height ||
            Math.Abs((a.Left + a.Right) - (b.Left + b.Right)) <= 2 * height;
        return aligned && gap >= -0.25f * height && gap <= 0.75f * height;
    }

    internal static DingTalkWindowReading Resolve(MeetingSpeakerLabel first, MeetingSpeakerLabel second, long captured)
    {
        if (first.Ambiguous || second.Ambiguous || first.Incomplete || second.Incomplete || first.Name != second.Name
            || first.Self != second.Self || first.NeedsStatusConfirmation && second.NeedsStatusConfirmation)
            return default;
        return new(true, first.Name, captured)
        {
            LaneHint = first.Self ? AudioChannel.Microphone : null,
            NameEvidence = first.Name is not null && !first.NeedsStatusConfirmation && !second.NeedsStatusConfirmation
                ? MeetingNameEvidence.CaptionOcr : MeetingNameEvidence.None
        };
    }
}
