using System.Buffers;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace MeetingAudioAgent.App.Capture;

internal static class DingTalkWindowGreenBorder
{
    private const int MaximumRuns = 900;

    internal static (Rectangle? Bounds, bool Ambiguous) Find(Bitmap image, bool roundedCorners = false)
    {
        var width = image.Width;
        var height = image.Height;
        var rowLength = width * 4;
        var pixels = ArrayPool<byte>.Shared.Rent(rowLength * height);
        try
        {
            var data = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (var y = 0; y < height; y++)
                    Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * rowLength, rowLength);
            }
            finally { image.UnlockBits(data); }

            var minimumWidth = Math.Max(43, Math.Min(width, height) / 22);
            var minimumHeight = Math.Max(25, Math.Min(width, height) / 27);
            var horizontalRuns = new List<Stroke>();
            for (var y = 0; y < height; y++)
            {
                var start = -1;
                for (var x = 0; x <= width; x++)
                {
                    if (x < width && IsGreen(pixels, y * rowLength + 4 * x))
                    {
                        if (start < 0) start = x;
                        continue;
                    }
                    if (start < 0) continue;
                    if (x - start >= minimumWidth && !IsFilledBand(pixels, width, height, start, x, y))
                        horizontalRuns.Add(new(start, x - 1, y));
                    start = -1;
                }
                if (horizontalRuns.Count > MaximumRuns) return (null, true);
            }

            var rectangles = new List<Rectangle>();
            for (var upper = 0; upper < horizontalRuns.Count; upper++)
            {
                var top = horizontalRuns[upper];
                for (var lower = upper + 1; lower < horizontalRuns.Count; lower++)
                {
                    var bottom = horizontalRuns[lower];
                    var tileHeight = bottom.Y - top.Y;
                    if (tileHeight < minimumHeight || tileHeight * 4 < top.Width ||
                        tileHeight > top.Width * 2 || Math.Abs(top.Left - bottom.Left) > 3 ||
                        Math.Abs(top.Right - bottom.Right) > 3) continue;

                    var left = Math.Max(top.Left, bottom.Left);
                    var right = Math.Min(top.Right, bottom.Right);
                    if (roundedCorners)
                    {
                        // Full-card outlines may begin well inside the straight sides at their rounded corners.
                        var radius = Math.Clamp(Math.Min(top.Width, tileHeight) / 16, 4, 24);
                        var leftSide = FindRoundedSide(pixels, width, left, top.Y, bottom.Y, radius);
                        var rightSide = FindRoundedSide(pixels, width, right, top.Y, bottom.Y, radius);
                        if (leftSide is null || rightSide is null || rightSide <= leftSide) continue;
                        left = leftSide.Value;
                        right = rightSide.Value;
                    }
                    else if (!HasSide(pixels, width, left, top.Y, bottom.Y) ||
                        !HasSide(pixels, width, right, top.Y, bottom.Y)) continue;
                    var candidate = Rectangle.FromLTRB(left, top.Y, right + 1, bottom.Y + 1);
                    var duplicate = rectangles.FindIndex(existing => SameTile(existing, candidate));
                    if (duplicate >= 0)
                        rectangles[duplicate] = Rectangle.Union(rectangles[duplicate], candidate);
                    else
                        rectangles.Add(candidate);
                }
            }
            return rectangles is [var tile] ? (tile, false) : (null, horizontalRuns.Count != 0);
        }
        finally { ArrayPool<byte>.Shared.Return(pixels, clearArray: true); }
    }

    // Parallel chords of a green avatar can masquerade as the top and bottom of
    // a rounded card. A thin outline should not continue into a large green fill.
    private static bool IsFilledBand(byte[] pixels, int width, int height, int left, int end, int y)
    {
        var offset = Math.Clamp((end - left) / 16, 5, 12);
        return FilledAt(y - offset) || FilledAt(y + offset);

        bool FilledAt(int row)
        {
            if (row < 0 || row >= height) return false;
            var green = 0;
            for (var point = 1; point <= 9; point++)
            {
                var x = left + (end - left) * point / 10;
                if (IsGreen(pixels, (row * width + x) * 4) && ++green >= 5) return true;
            }
            return false;
        }
    }

    private static bool SameTile(Rectangle first, Rectangle second)
    {
        var intersection = Rectangle.Intersect(first, second);
        return (long)intersection.Width * intersection.Height * 10 >=
            Math.Min((long)first.Width * first.Height, (long)second.Width * second.Height) * 9;
    }

    private static bool HasSide(byte[] pixels, int width, int x, int upper, int lower)
    {
        var count = 0;
        var start = Math.Max(0, x - 2);
        var end = Math.Min(width - 1, x + 2);
        for (var y = upper + 1; y < lower; y++)
        {
            var row = y * width * 4;
            for (var column = start; column <= end; column++)
            {
                if (!IsGreen(pixels, row + column * 4)) continue;
                count++;
                break;
            }
        }
        return count * 4 >= (lower - upper - 1) * 3;
    }

    private static int? FindRoundedSide(byte[] pixels, int width, int from, int upper, int lower, int radius)
    {
        var inset = Math.Min(radius, (lower - upper) / 5);
        var first = upper + inset;
        var last = lower - inset;
        var best = 0;
        var side = from;
        for (var x = Math.Max(0, from - radius); x <= Math.Min(width - 1, from + radius); x++)
        {
            var count = 0;
            for (var y = first; y <= last; y++)
                if (IsGreen(pixels, (y * width + x) * 4)) count++;
            if (count <= best) continue;
            best = count;
            side = x;
        }
        return best * 4 >= (last - first + 1) * 3 ? side : null;
    }

    private static bool IsGreen(byte[] pixels, int index)
    {
        var green = pixels[index + 1];
        return green >= 90 && green - pixels[index + 2] >= 40 && green - pixels[index] >= 32;
    }

    private readonly record struct Stroke(int Left, int Right, int Y)
    {
        internal int Width => Right - Left + 1;
    }
}
