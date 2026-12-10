using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeetingAudioAgent.Core.Export;
using MeetingAudioAgent.Core.Intake;

namespace MeetingAudioAgent.Core.Meetings;

internal sealed class MinutesArchive(string dataRoot)
{
    private const string ArchiveName = "会议纪要";
    private const string InvalidFileCharacters = "\\/:*?\"<>|";
    private const string DirectoryDigest = "directory";
    private static readonly object Gate = new();
    private static readonly StringComparer FileNames = StringComparer.OrdinalIgnoreCase;
    private readonly string indexPath = Path.Combine(dataRoot, "minutes-archive-index.json");

    internal static string GetDirectory(string outputDirectory, string recordingName, Guid meetingId)
    {
        var name = Path.GetFileNameWithoutExtension(recordingName);
        var invalidCharacters = Path.GetInvalidFileNameChars();
        var stem = new string(name.Select(character =>
            character == '.' || invalidCharacters.Contains(character) ? '_' : character).ToArray()).Trim();
        if (stem.Length == 0)
            stem = "录音";
        stem = UnifiedArchiveLayout.CleanTitle(stem);

        return Path.Combine(Path.GetFullPath(outputDirectory), ArchiveName, $"{stem}_{meetingId:N}");
    }

    internal string? Save(string outputDirectory, DateOnly? meetingDay, string title, MinutesVersion version,
        TimeOnly? startTime = null, long? durationMs = null)
    {
        if (version.IsPartial)
            return null;

        var root = ArchiveRoot(outputDirectory);
        var requested = RequestedLocation(meetingDay, startTime, title);
        var content = ArchiveContent.For(version);
        lock (Gate)
        {
            var entries = ReadIndex();
            var previous = FindEntry(entries, root, version.MeetingId);
            if (previous is null && FindExistingHtml(entries, root, requested, content.Digests, version.MeetingId) is { } old)
                previous = new(root, version.MeetingId, old, new(old, content.Digests, default), []);
            return StoreHtml(entries, root, version.MeetingId, requested, previous, content);
        }
    }

    internal string? Find(string outputDirectory, DateOnly? meetingDay, string title, MinutesVersion version,
        string? legacyDirectory = null, TimeOnly? startTime = null, long? durationMs = null, MinutesArtifact? savedArtifact = null)
    {
        if (version.IsPartial)
            return null;

        var root = ArchiveRoot(outputDirectory);
        var requested = RequestedLocation(meetingDay, startTime, title);
        lock (Gate)
        {
            var entries = ReadIndex();
            var previous = FindEntry(entries, root, version.MeetingId);
            if (previous is not null)
            {
                if (!Directory.Exists(root) || !IsPlainPath(root)) return null;
                if (SameLocation(previous.Current.Location, requested)
                    && previous.Current.Before == default && previous.Retired.Length == 0
                    && File.Exists(HtmlPath(root, previous.Current.Location)))
                    return root;

                foreach (var source in previous.Retired.Prepend(previous.Current))
                    if (ReadOwnedHtml(root, source) is { } bytes)
                        return StoreHtml(entries, root, version.MeetingId, requested, previous, bytes);
                return root;
            }

            var digests = ArchiveContent.For(version).Digests;
            var match = FindExistingHtml(entries, root, requested, digests, version.MeetingId);
            if (match is null && savedArtifact is not null)
            {
                var saved = new ArchiveDigests(Digest(savedArtifact.Html), null);
                if (saved != digests)
                {
                    digests = saved;
                    match = FindExistingHtml(entries, root, requested, saved, version.MeetingId);
                }
            }
            if (match is null) return null;
            var target = new ArchiveTarget(match, digests, default);
            return ReadOwnedHtml(root, target) is { } owned
                ? StoreHtml(entries, root, version.MeetingId, requested, new(root, version.MeetingId, match, target, []), owned)
                : null;
        }
    }

