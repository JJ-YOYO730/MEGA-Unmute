using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;

namespace MeetingAudioAgent.Core.Export;

internal sealed partial class TranscriptExportArchive(string dataRoot)
{
    private const string InvalidCharacters = "\\/:*?\"<>|";
    private const string Responses = "原始响应";
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static object Gate => MeetingArchiveFolders.Gate;
    private string IndexPath => Path.Combine(dataRoot, "transcript-export-index.json");
    public string? Notice { get; private set; }

    internal IEnumerable<MeetingArchiveFolders.Slot> Reservations()
    {
        foreach (var entry in ReadIndex().Where(e => !e.Legacy))
        {
            yield return new(entry.RecordingId, entry.Root, entry.Week, entry.Stem, entry.SuggestedStem ?? entry.Stem, true);
            foreach (var old in entry.Retired ?? [])
                yield return new(entry.RecordingId, entry.Root, old.Week, old.Stem, old.Stem, false);
        }
    }

    internal (string? FilePath, string? DirectoryPath, string? Warning) Inspect(Guid id, string outputRoot)
    {
        lock (Gate)
        {
            var root = PathPolicy.Normalize(outputRoot);
            var entry = ReadIndex().Find(e => e.RecordingId == id && !e.Legacy && Paths.Equals(root, e.Root));
            if (entry is null) return default;
            var target = entry.Target();
            var path = target.PathIn(root);
            RequirePlain(path);
            var folder = Directory.Exists(entry.Folder) ? entry.Folder : null;
            if (!File.Exists(path)) return (null, folder, "转写稿文件缺失，请刷新归档。");
            var digest = Digest(path);
            if (!target.Owns(digest)) return (null, folder, "转写稿已被外部修改。请刷新归档，原件会保留。");
            if (entry.PendingWrites is not null && target.Pending != digest)
                return (null, folder, "转写稿上次写入中断，请刷新归档。");
            var edited = entry.Edited?.Select(item => item.PathIn(root)).FirstOrDefault(File.Exists);
            var warning = edited is not null ? $"已保留手工修改的旧转写稿，可能含已排除的内容。请核对 {edited}"
                : entry.Retired is { Length: > 0 } ? "旧转写稿待清理。请解除文件占用后刷新归档。" : null;
            return (path, folder, warning);
        }
    }

