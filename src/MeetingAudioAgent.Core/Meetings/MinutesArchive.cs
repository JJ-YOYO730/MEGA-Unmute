using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeetingAudioAgent.Core.Export;
using MeetingAudioAgent.Core.Intake;

namespace MeetingAudioAgent.Core.Meetings;

internal sealed partial class MinutesArchive(string dataRoot)
{
    private const string ArchiveName = "会议纪要";
    private const string InvalidFileCharacters = "\\/:*?\"<>|";
    private const string DirectoryDigest = "directory";
    private static object Gate => MeetingArchiveFolders.Gate;
    private static readonly StringComparer FileNames = StringComparer.OrdinalIgnoreCase;
    private string indexPath => Path.Combine(dataRoot, "minutes-archive-index.json");

    internal IEnumerable<MeetingArchiveFolders.Slot> Reservations()
    {
        foreach (var entry in ReadIndex().Where(e => e.Current.Location.FileName is not null))
        {
            var current = entry.Current.Location;
            yield return new(entry.MeetingId, entry.Root, current.Week, current.Stem, entry.Requested.Stem, true);
            foreach (var old in entry.Retired)
                yield return new(entry.MeetingId, entry.Root, old.Location.Week, old.Location.Stem, old.Location.Stem, false);
        }
    }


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

    // An unchanged, already indexed version may predate the shared folder scheme.
    // A startup scan should leave it at its verified location. An explicit refresh, title
    // change, or a new version can then reconcile this meeting without touching other IDs.
    internal string? ExistingLocation(string outputDirectory, MinutesVersion version)
    {
        var root = ArchiveRoot(outputDirectory);
        lock (Gate)
        {
            var entry = ReadEntry(root, version.MeetingId);
            if (entry is null || entry.Retired.Length != 0 || entry.Current.Before != default
                || entry.Current.Digests.Html != ArchiveContent.For(version).Digests.Html) return null;
            return ReadDigests(root, entry.Current.Location).Html == entry.Current.Digests.Html ? root : null;
        }
    }