    private string StoreHtml(List<ArchiveEntry> entries, string root, Guid id, ArchiveLocation requested,
        ArchiveEntry? previous, ArchiveContent content)
    {
        var location = SelectLocation(entries, root, requested, content.Digests, previous, id);
        var existing = ReadDigests(root, location);
        if (!CanUse(existing, content.Digests, TrackedTarget(previous, location), previous is null))
            throw new IOException("会议纪要归档文件已被其他程序修改。");
        if (previous is not null && entries.Contains(previous)
            && SameLocation(previous.Current.Location, location)
            && previous.Current.Digests.Html == content.Digests.Html
            && previous.Current.Before == default
            && previous.Retired.Length == 0 && existing.Html == content.Digests.Html)
            return root;

        List<ArchiveTarget> retired = previous?.Retired.ToList() ?? [];
        if (previous is not null && !SameLocation(previous.Current.Location, location))
            retired.Add(previous.Current);
        retired.RemoveAll(target => SameLocation(target.Location, location));

        var target = new ArchiveTarget(location, content.Digests, existing);
        var pending = new ArchiveEntry(root, id, requested, target, retired.ToArray());
        WriteEntry(entries, previous, pending);
        WriteIfChanged(HtmlPath(root, location), content.Html, content.Digests.Html!, existing.Html);
        if (retired.Count > 0 && ReadDigests(root, location).Html != content.Digests.Html)
            throw new IOException("新归档文件校验失败，原归档已保留。");
        foreach (var old in retired)
        {
            var oldPath = HtmlPath(root, old.Location);
            DeleteIfOwned(oldPath, old.Digests.Html, old.Before.Html);
            DeleteEmpty(Path.GetDirectoryName(oldPath)!);
            if (!FileNames.Equals(old.Location.Week, location.Week))
                DeleteEmpty(Path.Combine(root, old.Location.Week));
        }
        WriteEntry(entries, pending, pending with { Current = target with { Before = default }, Retired = [] });
        return root;
    }

    private static ArchiveContent? ReadOwnedHtml(string root, ArchiveTarget target)
    {
        if (target.Digests.Html is null or DirectoryDigest
            || ReadDigests(root, target.Location).Html != target.Digests.Html)
            return null;
        var html = File.ReadAllBytes(HtmlPath(root, target.Location));
        var content = ArchiveContent.FromBytes(html);
        return content.Digests.Html == target.Digests.Html ? content : null;
    }

    internal string? ResolveTargetPath(string directory, Guid meetingId)
    {
        if (!Directory.Exists(directory) || !IsPlainPath(directory)) return null;
        string? html = null;
        lock (Gate)
        {
            if (FindEntry(ReadIndex(), Path.GetFullPath(directory), meetingId) is { } entry)
                html = HtmlPath(entry.Root, entry.Current.Location);
        }
        if (html is null)
            html = Path.Combine(directory, ArchiveName + ".html");
        if (File.Exists(html) && IsPlainPath(html)) return html;
        var folder = Path.GetDirectoryName(html);
        if (folder is not null && Directory.Exists(folder) && IsPlainPath(folder)) return folder;
        return directory;
    }

    internal void Retire(Guid meetingId)
    {
        lock (Gate)
        {
            var entries = ReadIndex();
            var removed = entries.FindAll(entry => entry.MeetingId == meetingId);
            if (removed.Count == 0) return;
            foreach (var entry in removed)
                foreach (var target in entry.Retired.Prepend(entry.Current))
                {
                    var htmlPath = HtmlPath(entry.Root, target.Location);
                    DeleteIfOwned(htmlPath, target.Digests.Html, target.Before.Html);
                    DeleteEmpty(Path.GetDirectoryName(htmlPath)!);
                    DeleteEmpty(Path.Combine(entry.Root, target.Location.Week));
                }
            entries.RemoveAll(entry => entry.MeetingId == meetingId);
            AtomicFile.WriteAllText(indexPath, JsonSerializer.Serialize(entries));
        }
    }

    internal string SavePreview(MinutesVersion version)
    {
        var file = PreviewPath(version.Id);
        var digestPath = Path.ChangeExtension(file, ".sha256");
        if (!IsPlainPath(file) || !IsPlainPath(digestPath)) throw new IOException("纪要预览路径已被链接占用。");
        AtomicFile.WriteAllText(digestPath, Digest(version.Artifact.Html));
        AtomicFile.WriteAllText(file, version.Artifact.Html);
        return file;
    }

    internal bool HasLegacyPreview(Guid id) => File.Exists(PreviewPath(id))
        && !File.Exists(Path.ChangeExtension(PreviewPath(id), ".sha256")) && IsPlainPath(PreviewPath(id));

    internal void RetirePreview(MinutesVersion version, params string[] presentedHtml)
    {
        var file = PreviewPath(version.Id);
        var digestPath = Path.ChangeExtension(file, ".sha256");
        var digest = File.Exists(digestPath) && IsPlainPath(digestPath) && new FileInfo(digestPath).Length == 64
            ? File.ReadAllText(digestPath) : null;
        if (File.Exists(file) && IsPlainPath(file) && ReadDigest(file) is { } existing
            && (digest == existing || Digest(version.Artifact.Html) == existing || presentedHtml.Any(html => Digest(html) == existing)))
            File.Delete(file);
        if (digest is not null && digest.All(Uri.IsHexDigit)) File.Delete(digestPath);
    }