    internal string Write(string outputRoot, Guid recordingId, DateTimeOffset? localStart, string title,
        TranscriptDocument document, IReadOnlyDictionary<string, string> responses, bool omitResponses,
        IEnumerable<string>? ownedRaw = null, DateOnly? dateOnly = null)
    {
        lock (Gate)
        {
            var root = PathPolicy.Normalize(outputRoot);
            RequireContainer(root);
            var entries = ReadIndex();
            var previous = entries.Find(e => !e.Legacy && e.RecordingId == recordingId && Paths.Equals(e.Root, root));
            var day = localStart is { } start ? DateOnly.FromDateTime(start.DateTime) : dateOnly;
            var week = UnifiedArchiveLayout.DayBucket(day);
            var requested = UnifiedArchiveLayout.FolderStem(day,
                localStart is { } clock ? TimeOnly.FromDateTime(clock.DateTime) : null, title);
            var name = UnifiedArchiveLayout.TranscriptName;
            var folders = new MeetingArchiveFolders(dataRoot, root, recordingId, ownedRaw);
            var bucket = Path.Combine(root, week);
            if (!IsContainer(bucket) || UnifiedArchiveLayout.IsDayBucket(week) && !IsContainer(Path.GetDirectoryName(bucket)!))
            {
                // A blocked destination must not leave the only accessible copy unredacted.
                if (previous is null || !folders.CanUse(previous.Week, previous.Stem))
                    throw new IOException("转写归档目录已被文件或链接占用。");
                if (previous is null) throw new IOException("转写稿目标目录不可用。");
                week = previous.Week;
                requested = previous.SuggestedStem ?? previous.Stem;
                name = previous.EffectiveFileName;
                Notice = "归档目标被占用，已在原位置更新转写稿。解除占用后请刷新归档。";
            }
            var stem = folders.Candidates(week, requested).First();
            var folder = Path.Combine(root, week, stem);
            Directory.CreateDirectory(folder);
            RequirePlain(folder);
            var sameFolder = previous is not null && Paths.Equals(previous.Folder, folder);
            var fileName = sameFolder && Paths.Equals(previous!.SuggestedFileName ?? previous.EffectiveFileName, name)
                ? previous.EffectiveFileName : name;
            var retired = previous?.Retired?.ToList() ?? [];
            var edited = previous?.Edited?.ToList() ?? [];
            var before = sameFolder && Paths.Equals(previous!.EffectiveFileName, fileName)
                ? previous.Target() : retired.Find(r => Paths.Equals(r.PathIn(root), Path.Combine(folder, fileName)));
            var path = Path.Combine(folder, fileName);
            if (Attributes(path) is { } attributes && (!PlainFile(attributes) || before is null || !before.Owns(Digest(path))))
            {
                if (before is not null) edited.Add(before);
                for (int number = 2; ; number++)
                {
                    if (number > 10000) throw new IOException("转写稿文件名冲突过多。");
                    fileName = MeetingArchiveFolders.NumberedFile(name, number);
                    path = Path.Combine(folder, fileName);
                    if (Attributes(path) is null) break;
                }
                before = null;
            }
            var existing = Attributes(path) is null ? null : Digest(path);
            if (existing is not null && (before is null || !before.Owns(existing)))
                throw new IOException("转写稿在保存前已被修改，请重试。");

            byte[]? bytes = null;
            ExportService.Export(document, ExportFormat.Markdown, fileName, (_, text) => bytes = Encoding.UTF8.GetBytes(text));
            if (bytes is null) throw new IOException("未能生成转写稿。");
            var desired = Convert.ToHexString(SHA256.HashData(bytes));
            if (previous is not null && !Paths.Equals(previous.Target().PathIn(root), path)) retired.Add(previous.Target());
            retired.RemoveAll(old => Paths.Equals(old.PathIn(root), path));
            var entry = new Entry(root, recordingId, week, stem)
            {
                SuggestedStem = requested, FileName = fileName, SuggestedFileName = name,
                Digests = existing is null ? [] : new() { [fileName] = existing },
                PendingWrites = new() { [fileName] = desired },
                Retired = retired.Distinct().ToArray(), Edited = edited.Distinct().ToArray()
            };
            if (previous is not null) entries.Remove(previous);
            entries.Add(entry);
            if (existing != desired || entry.Retired.Length != 0 || previous?.PendingWrites is not null ||
                previous?.Digests?.GetValueOrDefault(fileName) != desired)
            {
                // A crash before, during or after the write must leave both digests and all old locations recoverable.
                SaveIndex(entries);
                if (existing != desired) WriteChecked(path, bytes, existing);
                if (Digest(path) != desired) throw new IOException("新转写稿校验失败，旧文件已保留。");
                entry.Digests[fileName] = desired;
                entry.PendingWrites = null;
                foreach (var old in entry.Retired)
                {
                    try { if (!Retire(root, old)) edited.Add(old); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { throw new IOException("新转写稿已保存，旧稿待清理。关闭占用文件后请刷新归档。" + old.PathIn(root), ex); }
                }
                entry.Retired = null;
                entry.Edited = edited.Distinct().Where(item => File.Exists(item.PathIn(root))).ToArray();
                SaveIndex(entries);
            }
            if (entry.Edited?.FirstOrDefault(item => File.Exists(item.PathIn(root))) is { } manual)
                Notice = $"归档中有手工修改的旧稿，仍可能含已排除的内容。已保留原件 {manual.PathIn(root)} 。当前转写稿另存于 {path}";
            return folder;
        }
    }

    private static void WriteChecked(string path, byte[] bytes, string? expected)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes); file.Flush(true); }
            RequirePlain(path);
            if (Attributes(path) is { } current && (!PlainFile(current) || expected is null || Digest(path) != expected))
                throw new IOException("自动归档时检测到外部修改，未覆盖原文件。");
            File.Move(temporary, path, overwrite: expected is not null);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static bool Retire(string root, Target old)
    {
        var path = old.PathIn(root);
        if (!Paths.Equals(Path.GetFullPath(path), PathPolicy.Normalize(path))) return false;
        if (Attributes(path) is { } attr)
        {
            if (!PlainFile(attr) || !old.Owns(Digest(path))) return false;
            File.Delete(path);
        }
        DeleteEmpty(Path.GetDirectoryName(path)!);
        UnifiedArchiveLayout.DeleteEmptyBucket(root, old.Week);
        return true;
    }

    private void SaveIndex(List<Entry> entries) => AtomicFile.WriteAllText(IndexPath, JsonSerializer.Serialize(entries));

    internal bool? NeedsLegacyVerification(Guid id)
    {
        lock (Gate)
        {
            var entries = ReadIndex().Where(e => e.RecordingId == id).ToArray();
            return entries.Length == 0 ? null : entries.Any(e => e.Legacy || e.Digests is null);
        }
    }

    internal void Purge(Guid id, IReadOnlyDictionary<string, string> responses, TranscriptDocument? legacy)
    {
        lock (Gate)
        {
            var entries = ReadIndex();
            var matched = entries.Where(e => e.RecordingId == id).ToArray();
            foreach (var entry in matched)
            {
                if (entry.Legacy) PurgeLegacy(entry, responses, legacy);
                else
                {
                    foreach (var old in entry.Retired ?? []) Retire(entry.Root, old);
                    var current = entry.Target();
                    if (current.Digest is null && legacy is not null)
                        current = current with { Digest = LegacyTranscriptDigests(legacy)?.GetValueOrDefault("转写稿.md") };
                    Retire(entry.Root, current);
                }
                entries.Remove(entry);
            }
            // No checkpoint is removed while an owned file is locked. A retry also tolerates paths already gone.
            if (matched.Length > 0) SaveIndex(entries);
        }
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void DeleteEmpty(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && Paths.Equals(Path.GetFullPath(directory), PathPolicy.Normalize(directory)))
                Directory.Delete(directory, recursive: false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static (string Week, string Stem) GetSuggestedLocation(DateTimeOffset? localStart, string title) =>
        (UnifiedArchiveLayout.DayBucket(localStart), UnifiedArchiveLayout.FolderStem(localStart, title));

    private List<Entry> ReadIndex()
    {
        try
        {
            if (Attributes(IndexPath) is not { } attributes) return [];
            if (!PlainFile(attributes)) throw new IOException("转写导出索引不是普通文件。");
            var entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(IndexPath));
            if (entries is null || entries.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Root)
                || !Path.IsPathFullyQualified(entry.Root) || !Paths.Equals(entry.Root, Path.GetFullPath(entry.Root))
                || entry.RecordingId == Guid.Empty || !IsSafeBucket(entry.Week) || !IsSafeComponent(entry.Stem)
                || !IsSafeComponent(entry.EffectiveFileName) || !entry.EffectiveFileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                || entry.SuggestedStem is not null && !IsSafeComponent(entry.SuggestedStem)
                || entry.PendingMove is { } move && (!IsSafeBucket(move.Week) || !IsSafeComponent(move.Stem) || !IsSafeComponent(move.SuggestedStem))
                || entry.Preserved?.Any(p => p is null || !IsSafeBucket(p.Week) || !IsSafeComponent(p.Stem)) == true
                || (entry.Retired ?? []).Concat(entry.Edited ?? []).Any(t => t is null || !IsSafeBucket(t.Week) ||
                    !IsSafeComponent(t.Stem) || !IsSafeComponent(t.FileName) || !t.FileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase))))
                throw new IOException("转写导出索引内容无效。");
            foreach (var entry in entries.Where(e => !e.Legacy && e.PendingMove is not null).ToArray())
            {
                var move = entry.PendingMove!;
                var dest = entry with { Week = move.Week, Stem = move.Stem, SuggestedStem = move.SuggestedStem, PendingMove = null };
                var target = dest.Target().PathIn(entry.Root);
                if (!File.Exists(entry.Target().PathIn(entry.Root)) && File.Exists(target) &&
                    Paths.Equals(target, PathPolicy.Normalize(target)) && dest.Target().Owns(Digest(target)))
                    entries[entries.IndexOf(entry)] = dest;
            }
            return entries;
        }
        catch (JsonException error) { throw new IOException("转写导出索引内容无效。", error); }
    }

    private static void RequirePlain(string path)
    {
        if (!Paths.Equals(Path.GetFullPath(path), PathPolicy.Normalize(path)))
            throw new IOException("归档路径包含链接，文件已保留。");
    }

    private static bool IsSafeBucket(string? value) => IsSafeComponent(value) || UnifiedArchiveLayout.IsDayBucket(value);

    private static bool IsSafeComponent(string? value) => !string.IsNullOrWhiteSpace(value) && value is not ("." or "..")
        && value == value.Trim().Trim(' ', '.') && !value.Any(character => char.IsControl(character) || InvalidCharacters.Contains(character));

    private static void RequireContainer(string path)
    {
        if (!IsContainer(path)) throw new IOException("转写导出目录已被文件或链接占用：" + path);
    }

    private static bool IsContainer(string path) => Attributes(path) is not { } attributes || PlainDirectory(attributes);
    private static bool PlainDirectory(FileAttributes attributes) =>
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
    private static bool PlainFile(FileAttributes attributes) =>
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private sealed record Entry(string Root, Guid RecordingId, string Week, string Stem)
    {
        public string? SuggestedStem { get; init; }
        public string? FileName { get; init; }
        public string? SuggestedFileName { get; init; }
        public Dictionary<string, string>? Digests { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? PendingWrites { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public MoveTarget? PendingMove { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public FolderName[]? Preserved { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Target[]? Retired { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Target[]? Edited { get; set; }
        [JsonIgnore] public bool Legacy => FileName is null;
        [JsonIgnore] public string EffectiveFileName => FileName ?? "转写稿.md";
        [JsonIgnore] public string Folder => Legacy ? Path.Combine(Root, "原始转写", Week, Stem) : Path.Combine(Root, Week, Stem);
        public Target Target() => new(Week, Stem, EffectiveFileName, Digests?.GetValueOrDefault(EffectiveFileName),
            PendingWrites?.GetValueOrDefault(EffectiveFileName));
    }

    private sealed record Target(string Week, string Stem, string FileName, string? Digest, string? Pending)
    {
        public string PathIn(string root) => Path.Combine(root, Week, Stem, FileName);
        public bool Owns(string digest) => digest == Digest || digest == Pending;
    }

    private sealed record MoveTarget(string Week, string Stem, string SuggestedStem);
    private sealed record FolderName(string Week, string Stem);
}
