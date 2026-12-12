using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MeetingAudioAgent.Core.Intake;

// A fixed-size ID3v2.3 PRIV frame. Contains no title, path, speaker names or device identifiers.
// The digest detects mismatched or edited audio. It never grants permission to manage a file.
public static class PortableCaptureTag
{
    private const int HeaderSize = 128;
    private const int DigestOffset = 96;
    private static ReadOnlySpan<byte> Prefix => "ID3\x03\0\0\0\0\0\x76PRIV\0\0\0\x6C\0\0Unmute\0UMC01"u8;

    public static void WritePlaceholder(Stream output)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        header.Clear();
        Prefix.CopyTo(header);
        output.Write(header);
    }

    public static async Task SealAsync(string path, Guid id, DateTimeOffset start, DateTimeOffset end,
        TimeSpan duration, bool interrupted, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length <= HeaderSize) return;
        var header = new byte[HeaderSize];
        await file.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        if (!header.AsSpan().StartsWith(Prefix)) return; // pre-tag capture journal
        id.TryWriteBytes(header.AsSpan(32));
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(48), start.UtcTicks);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(56), end.UtcTicks);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(64), duration.Ticks);
        header[72] = interrupted ? (byte)1 : (byte)0;
        header[73] = 1; // left microphone, right computer
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header, 0, DigestOffset);
        var buffer = new byte[65536];
        int read;
        while ((read = await file.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            hash.AppendData(buffer, 0, read);
        hash.GetHashAndReset(header.AsSpan(DigestOffset));
        ct.ThrowIfCancellationRequested();
        // Leave the placeholder intact until the entire recording has been hashed.
        file.Position = 0;
        file.Write(header);
        file.Flush(true);
    }

    public static bool HasMarker(string path, bool staged = false)
    {
        if (!staged && !Path.GetExtension(path).Equals(".mp3", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var file = File.OpenRead(path);
            Span<byte> prefix = stackalloc byte[32];
            file.ReadExactly(prefix);
            return prefix.SequenceEqual(Prefix);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static (Guid Id, DateTimeOffset Start, DateTimeOffset End, TimeSpan Duration, bool Interrupted)?
        Read(string path, CancellationToken ct)
    {
        using var file = File.OpenRead(path);
        if (file.Length <= HeaderSize) return null;
        Span<byte> header = stackalloc byte[HeaderSize];
        file.ReadExactly(header);
        if (!header.StartsWith(Prefix) || header[73] != 1 || header[72] > 1) return null;
        var id = new Guid(header[32..48]);
        var start = BinaryPrimitives.ReadInt64LittleEndian(header[48..]);
        var end = BinaryPrimitives.ReadInt64LittleEndian(header[56..]);
        var duration = BinaryPrimitives.ReadInt64LittleEndian(header[64..]);
        if (id == Guid.Empty || start <= 0 || end < start || end > DateTimeOffset.MaxValue.UtcTicks ||
            duration <= 0 || duration > TimeSpan.FromDays(365).Ticks) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header[..DigestOffset]);
        var buffer = new byte[65536];
        int read;
        while ((read = file.Read(buffer)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
        }
        if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), header[DigestOffset..])) return null;
        return (id, new DateTimeOffset(start, TimeSpan.Zero), new DateTimeOffset(end, TimeSpan.Zero),
            TimeSpan.FromTicks(duration), header[72] == 1);
    }
}