    internal string? Save(string outputDirectory, DateOnly? meetingDay, string title, MinutesVersion version,
        TimeOnly? startTime = null, long? durationMs = null, IEnumerable<string>? ownedRaw = null)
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
            return StoreHtml(entries, root, version.MeetingId, requested, previous, content, ownedRaw);
        }
    }

    internal string? Find(string outputDirectory, DateOnly? meetingDay, string title, MinutesVersion version,
        string? legacyDirectory = null, TimeOnly? startTime = null, long? durationMs = null, MinutesArtifact? savedArtifact = null,
        Func<MinutesVersion>? presentIfNeeded = null)
    {
        if (version.IsPartial)
            return null;

        var root = ArchiveRoot(outputDirectory);
        var requested = RequestedLocation(meetingDay, startTime, title);
        if (presentIfNeeded is not null)
        {
            // The stable old-template branch only inspects the existing location. Defer the
            // frozen transcript and speaker map until required, and keep SQLite outside Gate.
            lock (Gate)
                if (TryReuseTracked(root, requested, ReadEntry(root, version.MeetingId), out var existing))
                    return existing;
            version = presentIfNeeded();
        }
        lock (Gate)
        {
            // Re-read after presentation. A migration must always use a fresh writable index.
            var entries = ReadIndex();
            var previous = FindEntry(entries, root, version.MeetingId);
            if (TryReuseTracked(root, requested, previous, out var existing)) return existing;
            if (previous is not null)
            {
                foreach (var source in previous.Retired.Prepend(previous.Current))
                    if (ReadOwnedHtml(root, source) is { } bytes)
                        return StoreHtml(entries, root, version.MeetingId, requested, previous, bytes);
                var prior = HtmlPath(root, previous.Current.Location);
                return File.Exists(prior) && IsPlainPath(prior) ? root : null;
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
            if (match is null)
            {
                var source = FindLegacyContent(entries, root, version, meetingDay, startTime, legacyDirectory, savedArtifact);
                return source is null ? null : StoreHtml(entries, root, version.MeetingId, requested, null, source);
            }
            var target = new ArchiveTarget(match, digests, default);
            return ReadOwnedHtml(root, target) is { } owned
                ? StoreHtml(entries, root, version.MeetingId, requested, new(root, version.MeetingId, match, target, []), owned)
                : null;
        }
    }

    private static bool TryReuseTracked(string root, ArchiveLocation requested, ArchiveEntry? previous, out string? result)
    {
        result = null;
        if (previous is null) return false;
        if (previous.Hidden || !Directory.Exists(root) || !IsPlainPath(root)) return true;
        if (!SameLocation(previous.Current.Location, requested) || previous.Current.Before != default
            || previous.Retired.Length != 0) return false;
        var html = HtmlPath(root, previous.Current.Location);
        if (!File.Exists(html) || !IsPlainPath(html)) return false;
        result = root;
        return true;
    }

    private string StoreHtml(List<ArchiveEntry> entries, string root, Guid id, ArchiveLocation requested,
        ArchiveEntry? previous, ArchiveContent content, IEnumerable<string>? ownedRaw = null)
    {
        var location = SelectLocation(entries, root, requested, content.Digests, previous, id, ownedRaw);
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
        var edited = previous?.Edited?.Where(item => !SameLocation(item, location) && File.Exists(HtmlPath(root, item)))
            .ToList() ?? [];
        var pending = new ArchiveEntry(root, id, requested, target, retired.ToArray()) { Edited = edited.ToArray() };
        WriteEntry(entries, previous, pending);
        WriteIfChanged(HtmlPath(root, location), content.Html, content.Digests.Html!, existing.Html);
        if (retired.Count > 0 && ReadDigests(root, location).Html != content.Digests.Html)
            throw new IOException("新归档文件校验失败，原归档已保留。");
        foreach (var old in retired)
        {
            var oldPath = HtmlPath(root, old.Location);
            DeleteIfOwned(oldPath, old.Digests.Html, old.Before.Html);
            if (File.Exists(oldPath)) edited.Add(old.Location);
            DeleteEmpty(Path.GetDirectoryName(oldPath)!);
            if (!FileNames.Equals(old.Location.Week, location.Week))
                UnifiedArchiveLayout.DeleteEmptyBucket(root, old.Location.Week);
        }
        WriteEntry(entries, pending, pending with { Current = target with { Before = default }, Retired = [], Edited = edited.Distinct().ToArray() });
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

    internal (string? FilePath, string? DirectoryPath, string? Warning) Inspect(Guid id, string directory)
    {
        lock (Gate)
        {
            var target = ResolveTargetPath(directory, id);
            if (target is null) return (null, null, "纪要归档目录不可用，请检查保存位置。");
            if (!File.Exists(target)) return (null, target, "纪要文件缺失，可打开归档目录核对。");
            var folder = Path.GetDirectoryName(target);
            var entry = FindEntry(ReadIndex(), Path.GetFullPath(directory), id);
            if (entry is null) return (target, folder, null);
            if (ReadDigest(target) != entry.Current.Digests.Html)
                return (null, folder, "纪要文件已被外部修改，请核对归档目录。");
            var edited = entry.Edited?.Select(location => HtmlPath(entry.Root, location)).FirstOrDefault(File.Exists);
            var warning = edited is not null ? $"已保留手工修改的旧纪要，可能含已排除的内容。请核对 {edited}"
                : entry.Retired.Length > 0 ? "旧纪要待清理，请解除文件占用。" : null;
            return (target, folder, warning);
        }
    }

    internal string? ResolveTargetPath(string directory, Guid meetingId)
    {
        if (!Directory.Exists(directory) || !IsPlainPath(directory)) return null;
        string? html = null;
        lock (Gate)
        {
            if (ReadEntry(Path.GetFullPath(directory), meetingId) is { Hidden: false } entry)
                html = HtmlPath(entry.Root, entry.Current.Location);
        }
        if (html is null)
            html = Path.Combine(directory, ArchiveName + ".html");
        if (File.Exists(html) && IsPlainPath(html)) return html;
        if (FileNames.Equals(Path.GetFileName(html), ArchiveName + ".html") &&
            File.Exists(Path.ChangeExtension(html, ".txt")) && IsPlainPath(Path.ChangeExtension(html, ".txt")))
            return Path.ChangeExtension(html, ".txt");
        var folder = Path.GetDirectoryName(html);
        if (folder is not null && Directory.Exists(folder) && IsPlainPath(folder)) return folder;
        for (var bucket = folder is null ? null : Path.GetDirectoryName(folder);
             bucket is not null && !FileNames.Equals(bucket, directory) && PathPolicy.IsWithin(bucket, directory);
             bucket = Path.GetDirectoryName(bucket))
            if (Directory.Exists(bucket) && IsPlainPath(bucket)) return bucket;
        return directory;
    }

    // An exclusion hides the managed file immediately. Keep a reference to manual
    // copies across refresh/restart, without retaining authority to delete them.
    // A permanent library purge forgets these references as well.
    internal string? Retire(Guid meetingId, bool rememberEdits = false)
    {
        lock (Gate)
        {
            var entries = ReadIndex();
            var removed = entries.FindAll(entry => entry.MeetingId == meetingId);
            if (removed.Count == 0) return null;
            string? kept = null;
            foreach (var entry in removed)
            {
                entries.Remove(entry);
                var edited = (entry.Edited ?? []).Where(loc => File.Exists(HtmlPath(entry.Root, loc))).ToList();
                if (edited.Count > 0) kept ??= HtmlPath(entry.Root, edited[0]);
                var legacy = new List<ArchiveTarget>();
                foreach (var target in entry.Retired.Prepend(entry.Current))
                {
                    if (target.Location.FileName is null)
                    {
                        var (html, text) = LegacyPair(entry.Root, target.Location);
                        DeleteIfOwned(text, target.Digests.Text, target.Before.Text);
                        DeleteIfOwned(html, target.Digests.Html, target.Before.Html);
                        if (File.Exists(html) || File.Exists(text))
                        {
                            kept ??= File.Exists(html) ? html : text;
                            legacy.Add(new(target.Location, default, default));
                        }
                        continue;
                    }
                    var htmlPath = HtmlPath(entry.Root, target.Location);
                    DeleteIfOwned(htmlPath, target.Digests.Html, target.Before.Html);
                    if (File.Exists(htmlPath))
                    {
                        kept ??= htmlPath;
                        edited.Add(target.Location);
                    }
                    DeleteEmpty(Path.GetDirectoryName(htmlPath)!);
                    UnifiedArchiveLayout.DeleteEmptyBucket(entry.Root, target.Location.Week);
                }
                if (!rememberEdits) continue;
                if (edited.Count > 0)
                    entries.Add(entry with { Current = new(edited[0], default, default), Retired = [],
                        Edited = edited.Distinct().ToArray(), Hidden = true });
                else if (legacy.Count > 0)
                    entries.Add(entry with { Current = legacy[0], Retired = legacy.Skip(1).ToArray(), Hidden = true });
            }
            AtomicFile.WriteAllText(indexPath, JsonSerializer.Serialize(entries));
            return kept;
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
        new(UnifiedArchiveLayout.DayBucket(meetingDay),
            UnifiedArchiveLayout.FolderStem(meetingDay, startTime, title),
            UnifiedArchiveLayout.MinutesName);

    private ArchiveLocation SelectLocation(List<ArchiveEntry> entries, string root, ArchiveLocation requested,
        ArchiveDigests content, ArchiveEntry? previous, Guid meetingId, IEnumerable<string>? ownedRaw)
    {
        var weekDir = Path.Combine(root, requested.Week);
        if (!IsPlainPath(weekDir) || File.Exists(weekDir) || File.Exists(Path.GetDirectoryName(weekDir)))
            throw new IOException("会议纪要归档目录已被文件或链接占用。");
        var folders = new MeetingArchiveFolders(dataRoot, root, meetingId, ownedRaw);
        foreach (var stem in folders.Candidates(requested.Week, requested.Stem))
        {
            var location = requested with { Stem = stem };
            if (previous is not null && SameLocation(previous.Requested, requested) &&
                FileNames.Equals(previous.Current.Location.Stem, stem) &&
                CanWrite(entries, root, previous.Current.Location, content, previous, meetingId))
                return previous.Current.Location;
            if (CanWrite(entries, root, location, content, previous, meetingId)) return location;
            // A user-edited HTML remains beside this meeting. It must never force its text into another meeting.
            if (previous is null || !FileNames.Equals(previous.Current.Location.Stem, stem)) continue;
            for (var n = 2; n <= 10000; n++)
            {
                var alternative = location with { FileName = MeetingArchiveFolders.NumberedFile(requested.EffectiveFileName, n) };
                if (CanWrite(entries, root, alternative, content, previous, meetingId)) return alternative;
            }
        }
        throw new IOException("无法安全分配纪要归档目录。");
    }

    private ArchiveLocation? FindExistingHtml(List<ArchiveEntry> entries, string root, ArchiveLocation requested,
        ArchiveDigests content, Guid meetingId) =>
        new MeetingArchiveFolders(dataRoot, root, meetingId).CanUse(requested.Week, requested.Stem, allowUntracked: true)
        && IsAvailable(entries, root, requested, meetingId) && ReadDigests(root, requested).Html == content.Html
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
        entries.Find(entry => entry.Current.Location.FileName is not null && entry.MeetingId == meetingId && FileNames.Equals(entry.Root, root));

    private FileStream? OpenIndex()
    {
        try
        {
            if (!IsPlainPath(indexPath)) throw new IOException("会议纪要归档索引路径已被链接占用。");
            return File.OpenRead(indexPath);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private List<ArchiveEntry> ReadIndex()
    {
        using var stream = OpenIndex();
        return stream is null ? [] : ParseIndex(stream);
    }

    private static List<ArchiveEntry> ParseIndex(Stream stream)
    {
        try
        {
            using var reader = new StreamReader(stream);
            var entries = JsonSerializer.Deserialize<List<ArchiveEntry>>(reader.ReadToEnd());
            if (entries is null || entries.Any(entry => entry is null || entry.MeetingId == Guid.Empty || string.IsNullOrWhiteSpace(entry.Root)
                || !Path.IsPathFullyQualified(entry.Root) || !FileNames.Equals(Path.GetFullPath(entry.Root), entry.Root)
                || entry.Requested is null || entry.Current is null
                || entry.Retired is null || !IsSafeLocation(entry.Requested) || !IsSafeLocation(entry.Current.Location)
                || entry.Edited?.Any(item => !IsSafeLocation(item)) == true
                || entry.Retired.Any(old => old is null || !IsSafeLocation(old.Location))))
                throw new IOException("会议纪要归档索引内容无效。");
            return entries;
        }
        catch (JsonException error) { throw new IOException("会议纪要归档索引内容无效。", error); }
    }

    private static bool IsSafeLocation(ArchiveLocation? location) => location is not null
        && (IsSafeComponent(location.Week) || UnifiedArchiveLayout.IsDayBucket(location.Week)) && IsSafeComponent(location.Stem)
        && (location.FileName is null || IsSafeComponent(location.FileName) && location.FileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase));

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
        if (!Directory.Exists(directory) || !IsPlainPath(directory)) return;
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
    private sealed record ArchiveEntry(string Root, Guid MeetingId, ArchiveLocation Requested, ArchiveTarget Current, ArchiveTarget[] Retired)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ArchiveLocation[]? Edited { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Hidden { get; init; }
    }
    private sealed record ArchiveContent(byte[] Html, ArchiveDigests Digests)
    {
        internal static ArchiveContent FromBytes(byte[] html) => new(html, new(Convert.ToHexString(SHA256.HashData(html)), null));
        internal static ArchiveContent For(MinutesVersion version) => FromBytes(Encoding.UTF8.GetBytes(version.Artifact.Html));
    }
}
