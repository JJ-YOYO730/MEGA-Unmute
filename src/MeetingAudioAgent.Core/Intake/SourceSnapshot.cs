using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using MeetingAudioAgent.Core.Domain;
namespace MeetingAudioAgent.Core.Intake;

public sealed record SnapshotResult(SourceVersion Version, string SnapshotPath, string Sha256);
public static class SourceSnapshot
{
    [StructLayout(LayoutKind.Sequential)] private struct FileInformation { public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write; public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("kernel32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
    private static SourceVersion FromHandle(string path, FileStream file, string? hash = null)
    {
        if (!GetFileInformationByHandle(file.SafeFileHandle, out var info)) throw new IOException("无法读取文件标识", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()));
        var ticks = ((long)info.Write.dwHighDateTime << 32) | (uint)info.Write.dwLowDateTime;
        return new(Guid.NewGuid(), Path.GetFullPath(path), file.Length, new DateTimeOffset(DateTime.FromFileTimeUtc(ticks)), $"{info.VolumeSerial:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}", hash);
    }
    public static SourceVersion CaptureVersion(string path, bool includeHash = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var version = FromHandle(path, file);
        return includeHash ? version with { Sha256 = HashAndCopy(file, null, ct) } : version;
    }

    public static bool SameVersion(SourceVersion first, SourceVersion second) =>
        StringComparer.OrdinalIgnoreCase.Equals(first.Path, second.Path) && first.Length == second.Length
        && first.LastWriteUtc == second.LastWriteUtc && first.FileIdentity == second.FileIdentity
        && (first.Sha256 is null || second.Sha256 is null || first.Sha256 == second.Sha256);

    public static SnapshotResult Create(SourceVersion expected, string directory, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using var input = new FileStream(expected.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var before = FromHandle(expected.Path, input);
            if (!SameVersion(expected, before) || input.Length == 0) throw new IOException("源文件版本已变更或为空");
            string hash;
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                hash = HashAndCopy(input, output, ct);
                output.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            if (!SameVersion(before, FromHandle(expected.Path, input)) || expected.Sha256 is not null && expected.Sha256 != hash)
                throw new IOException("复制期间源文件发生变化");
            var destination = Path.Combine(directory, hash + Path.GetExtension(expected.Path).ToLowerInvariant());
            if (!File.Exists(destination))
            {
                try { File.Move(temp, destination); }
                catch (IOException) when (File.Exists(destination)) { /* Another scan or capture saved the same content. */ }
            }
            return new(expected with { Sha256 = hash }, destination, hash);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static string HashAndCopy(Stream input, Stream? output, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = input.Read(buffer)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            output?.Write(buffer, 0, read);
            hash.AppendData(buffer, 0, read);
        }
        ct.ThrowIfCancellationRequested();
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static bool Verify(SourceVersion expected) { try { var current = CaptureVersion(expected.Path, true); return SameVersion(expected, current) && expected.Sha256 == current.Sha256; } catch (IOException) { return false; } catch (UnauthorizedAccessException) { return false; } }
}