    private string PreviewPath(Guid id) => Path.Combine(dataRoot, "minutes-preview", id.ToString("N") + ".html");
    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static bool IsPlainPath(string path) => FileNames.Equals(Path.GetFullPath(path), PathPolicy.Normalize(path));
    private static string ArchiveRoot(string outputDirectory) => Path.GetFullPath(outputDirectory);

    internal static string FileStem(DateOnly? meetingDay, TimeOnly? startTime, long? durationMs, string title) =>
        $"{UnifiedArchiveLayout.FilePrefix(meetingDay, title)}_会议纪要";

    private static ArchiveLocation RequestedLocation(DateOnly? meetingDay, TimeOnly? startTime, string title) =>
        new(UnifiedArchiveLayout.WeekBucket(meetingDay),
            UnifiedArchiveLayout.FolderStem(meetingDay, startTime, title),
            UnifiedArchiveLayout.MinutesFileName(meetingDay, title));

    private static ArchiveLocation SelectLocation(List<ArchiveEntry> entries, string root, ArchiveLocation requested,
        ArchiveDigests content, ArchiveEntry? previous, Guid meetingId)
    {
        var weekDir = Path.Combine(root, requested.Week);
        if (!IsPlainPath(weekDir))
            throw new IOException("会议纪要归档目录已被链接占用。");

        if (previous is not null && MatchesRequest(previous.Current.Location, requested)
            && CanWrite(entries, root, previous.Current.Location, content, previous, meetingId))
            return previous.Current.Location;

        if (CanWrite(entries, root, requested, content, previous, meetingId))
            return requested;

        for (var number = 2; ; number++)
        {
            var collision = requested with { Stem = FormattableString.Invariant($"{requested.Stem}-{number:00}") };
            if (CanWrite(entries, root, collision, content, previous, meetingId))
                return collision;
        }
    }

