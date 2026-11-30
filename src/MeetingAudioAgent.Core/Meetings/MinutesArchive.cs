using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeetingAudioAgent.Core.Intake;

namespace MeetingAudioAgent.Core.Meetings;

internal sealed class MinutesArchive(string dataRoot)
{
    private const string ArchiveName = "会议纪要";
    private const string UnknownDate = "日期未知";
    private const string InvalidFileCharacters = "\\/:*?\"<>|";
    private const string ReplacementCharacters = "＼／：＊？＂＜＞｜";
    private const int MaximumTitleLength = 64;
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
        stem = LimitLength(stem);

        // Old archives are still available to users of earlier templates and builds.
        return Path.Combine(Path.GetFullPath(outputDirectory), ArchiveName, $"{stem}_{meetingId:N}");
    }

    internal string? Save(string outputDirectory, DateOnly? meetingDay, string title, MinutesVersion version,
        TimeOnly? startTime = null, long? durationMs = null)
    {
        if (version.IsPartial)
            return null;

        var root = ArchiveRoot(outputDirectory);
        var requested = RequestedLocation(meetingDay, startTime, durationMs, title);
        var lookup = LegacyLookup(requested, meetingDay, startTime, title);
        var content = ArchiveContent.For(version);
        lock (Gate)
        {
            var entries = ReadIndex();
            var previous = FindEntry(entries, root, version.MeetingId);
            if (previous is null && FindExistingPair(entries, root, requested, meetingDay, startTime, title, content.Digests, version.MeetingId) is { } old)
                previous = new(root, version.MeetingId, old, new(old, content.Digests, default), []);
            return StorePair(entries, root, version.MeetingId, requested, lookup, previous, content);
        }
    }

    internal string? Find(string outputDirectory, DateOnly? meetingDay, string title, MinutesVersion version,
        string? legacyDirectory = null, TimeOnly? startTime = null, long? durationMs = null, MinutesArtifact? savedArtifact = null)
    {
        if (version.IsPartial)
            return null;

        var root = ArchiveRoot(outputDirectory);
        var requested = RequestedLocation(meetingDay, startTime, durationMs, title);
        var lookup = LegacyLookup(requested, meetingDay, startTime, title);
        lock (Gate)
        {
            var entries = ReadIndex();
            var previous = FindEntry(entries, root, version.MeetingId);
            if (previous is not null)
            {
                if (!Directory.Exists(root) || !IsPlainPath(root)) return null;
                if (SameLocation(previous.Requested, lookup) && MatchesRequest(previous.Current.Location, requested, version.MeetingId)
                    && previous.Current.Before == default && previous.Retired.Length == 0) return root;
                // An interrupted migration may already have published just one of the two files.
                foreach (var source in previous.Retired.Prepend(previous.Current))
                    if (ReadOwnedPair(root, source) is { } bytes)
                        return StorePair(entries, root, version.MeetingId, requested, lookup, previous, bytes);
                return root;
            }

            var digests = ArchiveContent.For(version).Digests;
            var match = FindExistingPair(entries, root, requested, meetingDay, startTime, title, digests, version.MeetingId);
            if (match is null && savedArtifact is not null)
            {
                // Historic exports can precede name substitutions in today's reader or a revised TXT template.
                var html = Digest(savedArtifact.Html);
                foreach (var text in new[] { savedArtifact.PlainText, ApprovedMinutesTemplate.CurrentPlainText(savedArtifact) }.Distinct(StringComparer.Ordinal))
                {
                    var saved = new ArchiveDigests(html, Digest(text));
                    if (digests == saved) continue;
                    digests = saved;
                    match = FindExistingPair(entries, root, requested, meetingDay, startTime, title, saved, version.MeetingId);
                    if (match is not null) break;
                }
            }
            if (match is null && legacyDirectory is not null)
            {
                digests = new(ReadDigest(Path.Combine(legacyDirectory, ArchiveName + ".html")),
                    ReadDigest(Path.Combine(legacyDirectory, ArchiveName + ".txt")));
                if (digests.Html is not (null or DirectoryDigest) && digests.Text is not (null or DirectoryDigest))
                    match = FindExistingPair(entries, root, requested, meetingDay, startTime, title, digests, version.MeetingId);
            }
            if (match is null) return null;
            var target = new ArchiveTarget(match, digests, default);
            return ReadOwnedPair(root, target) is { } owned
                ? StorePair(entries, root, version.MeetingId, requested, lookup, new(root, version.MeetingId, match, target, []), owned) : null;
        }
    }

    private string StorePair(List<ArchiveEntry> entries, string root, Guid id, ArchiveLocation requested, ArchiveLocation lookup,
        ArchiveEntry? previous, ArchiveContent content)
    {
        var location = SelectLocation(entries, root, requested, content.Digests, previous, id);
        var existing = ReadDigests(root, location);
        if (!CanUse(existing, content.Digests, TrackedTarget(previous, location), previous is null))
            throw new IOException("会议纪要归档文件已被其他程序修改。");
        if (previous is not null && entries.Contains(previous) && previous.Requested == lookup && previous.Current.Location == location
            && previous.Current.Digests == content.Digests && previous.Current.Before == default
            && previous.Retired.Length == 0 && existing == content.Digests) return root;

        List<ArchiveTarget> retired = previous?.Retired.ToList() ?? [];
        if (previous is not null && !SameLocation(previous.Current.Location, location))
            retired.Add(previous.Current);
        retired.RemoveAll(target => SameLocation(target.Location, location));

        // Reserve both paths before publishing, so a retry can identify a partially copied pair.
        var target = new ArchiveTarget(location, content.Digests, existing);
        var pending = new ArchiveEntry(root, id, lookup, target, retired.ToArray());
        WriteEntry(entries, previous, pending);
        WriteIfChanged(HtmlPath(root, location), content.Html, content.Digests.Html!, existing.Html);
        WriteIfChanged(TextPath(root, location), content.Text, content.Digests.Text!, existing.Text);
        if (retired.Count > 0 && ReadDigests(root, location) != content.Digests)
            throw new IOException("新归档文件校验失败，原归档已保留。");
        foreach (var old in retired)
        {
            DeleteIfOwned(HtmlPath(root, old.Location), old.Digests.Html, old.Before.Html);
            DeleteIfOwned(TextPath(root, old.Location), old.Digests.Text, old.Before.Text);
        }
        WriteEntry(entries, pending, pending with { Current = target with { Before = default }, Retired = [] });
        return root;
    }

    private static ArchiveContent? ReadOwnedPair(string root, ArchiveTarget target)
    {
        if (target.Digests.Html is null or DirectoryDigest || target.Digests.Text is null or DirectoryDigest
            || ReadDigests(root, target.Location) != target.Digests) return null;
        var html = File.ReadAllBytes(HtmlPath(root, target.Location));
        var text = File.ReadAllBytes(TextPath(root, target.Location));
        var content = ArchiveContent.FromBytes(html, text);
        return content.Digests == target.Digests ? content : null;
    }

    internal string? ResolveTargetPath(string directory, Guid meetingId)
    {
        if (!Directory.Exists(directory) || !IsPlainPath(directory)) return null;
        string html, text;
        if (FileNames.Equals(Path.GetFileName(directory), ArchiveName))
        {
            lock (Gate)
            {
                if (FindEntry(ReadIndex(), directory, meetingId) is not { } entry) return directory;
                html = HtmlPath(directory, entry.Current.Location);
                text = TextPath(directory, entry.Current.Location);
            }
        }
        else
        {
            html = Path.Combine(directory, ArchiveName + ".html");
            text = Path.Combine(directory, ArchiveName + ".txt");
        }
        if (File.Exists(html) && IsPlainPath(html)) return html;
        if (File.Exists(text) && IsPlainPath(text)) return text;
        var htmlWeek = Path.GetDirectoryName(html)!;
        var textWeek = Path.GetDirectoryName(text)!;
        if (Directory.Exists(htmlWeek) && IsPlainPath(htmlWeek)) return htmlWeek;
        if (Directory.Exists(textWeek) && IsPlainPath(textWeek)) return textWeek;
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
                    DeleteIfOwned(HtmlPath(entry.Root, target.Location), target.Digests.Html, target.Before.Html);
                    DeleteIfOwned(TextPath(entry.Root, target.Location), target.Digests.Text, target.Before.Text);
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
        // Displayed HTML can include local speaker names that differ from the stored version.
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

    private static string ArchiveRoot(string outputDirectory) => Path.Combine(Path.GetFullPath(outputDirectory), ArchiveName);

    private static string SafeTitle(string title)
    {
        var safeTitle = LimitLength(new string(title.Select(character =>
        {
            var index = InvalidFileCharacters.IndexOf(character);
            return index >= 0 ? ReplacementCharacters[index] : char.IsControl(character) ? '_' : character;
        }).ToArray()).Trim(' ', '.')).TrimEnd(' ', '.');
        return safeTitle.Length == 0 ? "未命名会议" : safeTitle;
    }

    internal static string FileStem(DateOnly? meetingDay, TimeOnly? startTime, long? durationMs, string title)
    {
        var stamp = meetingDay is { } day ? day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : UnknownDate;
        if (meetingDay.HasValue && startTime is { } time) stamp += "-" + time.ToString("HHmm", CultureInfo.InvariantCulture);
        if (durationMs is > 0)
        {
            var ms = durationMs.Value;
            if (ms < 60_000)
                stamp += FormattableString.Invariant($"_{Math.Max(1, (ms + 500) / 1000)}s");
            else
            {
                var minutes = ms / 60_000 + (ms % 60_000 >= 30_000 ? 1 : 0);
                stamp += minutes < 60 ? FormattableString.Invariant($"_{minutes}m") : minutes % 60 == 0
                    ? FormattableString.Invariant($"_{minutes / 60}h") : FormattableString.Invariant($"_{minutes / 60}h{minutes % 60}m");
            }
        }
        return stamp + "_" + SafeTitle(title);
    }

    private static ArchiveLocation RequestedLocation(DateOnly? meetingDay, TimeOnly? startTime, long? durationMs, string title)
    {
        var stem = FileStem(meetingDay, startTime, durationMs, title);
        if (meetingDay is not { } day)
            return new(UnknownDate, stem);

        var monday = day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
        var sunday = monday.AddDays(Math.Min(6, DateOnly.MaxValue.DayNumber - monday.DayNumber));
        return new($"{DateName(monday)}至{DateName(sunday)}", stem);
    }

    private static string DateName(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // Previous versions look up Requested using the confirmed meeting day, then open Current.
    // A date inferred without a start time was previously archived under the unknown-date bucket.
    private static ArchiveLocation LegacyLookup(ArchiveLocation requested, DateOnly? day, TimeOnly? startTime, string title) =>
        day.HasValue && startTime.HasValue ? requested with { Stem = DateName(day.Value) + "_" + SafeTitle(title) }
            : new(UnknownDate, UnknownDate + "_" + SafeTitle(title));

    private static string LimitLength(string name) => name.Length <= MaximumTitleLength ? name
        : name[..(char.IsHighSurrogate(name[MaximumTitleLength - 1]) ? MaximumTitleLength - 1 : MaximumTitleLength)].TrimEnd();

    private static ArchiveLocation SelectLocation(List<ArchiveEntry> entries, string root, ArchiveLocation requested,
        ArchiveDigests content, ArchiveEntry? previous, Guid meetingId)
    {
        foreach (var format in new[] { "HTML", "TXT" })
            if (!IsPlainPath(Path.Combine(root, format, requested.Week)))
                throw new IOException("会议纪要归档目录已被链接占用。");
        if (previous is not null && MatchesRequest(previous.Current.Location, requested, meetingId)
            && CanWrite(entries, root, previous.Current.Location, content, previous, meetingId))
            return previous.Current.Location;

        if (CanWrite(entries, root, requested, content, previous, meetingId))
            return requested;

        var id = meetingId.ToString("N");
        var collision = requested with { Stem = $"{requested.Stem}_{id[..8]}" };
        for (var attempt = 0; !CanWrite(entries, root, collision, content, previous, meetingId); attempt++)
        {
            var suffix = attempt == 0 ? id : $"{id}_{attempt.ToString(CultureInfo.InvariantCulture)}";
            collision = requested with { Stem = $"{requested.Stem}_{suffix}" };
        }
        return collision;
    }

    private static bool MatchesRequest(ArchiveLocation location, ArchiveLocation requested, Guid meetingId)
    {
        if (!FileNames.Equals(location.Week, requested.Week)) return false;
        if (FileNames.Equals(location.Stem, requested.Stem)) return true;
        var id = meetingId.ToString("N");
        var full = requested.Stem + "_" + id;
        return FileNames.Equals(location.Stem, requested.Stem + "_" + id[..8]) || FileNames.Equals(location.Stem, full)
            || location.Stem.StartsWith(full + "_", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(location.Stem.AsSpan(full.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    private static ArchiveLocation? FindExistingPair(List<ArchiveEntry> entries, string root, ArchiveLocation requested,
        DateOnly? day, TimeOnly? startTime, string title, ArchiveDigests content, Guid meetingId)
    {
        bool Matches(ArchiveLocation location) => IsAvailable(entries, root, location, meetingId) && ReadDigests(root, location) == content;
        if (Matches(requested)) return requested;
        var prefix = (day is { } known ? DateName(known) : UnknownDate) + "_";
        var old = requested with { Stem = prefix + SafeTitle(title) };
        if (Matches(old)) return old;
        var dateOnly = day.HasValue && startTime is null;
        if (dateOnly)
        {
            var unknown = new ArchiveLocation(UnknownDate, UnknownDate + "_" + SafeTitle(title));
            if (Matches(unknown)) return unknown;
        }
        ArchiveLocation? match = null;
        var buckets = new List<(string Week, string Prefix)> { (requested.Week, prefix) };
        if (dateOnly) buckets.Add((UnknownDate, UnknownDate + "_"));
        foreach (var bucket in buckets)
        {
            var directory = Path.Combine(root, "HTML", bucket.Week);
            if (!Directory.Exists(directory) || !IsPlainPath(directory)) continue;
            foreach (var file in Directory.EnumerateFiles(directory, "*.html"))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                if (!stem.StartsWith(bucket.Prefix, StringComparison.Ordinal) || !IsSafeComponent(stem)) continue;
                var candidate = new ArchiveLocation(bucket.Week, stem);
                if (!Matches(candidate)) continue;
                if (match is not null) return null;
                match = candidate;
            }
        }
        return match;
    }

    private static bool CanWrite(List<ArchiveEntry> entries, string root, ArchiveLocation location, ArchiveDigests content,
        ArchiveEntry? own, Guid meetingId)
    {
        if (!IsAvailable(entries, root, location, meetingId))
            return false;

        return CanUse(ReadDigests(root, location), content, TrackedTarget(own, location), own is null);
    }

    private static ArchiveTarget? TrackedTarget(ArchiveEntry? entry, ArchiveLocation location) =>
        entry is not null && SameLocation(entry.Current.Location, location) ? entry.Current
            : entry?.Retired.FirstOrDefault(candidate => SameLocation(candidate.Location, location));

    private static bool CanUse(ArchiveDigests existing, ArchiveDigests content, ArchiveTarget? tracked, bool allowAdoption) =>
        tracked is null ? existing == default || allowAdoption && existing == content
            : CanReplace(existing.Html, content.Html, tracked.Digests.Html, tracked.Before.Html)
                && CanReplace(existing.Text, content.Text, tracked.Digests.Text, tracked.Before.Text);

    private static bool CanReplace(string? existing, string? desired, string? recorded, string? before) =>
        existing is null || existing == desired || existing == recorded || existing == before;

    private static bool IsAvailable(List<ArchiveEntry> entries, string root, ArchiveLocation location, Guid meetingId) =>
        !entries.Any(entry => entry.MeetingId != meetingId && FileNames.Equals(entry.Root, root)
            && (SameLocation(entry.Current.Location, location) || entry.Retired.Any(old => SameLocation(old.Location, location))));

    private static bool SameLocation(ArchiveLocation left, ArchiveLocation right) =>
        FileNames.Equals(left.Week, right.Week) && FileNames.Equals(left.Stem, right.Stem);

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
                || !FileNames.Equals(Path.GetFileName(entry.Root), ArchiveName) || entry.Requested is null || entry.Current is null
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
        && IsSafeComponent(location.Week) && IsSafeComponent(location.Stem);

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

    private static string HtmlPath(string root, ArchiveLocation location) => Path.Combine(root, "HTML", location.Week, location.Stem + ".html");
    private static string TextPath(string root, ArchiveLocation location) => Path.Combine(root, "TXT", location.Week, location.Stem + ".txt");

    private static ArchiveDigests ReadDigests(string root, ArchiveLocation location) =>
        new(ReadDigest(HtmlPath(root, location)), ReadDigest(TextPath(root, location)));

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
            // Publishing a new path must never replace a file that appeared during the copy.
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

    private sealed record ArchiveLocation(string Week, string Stem);
    private readonly record struct ArchiveDigests(string? Html, string? Text);
    private sealed record ArchiveTarget(ArchiveLocation Location, ArchiveDigests Digests, ArchiveDigests Before);
    private sealed record ArchiveEntry(string Root, Guid MeetingId, ArchiveLocation Requested, ArchiveTarget Current, ArchiveTarget[] Retired);
    private sealed record ArchiveContent(byte[] Html, byte[] Text, ArchiveDigests Digests)
    {
        internal static ArchiveContent FromBytes(byte[] html, byte[] text) => new(html, text,
            new(Convert.ToHexString(SHA256.HashData(html)), Convert.ToHexString(SHA256.HashData(text))));
        internal static ArchiveContent For(MinutesVersion version) => FromBytes(Encoding.UTF8.GetBytes(version.Artifact.Html),
            Encoding.UTF8.GetBytes(ApprovedMinutesTemplate.CurrentPlainText(version.Artifact)));
    }
}
