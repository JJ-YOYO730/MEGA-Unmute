namespace MeetingAudioAgent.Core.Intake;

public static class PathPolicy
{
    public static string Normalize(string path) => Normalize(path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);

    private static string Normalize(string path, HashSet<string> resolving, int depth)
    {
        if (depth > 64) throw new IOException("路径包含过多重解析跳转");
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? throw new IOException("无法确定路径根目录");
        var current = root;
        foreach (var part in full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if (!attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            var link = current;
            if (!resolving.Add(link)) throw new IOException("路径包含循环的目录联接或符号链接");
            try
            {
                FileSystemInfo info = attributes.HasFlag(FileAttributes.Directory) ? new DirectoryInfo(current) : new FileInfo(current);
                var target = info.ResolveLinkTarget(true) ?? throw new IOException("无法解析重解析路径：" + current);
                current = Normalize(target.FullName, resolving, depth + 1);
            }
            finally { resolving.Remove(link); }
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    public static bool IsWithin(string path, string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        return IsWithinNormalized(Normalize(path), Normalize(directory));
    }

    internal static bool IsWithinNormalized(string candidate, string ancestor)
    {
        if (!candidate.StartsWith(ancestor, StringComparison.OrdinalIgnoreCase)) return false;
        return candidate.Length == ancestor.Length || Path.EndsInDirectorySeparator(ancestor)
            || candidate[ancestor.Length] == Path.DirectorySeparatorChar;
    }
}