    private static bool MatchesRequest(ArchiveLocation location, ArchiveLocation requested)
    {
        if (!FileNames.Equals(location.Week, requested.Week)) return false;
        if (!FileNames.Equals(location.EffectiveFileName, requested.EffectiveFileName)) return false;
        if (FileNames.Equals(location.Stem, requested.Stem)) return true;
        return location.Stem.StartsWith(requested.Stem + "-", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(location.Stem.AsSpan(requested.Stem.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var suffix)
            && suffix >= 2;
    }

    private static ArchiveLocation? FindExistingHtml(List<ArchiveEntry> entries, string root, ArchiveLocation requested,
        ArchiveDigests content, Guid meetingId) =>
        IsAvailable(entries, root, requested, meetingId) && ReadDigests(root, requested).Html == content.Html
            ? requested
            : null;

    private static bool CanWrite(List<ArchiveEntry> entries, string root, ArchiveLocation location, ArchiveDigests content,
        ArchiveEntry? own, Guid meetingId) =>
        IsAvailable(entries, root, location, meetingId)
        && CanUse(ReadDigests(root, location), content, TrackedTarget(own, location), own is null);

    private static ArchiveTarget? TrackedTarget(ArchiveEntry? entry, ArchiveLocation location) =>
        entry is not null && SameLocation(entry.Current.Location, location) ? entry.Current
            : entry?.Retired.FirstOrDefault(candidate => SameLocation(candidate.Location, location));

    private static bool CanUse(ArchiveDigests existing, ArchiveDigests content, ArchiveTarget? tracked, bool allowAdoption) =>
        tracked is null ? existing.Html is null || allowAdoption && existing.Html == content.Html
            : CanReplace(existing.Html, content.Html, tracked.Digests.Html, tracked.Before.Html);

    private static bool CanReplace(string? existing, string? desired, string? recorded, string? before) =>
        existing is null || existing == desired || existing == recorded || existing == before;

    private static bool IsAvailable(List<ArchiveEntry> entries, string root, ArchiveLocation location, Guid meetingId) =>
        !entries.Any(entry => entry.MeetingId != meetingId && FileNames.Equals(entry.Root, root)
            && (SameLocation(entry.Current.Location, location) || entry.Retired.Any(old => SameLocation(old.Location, location))));

    private static bool SameLocation(ArchiveLocation left, ArchiveLocation right) =>
        FileNames.Equals(left.Week, right.Week)
        && FileNames.Equals(left.Stem, right.Stem)
        && FileNames.Equals(left.EffectiveFileName, right.EffectiveFileName);

    private static ArchiveEntry? FindEntry(List<ArchiveEntry> entries, string root, Guid meetingId) =>
        entries.Find(entry => entry.MeetingId == meetingId && FileNames.Equals(entry.Root, root));

    private List<ArchiveEntry> ReadIndex()
    {
        try
        {
            if (!IsPlainPath(indexPath)) throw new IOException("会议纪要归档索引路径已被链接占用。");
            var entries = JsonSerializer.Deserialize<List<ArchiveEntry>>(File.ReadAllText(indexPath));
            if (entries is null || entries.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Root)
                || !Path.IsPathFullyQualified(entry.Root) || !FileNames.Equals(Path.GetFullPath(entry.Root), entry.Root)
                || entry.Requested is null || entry.Current is null
                || entry.Retired is null || !IsSafeLocation(entry.Requested) || !IsSafeLocation(entry.Current.Location)
                || entry.Retired.Any(old => old is null || !IsSafeLocation(old.Location))))
                throw new IOException("会议纪要归档索引内容无效。");
            return entries;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (JsonException error) { throw new IOException("会议纪要归档索引内容无效。", error); }
    }

    private static bool IsSafeLocation(ArchiveLocation? location) => location is not null
        && IsSafeComponent(location.Week) && IsSafeComponent(location.Stem)
        && (location.FileName is null || IsSafeComponent(location.FileName));

    private static bool IsSafeComponent(string? segment) => !string.IsNullOrWhiteSpace(segment) && segment is not ("." or "..")
        && segment == segment.TrimEnd(' ', '.')
        && !segment.Any(character => char.IsControl(character) || InvalidFileCharacters.Contains(character));

    private void WriteEntry(List<ArchiveEntry> entries, ArchiveEntry? previous, ArchiveEntry current)
    {
        if (previous is not null)
            entries.Remove(previous);
        entries.Add(current);
        AtomicFile.WriteAllText(indexPath, JsonSerializer.Serialize(entries));
    }

    private static string HtmlPath(string root, ArchiveLocation location) =>
        Path.Combine(root, location.Week, location.Stem, location.EffectiveFileName);

    private static ArchiveDigests ReadDigests(string root, ArchiveLocation location) =>
        new(ReadDigest(HtmlPath(root, location)), null);

    private static string? ReadDigest(string path)
    {
        if (!IsPlainPath(path) || Directory.Exists(path))
            return DirectoryDigest;
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void WriteIfChanged(string path, byte[] content, string desired, string? before)
    {
        var existing = ReadDigest(path);
        if (existing == desired && existing == before)
            return;
        if (existing == DirectoryDigest || existing != before)
            throw new IOException("会议纪要归档文件已被其他程序修改。" + path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            if (ReadDigest(path) != before) throw new IOException("会议纪要归档文件已被其他程序修改。" + path);
            File.Move(temporary, path, overwrite: before is not null);
        }
        finally { if (IsPlainPath(temporary) && File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void DeleteIfOwned(string path, string? recorded, string? before)
    {
        if (!File.Exists(path) || !IsPlainPath(path)) return;
        var existing = ReadDigest(path);
        if (existing is not null && existing != DirectoryDigest && (existing == recorded || existing == before))
            File.Delete(path);
    }

    private static void DeleteEmpty(string directory)
    {
        if (!Directory.Exists(directory)) return;
        try { Directory.Delete(directory, recursive: false); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record ArchiveLocation(string Week, string Stem, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FileName = null)
    {
        [JsonIgnore] public string EffectiveFileName => string.IsNullOrWhiteSpace(FileName) ? Stem + ".html" : FileName;
    }
    private readonly record struct ArchiveDigests(string? Html, string? Text);
    private sealed record ArchiveTarget(ArchiveLocation Location, ArchiveDigests Digests, ArchiveDigests Before);
    private sealed record ArchiveEntry(string Root, Guid MeetingId, ArchiveLocation Requested, ArchiveTarget Current, ArchiveTarget[] Retired);
    private sealed record ArchiveContent(byte[] Html, ArchiveDigests Digests)
    {
        internal static ArchiveContent FromBytes(byte[] html) => new(html, new(Convert.ToHexString(SHA256.HashData(html)), null));
        internal static ArchiveContent For(MinutesVersion version) => FromBytes(Encoding.UTF8.GetBytes(version.Artifact.Html));
    }
}
