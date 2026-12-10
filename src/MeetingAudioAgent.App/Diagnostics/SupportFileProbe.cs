using System.IO;
using System.Security;

namespace MeetingAudioAgent.App.Diagnostics;

internal readonly record struct SupportFileEvidence(string State, long? Bytes = null, DateTimeOffset? LastModifiedUtc = null);

internal static class SupportFileProbe
{
    public static SupportFileEvidence Read(string? path, string allowedRoot)
    {
        if (string.IsNullOrWhiteSpace(path)) return new("NotRecorded");
        if (string.IsNullOrWhiteSpace(allowedRoot) || !Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(allowedRoot))
            return new("NotProbed");

        try
        {
            var filePath = Path.GetFullPath(path);
            var scope = Path.TrimEndingDirectorySeparator(Path.GetFullPath(allowedRoot));
            var prefix = Path.EndsInDirectorySeparator(scope) ? scope : scope + Path.DirectorySeparatorChar;
            if (!filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return new("OutsideScope");
            if (!IsLocalPlainPath(filePath)) return new("NotProbed");

            var file = new FileInfo(filePath);
            return new("Present", file.Length, new DateTimeOffset(file.LastWriteTimeUtc));
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new("Missing");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or ArgumentException
            or NotSupportedException)
        {
            return new("Unavailable");
        }
    }

    private static bool IsLocalPlainPath(string path)
    {
        var root = Path.GetPathRoot(path);
        if (root is not { Length: 3 } || root[1] != ':' || path.AsSpan(root.Length).Contains(':')
            || new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Ram))
            return false;

        // File metadata from reparse points can require a live network or cloud provider.
        var component = root;
        foreach (var part in path[root.Length..].Split(Path.DirectorySeparatorChar))
        {
            component = Path.Combine(component, part);
            if ((File.GetAttributes(component) & FileAttributes.ReparsePoint) != 0) return false;
        }
        return (File.GetAttributes(path) & FileAttributes.Directory) == 0;
    }
}
