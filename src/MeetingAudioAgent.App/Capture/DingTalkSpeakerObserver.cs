using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using MeetingAudioAgent.Core.Domain;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace MeetingAudioAgent.App.Capture;

internal readonly record struct DingTalkWindowReading(bool Available, string? Name, long? FrameTimestamp = null)
{
    internal nint ViewHandle { get; init; }
    internal bool ReliableName { get; init; }
    internal MeetingNameEvidence NameEvidence { get; init; }
    internal AudioChannel? LaneHint { get; init; }
}

internal sealed class DingTalkSpeakerObserver
{
    private OcrEngine? _ocr;
    private int _audioProcessId;
    private long _lastResolve;
    private int[] _meetingProcesses = [];

    internal async Task<DingTalkWindowReading> ReadAsync(int meetingProcessId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (meetingProcessId <= 0) return default;
        try
        {
            var now = TimeProvider.System.GetTimestamp();
            if (_audioProcessId != meetingProcessId || TimeProvider.System.GetElapsedTime(_lastResolve, now) >= TimeSpan.FromSeconds(1))
            {
                _audioProcessId = meetingProcessId;
                _lastResolve = now;
                _meetingProcesses = FindMeetingProcesses(meetingProcessId);
            }
            if (_meetingProcesses.Length == 0) return default;
            var snapshot = DingTalkWindowSnapshot.Collect(_meetingProcesses);
            if (snapshot.MeetingProcessCount != 1 || snapshot.HasAmbiguousView) return default;

            var floating = await ReadFloatingAsync(snapshot, ct).ConfigureAwait(false);
            var main = await ReadMainAsync(snapshot, ct).ConfigureAwait(false);
            if (floating.Name is { } smallName && main.Name is { } largeName &&
                !string.Equals(smallName, largeName, StringComparison.Ordinal))
                return default;
            if (floating.Name is not null) return floating;
            if (main.Name is not null) return main;
            return floating.Available ? floating : main;
        }
        catch (Exception error) when (error is COMException or Win32Exception or InvalidOperationException
            or ArgumentException or ExternalException or NotSupportedException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    private async Task<DingTalkWindowReading> ReadFloatingAsync(DingTalkWindowSnapshot snapshot, CancellationToken ct)
    {
        if (snapshot.Floating is not { } view) return default;
        var interior = Rectangle.Inflate(view.Bounds, -4, -4);
        if (snapshot.IsVisible(view, interior) && DingTalkSpeakerControls.ReadMini(view) is { } direct)
            return snapshot.IsStillVisible(view, interior) ? direct : default;
        var usual = FloatingLabelArea(view.Bounds);
        var area = FloatingLabelArea(view.Bounds, expanded: true);
        if (!snapshot.IsVisible(view, area)) area = usual;
        using var image = Capture(snapshot, view, area, out var captured);
        if (image is null) return default;

        usual.Offset(-area.Left, -area.Top);
        return (await ReadFloatingImageAsync(image, usual, captured, ct).ConfigureAwait(false)) with { ViewHandle = view.Handle };
    }

    internal static Rectangle FloatingLabelArea(Rectangle rect, bool expanded = false)
    {
        var inset = Math.Max(4, rect.Width / 40);
        var height = expanded ? rect.Height * 2 / 5 : rect.Height * 33 / 100;
        var right = expanded ? rect.Right - inset : rect.Left + rect.Width * 81 / 100;
        return Rectangle.FromLTRB(rect.Left + inset, rect.Bottom - height, right, rect.Bottom - Math.Max(3, rect.Height / 50));
    }

    private async Task<DingTalkWindowReading> ReadFloatingImageAsync(Bitmap image, Rectangle usual, long captured, CancellationToken ct)
    {
        var (first, second) = await ReadCaptionsAsync(image, usual, usual.Height < 72 ? 2 : 1, ct).ConfigureAwait(false);
        return MeetingSpeakerLabel.Resolve(first, second, captured);
    }

    internal async Task<(MeetingSpeakerLabel First, MeetingSpeakerLabel Second)> ReadCaptionsAsync(
        Bitmap image, Rectangle usual, int scale, CancellationToken ct, bool checkShortNames = false)
    {
        // Use one frame for both scales so a change of speaker cannot mix two names.
        using var cropped = usual.Size == image.Size ? null : image.Clone(usual, PixelFormat.Format32bppRgb);
        var normal = cropped ?? image;
        scale = FirstOcrScale(image, scale);
        var first = await ReadCaptionAsync(normal, scale, ct).ConfigureAwait(false);
        if (first.Ambiguous) return (first, default);
        var second = await ReadCaptionAsync(first.Name is null && !first.ExplicitEmpty ? image : normal, scale + 1, ct)
            .ConfigureAwait(false);
        if (second.Ambiguous) return (first, second);
        if (cropped is not null && !first.ExplicitEmpty && !second.ExplicitEmpty && (first.Name is null) != (second.Name is null))
        {
            // Only retry a missing reading. Never vote away a conflicting name.
            if (first.Name is null) first = await ReadCaptionAsync(image, scale, ct).ConfigureAwait(false);
            else second = await ReadCaptionAsync(image, scale + 1, ct).ConfigureAwait(false);
        }
        else if (checkShortNames && cropped is not null && first.Name is { Length: <= 2 } name && second.Name == name)
        {
            // Two scales of a tight crop can repeat the same error on a two-character name.
            // A wider crop can veto it, but cannot supply a replacement name.
            var wider = await ReadCaptionAsync(image, scale, ct).ConfigureAwait(false);
            if (wider.Ambiguous || wider.ExplicitEmpty || wider.Name is not null && wider.Name != name)
                return (new(null, Ambiguous: true), default);
        }
        return (first, second);
    }

    private async Task<MeetingSpeakerLabel> ReadCaptionAsync(Bitmap image, int scale, CancellationToken ct)
    {
        var result = await ReadAvailableTextAsync(image, ct, scale).ConfigureAwait(false);
        if (result is null) return new(null, Incomplete: true);
        var lines = new List<MeetingLabelLine>(result.Lines.Count);
        foreach (var line in result.Lines)
        {
            var bounds = RectangleF.Empty;
            foreach (var word in line.Words)
            {
                var box = word.BoundingRect;
                var wordBounds = new RectangleF((float)box.X, (float)box.Y, (float)box.Width, (float)box.Height);
                bounds = bounds.IsEmpty ? wordBounds : RectangleF.Union(bounds, wordBounds);
            }
            lines.Add(new(line.Text, bounds));
        }
        return MeetingSpeakerLabel.Parse(lines, image.Width * scale);
    }

    private async Task<DingTalkWindowReading> ReadMainAsync(DingTalkWindowSnapshot snapshot, CancellationToken ct)
    {
        if (snapshot.Main is not { } view) return default;
        var area = Rectangle.Inflate(view.Bounds, -5, -6);
        using var image = Capture(snapshot, view, area, out var captured);
        if (image is null) return default;

        var detection = DingTalkWindowGreenBorder.Find(image, roundedCorners: true);
        if (detection.Bounds is not { } tile) return detection.Ambiguous ? default : new(true, null, captured) { ViewHandle = view.Handle };
        var screenTile = tile;
        screenTile.Offset(area.Location);
        var (direct, conflict) = DingTalkSpeakerControls.ReadCardField(view, screenTile);
        if (conflict || !snapshot.IsStillVisible(view, area)) return default;
        if (direct is not null)
            return new(true, direct, captured) { ViewHandle = view.Handle, ReliableName = true };

        var left = tile.Left + Math.Max(3, tile.Width / 45);
        var labelArea = Rectangle.FromLTRB(left, tile.Bottom - Math.Clamp(tile.Height / 4, 16, 38),
            Math.Min(tile.Right - 3, left + Math.Max(54, (int)(tile.Width * 0.85))), tile.Bottom - 2);
        if (!new Rectangle(Point.Empty, image.Size).Contains(labelArea)) return default;
        var screenLabelArea = labelArea;
        screenLabelArea.Offset(area.Location);
        var accessibleName = ReadAccessibleLabel(view, screenLabelArea, out var ambiguous);
        if (ambiguous) return default;
        using var label = image.Clone(labelArea, PixelFormat.Format32bppRgb);
        var first = await ReadAvailableTextAsync(label, ct, 1).ConfigureAwait(false);
        var second = await ReadAvailableTextAsync(label, ct, 2).ConfigureAwait(false);
        return ResolveTile(accessibleName, first is null ? [] : TileNames(first), second is null ? [] : TileNames(second),
            captured) with { ViewHandle = view.Handle };
    }

    internal static DingTalkWindowReading ResolveTile(string? accessibleName, string?[] first, string?[] second, long time)
    {
        if (first.Length > 1 || second.Length > 1) return default;
        var name = accessibleName ?? first.FirstOrDefault() ?? second.FirstOrDefault();
        if (name is null || first.Any(value => value != name) || second.Any(value => value != name)) return default;
        var evidence = first.Length == 1 && second.Length == 1
            ? accessibleName is null ? MeetingNameEvidence.CardOcr : MeetingNameEvidence.OcrWithDirectName
            : MeetingNameEvidence.None;
        return new(true, name, time) { NameEvidence = evidence };
    }

    private static string?[] TileNames(OcrResult result) =>
        result.Lines.Select(line => MeetingSpeakerLabel.CleanTileName(line.Text)).Where(name => name is not null)
            .Distinct(StringComparer.Ordinal).ToArray();

    private static string? ReadAccessibleLabel(DingTalkWindowView view, Rectangle area, out bool ambiguous)
    {
        ambiguous = false;
        try
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var x in new[] { area.Left + 10, area.Left + Math.Min(35, area.Width / 2), area.Left + area.Width / 2 })
            {
                var element = AutomationElement.FromPoint(new System.Windows.Point(x, area.Top + area.Height / 2));
                if (element is null) continue;
                var value = element.Current;
                var bounds = value.BoundingRectangle;
                if (value.ProcessId != view.ProcessId || value.ControlType != ControlType.Text || value.IsOffscreen ||
                    bounds.IsEmpty || bounds.Left < area.Left - 4 || bounds.Right > area.Right + 4 ||
                    bounds.Top < area.Top - 5 || bounds.Bottom > area.Bottom + 4) continue;
                if (MeetingSpeakerLabel.CleanTileName(value.Name) is { } name) names.Add(name);
            }
            ambiguous = names.Count > 1;
            return names.Count == 1 ? names.Single() : null;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private async Task<OcrResult> ReadTextAsync(Bitmap image, CancellationToken ct, int scale)
    {
        ct.ThrowIfCancellationRequested();
        using var scaled = scale == 1 ? null : new Bitmap(image.Width * scale, image.Height * scale, PixelFormat.Format32bppRgb);
        if (scaled is not null)
        {
            using var graphics = Graphics.FromImage(scaled);
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(image, new Rectangle(Point.Empty, scaled.Size));
        }
        var input = scaled ?? image;
        var stride = input.Width * 4;
        var pixels = new byte[stride * input.Height];
        var data = input.LockBits(new Rectangle(Point.Empty, input.Size), ImageLockMode.ReadOnly, input.PixelFormat);
        try
        {
            for (var y = 0; y < input.Height; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * stride, stride);
        }
        finally { input.UnlockBits(data); }
        using var writer = new DataWriter();
        writer.WriteBytes(pixels);
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(), BitmapPixelFormat.Bgra8,
            input.Width, input.Height, BitmapAlphaMode.Ignore);
        var result = await _ocr!.RecognizeAsync(bitmap);
        ct.ThrowIfCancellationRequested();
        return result;
    }

    internal static int FirstOcrScale(Bitmap image, int preferred) =>
        Math.Max(image.Width, image.Height) > OcrEngine.MaxImageDimension / (preferred + 1) ? 1 : preferred;

    internal async Task<OcrResult?> ReadAvailableTextAsync(Bitmap image, CancellationToken ct, int scale)
    {
        if (scale <= 0 || Math.Max(image.Width, image.Height) > OcrEngine.MaxImageDimension / scale) return null;
        _ocr ??= OcrEngine.TryCreateFromLanguage(new Language("zh-Hans-CN"))
            ?? OcrEngine.TryCreateFromUserProfileLanguages();
        return _ocr is null ? null : await ReadTextAsync(image, ct, scale).ConfigureAwait(false);
    }

    internal static Bitmap? Capture(DingTalkWindowSnapshot snapshot, DingTalkWindowView view, Rectangle area, out long captured)
    {
        captured = 0;
        if (area.Width <= 0 || area.Height <= 0 || (long)area.Width * area.Height > 12_000_000 ||
            !snapshot.IsVisible(view, area)) return null;
        var image = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppRgb);
        try
        {
            using var graphics = Graphics.FromImage(image);
            var screen = GetDC(nint.Zero);
            if (screen == nint.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var target = graphics.GetHdc();
                try
                {
                    captured = TimeProvider.System.GetTimestamp();
                    const uint sourceCopyWithLayeredWindows = (uint)(CopyPixelOperation.SourceCopy | CopyPixelOperation.CaptureBlt);
                    if (!BitBlt(target, 0, 0, area.Width, area.Height, screen, area.Left, area.Top, sourceCopyWithLayeredWindows))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                finally { graphics.ReleaseHdc(target); }
            }
            finally { _ = ReleaseDC(nint.Zero, screen); }
            if (snapshot.IsStillVisible(view, area)) return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
        image.Dispose();
        return null;
    }

    private static int[] FindMeetingProcesses(int audioProcessId)
    {
        using var source = Process.GetProcessById(audioProcessId);
        var path = source.MainModule?.FileName;
        if (path is null) return [];
        if (Path.GetFileName(path).Equals("tblive.exe", StringComparison.OrdinalIgnoreCase))
            return DingTalkRoot(path) is null ? [] : [audioProcessId];
        if (!Path.GetFileName(path).Equals("DingTalk.exe", StringComparison.OrdinalIgnoreCase)) return [];
        var root = Path.GetDirectoryName(path);
        var candidates = Process.GetProcessesByName("tblive");
        try
        {
            return candidates.Where(candidate => candidate.SessionId == source.SessionId
                && string.Equals(TryReadRoot(candidate), root, StringComparison.OrdinalIgnoreCase)).Select(candidate => candidate.Id).ToArray();
        }
        finally
        {
            foreach (var candidate in candidates) candidate.Dispose();
        }
    }

    private static string? TryReadRoot(Process process)
    {
        try { return DingTalkRoot(process.MainModule?.FileName); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException) { return null; }
    }

    private static string? DingTalkRoot(string? path)
    {
        if (path is null || !Path.IsPathFullyQualified(path)) return null;
        var architecture = Path.GetDirectoryName(path);
        var bin = Path.GetDirectoryName(architecture);
        var live = Path.GetDirectoryName(bin);
        var plugins = Path.GetDirectoryName(live);
        var root = Path.GetDirectoryName(plugins);
        return string.Equals(Path.GetFileName(bin), "bin", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(live), "tblive", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(plugins), "plugins", StringComparison.OrdinalIgnoreCase)
            && root is not null && File.Exists(Path.Combine(root, "DingTalk.exe")) ? root : null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetDC(nint window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint window, nint context);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(nint destination, int x, int y, int width, int height, nint source,
        int sourceX, int sourceY, uint operation);
}
