using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace MeetingAudioAgent.Core.Audio;

internal sealed record AudioImportFingerprint(string ExactHash, byte[] Frames)
{
    // Each frame records signal level and the ratio of high-frequency energy to total energy.
    public const int FrameMilliseconds = 125;
    private const int Window = 96;
    private const int BytesPerFrame = 2;

    public static AudioImportFingerprint Read(string wave, CancellationToken ct)
    {
        using var stream = File.OpenRead(wave);
        var format = WavePcm.ReadHeader(stream);
        if (format.SampleRate is < 1000 or > 384000 || format.Channels > 64) throw new InvalidDataException("音频采样格式无法比较。");
        stream.Position = format.DataOffset;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> shape = stackalloc byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(shape, format.SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(shape[4..], format.Channels);
        BinaryPrimitives.WriteInt64LittleEndian(shape[8..], format.SampleCount);
        sha.AppendData(shape);

        var frames = new List<byte>();
        var step = Math.Max(1, format.SampleRate / 8000);
        var frameLength = (format.SampleRate * FrameMilliseconds + 500) / 1000;
        var block = new byte[checked(frameLength * format.Channels * sizeof(short))];
        for (long offset = 0; offset < format.SampleCount; offset += frameLength)
        {
            ct.ThrowIfCancellationRequested();
            var count = (int)Math.Min(frameLength, format.SampleCount - offset);
            var data = block.AsSpan(0, count * format.Channels * sizeof(short));
            stream.ReadExactly(data);
            sha.AppendData(data);
            if (count != frameLength) continue;
            var pcm = MemoryMarshal.Cast<byte, short>(data);
            double power = 0, delta = 0;
            var samples = 0;
            for (var index = step; index < count; index += step)
                for (var channel = 0; channel < format.Channels; channel++)
                {
                    var sample = pcm[index * format.Channels + channel];
                    var difference = sample - pcm[(index - step) * format.Channels + channel];
                    power += (double)sample * sample;
                    delta += (double)difference * difference;
                    samples++;
                }
            frames.Add(Quantize(96 + 10 * Math.Log10((power + 1) / Math.Max(1, samples) / 1_073_741_824)));
            frames.Add(Quantize(60 + 10 * Math.Log10((delta + 1) / (power + 1))));
        }
        return new(Convert.ToHexString(sha.GetHashAndReset()), frames.ToArray());
    }

    private static byte Quantize(double value) => (byte)Math.Clamp(Math.Round(value), 0, 127);
    private int Count => Frames.Length / BytesPerFrame;
    private int Level(int index) => Frames[index * BytesPerFrame];
    private int Color(int index) => Frames[index * BytesPerFrame + 1];

    internal TimeSpan? FindOverlap(AudioImportFingerprint other, CancellationToken ct)
    {
        if (Math.Min(Count, other.Count) < Window) return null;
        var positions = new Dictionary<int, List<int>>();
        for (var offset = 0; offset + Window <= other.Count; offset++)
        {
            if (other.Key(offset) is not { } key) continue;
            if (!positions.TryGetValue(key, out var list)) positions[key] = list = [];
            list.Add(offset);
        }

        var longest = 0;
        var stride = Window / 6;
        for (var left = 0; ; left = Math.Min(left + stride, Count - Window))
        {
            ct.ThrowIfCancellationRequested();
            if (Key(left) is { } key)
                foreach (var right in NearbyKeys(key).Where(positions.ContainsKey).SelectMany(candidate => positions[candidate]))
                {
                    if (Math.Min(Count - left, other.Count - right) <= longest || !Matches(other, left, right)) continue;
                    var length = Window;
                    while (left + length + stride <= Count && right + length + stride <= other.Count
                        && Matches(other, left + length + stride - Window, right + length + stride - Window)) length += stride;
                    longest = Math.Max(longest, length);
                    if (longest >= Math.Min(Count, other.Count) - stride) break;
                }
            if (left == Count - Window || longest >= Math.Min(Count, other.Count) - stride) break;
        }
        return longest == 0 ? null : TimeSpan.FromMilliseconds((long)longest * FrameMilliseconds);
    }

    private static IEnumerable<int> NearbyKeys(int key)
    {
        yield return key;
        for (var index = 0; index < 10; index++) yield return key ^ (1 << index);
    }

    private int? Key(int start)
    {
        Span<int> means = stackalloc int[5];
        for (var band = 0; band < means.Length; band++)
            for (var index = start + band * 4; index < start + band * 4 + 4; index++)
                means[band] += Level(index);
        var low = means[0];
        var high = low;
        var key = 0;
        for (var first = 0; first < means.Length; first++)
        {
            low = Math.Min(low, means[first]);
            high = Math.Max(high, means[first]);
            for (var second = first + 1; second < means.Length; second++)
                key = (key << 1) | (means[first] > means[second] ? 1 : 0);
        }
        return high - low >= 28 && high >= 100 ? key : null;
    }

    private bool Matches(AudioImportFingerprint other, int left, int right)
    {
        var levels = new Correlation();
        var colors = new Correlation();
        for (var frame = 1; frame + 1 < Window; frame++)
        {
            var a = Level(left + frame);
            var b = other.Level(right + frame);
            levels.Add((Level(left + frame - 1) + a + Level(left + frame + 1)) / 3d,
                (other.Level(right + frame - 1) + b + other.Level(right + frame + 1)) / 3d);
            if (a >= 24 && b >= 24) colors.Add((Color(left + frame - 1) + Color(left + frame) + Color(left + frame + 1)) / 3d,
                (other.Color(right + frame - 1) + other.Color(right + frame) + other.Color(right + frame + 1)) / 3d);
        }
        return colors.Count >= Window / 3 && levels.IsSimilar(0.9, 4) && colors.IsSimilar(0.78, 1.5);
    }

    private struct Correlation
    {
        private double x, y, x2, y2, xy;
        public int Count { get; private set; }
        public void Add(double a, double b) { x += a; y += b; x2 += a * a; y2 += b * b; xy += a * b; Count++; }
        public readonly bool IsSimilar(double threshold, double minimumDeviation)
        {
            var varianceX = x2 - x * x / Count;
            var varianceY = y2 - y * y / Count;
            var minimum = minimumDeviation * minimumDeviation * Count;
            return varianceX >= minimum && varianceY >= minimum
                && (xy - x * y / Count) / Math.Sqrt(varianceX * varianceY) >= threshold;
        }
    }
}
