using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;

namespace MeetingAudioAgent.Core.Export;

internal sealed class TranscriptExportArchive(string dataRoot)
{
    private const string InvalidCharacters = "\\/:*?\"<>|";
    private const string Responses = "原始响应";
    private static readonly object Gate = new();
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private readonly string indexPath = Path.Combine(dataRoot, "transcript-export-index.json");

    internal string Write(string outputRoot, Guid recordingId, DateTimeOffset? localStart, string title,
        TranscriptDocument document, IReadOnlyDictionary<string, string> responses, bool omitResponses)
    {
        lock (Gate)
        {
            var normalizedRoot = PathPolicy.Normalize(outputRoot);
            RequireContainer(normalizedRoot);
            var entries = ReadIndex(recordingId);
            var week = UnifiedArchiveLayout.WeekBucket(localStart);
            var suggestedStem = UnifiedArchiveLayout.FolderStem(localStart, title);
            var targetFileName = UnifiedArchiveLayout.TranscriptFileName(localStart, title);

            var previous = entries.Find(entry => entry.RecordingId == recordingId && Paths.Equals(entry.Root, normalizedRoot));
            var entry = Resolve(entries, normalizedRoot, recordingId, week, suggestedStem, targetFileName, previous);

            var bucket = Path.Combine(normalizedRoot, entry.Week);
            RequireContainer(bucket);
            Directory.CreateDirectory(entry.Folder);

            WriteMarkdown(entries, entry, targetFileName, document);

            // If the location or filename changed, retire the previous owned markdown file and remove empty folders.
            if (previous is not null)
            {
                var prevFileName = previous.EffectiveFileName;
                var prevPath = Path.Combine(previous.Folder, prevFileName);
                var currPath = Path.Combine(entry.Folder, entry.EffectiveFileName);
                if (!Paths.Equals(prevPath, currPath))
                {
                    DeleteOwnedFile(prevPath, previous.Digests?.GetValueOrDefault(prevFileName), previous.PendingWrites?.GetValueOrDefault(prevFileName));
                    DeleteEmpty(previous.Folder);
                    if (!Paths.Equals(previous.Week, entry.Week))
                        DeleteEmpty(Path.GetDirectoryName(previous.Folder)!);
                }
            }

            SaveIndex(entries);
            return entry.Folder;
        }
    }

    private Entry Resolve(List<Entry> entries, string root, Guid recordingId, string week, string suggestedStem,
        string fileName, Entry? previous)
    {
        if (previous is not null && Paths.Equals(previous.Week, week) && previous.MatchesStem(suggestedStem)
            && IsContainer(previous.Folder))
        {
            if (Paths.Equals(previous.EffectiveFileName, fileName))
                return previous;
            var updated = previous with { FileName = fileName };
            entries[entries.IndexOf(previous)] = updated;
            return updated;
        }

        for (var number = 1; ; number++)
        {
            var stem = number == 1 ? suggestedStem : suggestedStem + "-" + number.ToString("00", CultureInfo.InvariantCulture);
            var candidate = new Entry(root, recordingId, week, stem)
            {
                SuggestedStem = suggestedStem,
                FileName = fileName,
                Digests = previous?.Digests is not null ? new Dictionary<string, string>(previous.Digests) : new Dictionary<string, string>()
            };
            if (!Available(entries, candidate)) continue;
            if (!IsContainer(candidate.Folder)) continue;

            var targetPath = Path.Combine(candidate.Folder, fileName);
            if (Attributes(targetPath) is { } attr)
            {
                if (!PlainFile(attr)) continue;
                var existingDigest = Digest(targetPath);
                var knownDigest = previous?.Digests?.GetValueOrDefault(fileName)
                    ?? previous?.Digests?.GetValueOrDefault(previous.EffectiveFileName);
                if (knownDigest is null || existingDigest != knownDigest)
                    continue;
            }

            if (previous is not null) entries.Remove(previous);
            entries.Add(candidate);
            return candidate;
        }
    }

    private void WriteMarkdown(List<Entry> entries, Entry entry, string fileName, TranscriptDocument document)
    {
        var known = entry.Digests ??= new Dictionary<string, string>();
        byte[]? plannedBytes = null;
        string? plannedBefore = null;
        string? plannedAfter = null;

        ExportService.Export(document, ExportFormat.Markdown, fileName, (_, text) =>
        {
            var path = Path.Combine(entry.Folder, fileName);
            var bytes = Encoding.UTF8.GetBytes(text);
            var desired = Convert.ToHexString(SHA256.HashData(bytes));
            var existing = File.Exists(path) ? Digest(path) : null;
            if (existing == desired)
            {
                known[fileName] = desired;
                return;
            }
            if (existing is not null && existing != known.GetValueOrDefault(fileName)
                && existing != entry.PendingWrites?.GetValueOrDefault(fileName))
                return;
            if (existing is not null) known[fileName] = existing;
            plannedBefore = existing;
            plannedAfter = desired;
            plannedBytes = bytes;
        });

        if (plannedBytes is null || plannedAfter is null)
        {
            entry.PendingWrites = null;
            return;
        }

        entry.PendingWrites = new Dictionary<string, string> { [fileName] = plannedAfter };
        SaveIndex(entries);

        var targetPath = Path.Combine(entry.Folder, fileName);
        var current = Attributes(targetPath);
        if (current.HasValue && (!PlainFile(current.Value) || plannedBefore is null || Digest(targetPath) != plannedBefore))
        {
            entry.PendingWrites = null;
            return;
        }
        AtomicFile.WriteAllBytes(targetPath, plannedBytes);
        known[fileName] = plannedAfter;
        entry.PendingWrites = null;
    }

    private void SaveIndex(List<Entry> entries) => AtomicFile.WriteAllText(indexPath, JsonSerializer.Serialize(entries));

    internal bool? NeedsLegacyVerification(Guid id)
    {
        lock (Gate)
        {
            var entries = ReadIndex(id).Where(entry => entry.RecordingId == id).ToArray();
            return entries.Length == 0 ? null : entries.Any(entry => entry.Digests is null || entry.Preserved is { Length: > 0 });
        }
    }

    internal void RetireIndexedResponses(Guid id, IReadOnlyDictionary<string, string> responses)
    {
        // Unified layout does not export raw ASR responses into user folders.
    }

    internal static void RetireLegacyCaptureResponses(Recording recording, string internalResponseDirectory,
        IReadOnlyDictionary<string, string> responses)
    {
        // No-op under unified layout; legacy directories are isolated in _旧归档待清理.
    }

    internal void Purge(Guid id, IReadOnlyDictionary<string, string> responses, TranscriptDocument? legacy)
    {
        lock (Gate)
        {
            var entries = ReadIndex(id);
            var matched = entries.Where(e => e.RecordingId == id).ToArray();
            foreach (var tracked in matched)
            {
                foreach (var entry in tracked.Locations())
                {
                    var fileName = entry.EffectiveFileName;
                    var path = Path.Combine(entry.Folder, fileName);
                    DeleteOwnedFile(path, entry.Digests?.GetValueOrDefault(fileName), entry.PendingWrites?.GetValueOrDefault(fileName));
                    DeleteEmpty(Path.Combine(entry.Folder, Responses));
                    DeleteEmpty(entry.Folder);
                    DeleteEmpty(Path.GetDirectoryName(entry.Folder)!);
                }
                entries.Remove(tracked);
            }
            if (matched.Length > 0) SaveIndex(entries);
        }
    }

    private static void DeleteOwnedFile(string path, string? knownDigest, string? pendingDigest)
    {
        if (Attributes(path) is not { } attr || !PlainFile(attr)) return;
        var current = Digest(path);
        if (current == knownDigest || current == pendingDigest)
            File.Delete(path);
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void DeleteEmpty(string directory)
    {
        if (!Directory.Exists(directory)) return;
        try { Directory.Delete(directory, recursive: false); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static (string Week, string Stem) GetSuggestedLocation(DateTimeOffset? localStart, string title) =>
        (UnifiedArchiveLayout.WeekBucket(localStart), UnifiedArchiveLayout.FolderStem(localStart, title));

    private static bool Available(List<Entry> entries, Entry candidate) => !entries.Any(entry =>
        entry.RecordingId != candidate.RecordingId && Paths.Equals(entry.Root, candidate.Root)
        && (Paths.Equals(entry.Week, candidate.Week) && Paths.Equals(entry.Stem, candidate.Stem)
            || entry.PendingMove is { } pending && Paths.Equals(pending.Week, candidate.Week) && Paths.Equals(pending.Stem, candidate.Stem)
            || entry.Preserved?.Any(p => Paths.Equals(p.Week, candidate.Week) && Paths.Equals(p.Stem, candidate.Stem)) == true));

    private List<Entry> ReadIndex(Guid id)
    {
        try
        {
            if (Attributes(indexPath) is not { } attributes) return [];
            if (!PlainFile(attributes)) throw new IOException("转写导出索引不是普通文件。");
            var entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(indexPath));
            if (entries is null || entries.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Root)
                || !Path.IsPathFullyQualified(entry.Root) || entry.RecordingId == Guid.Empty
                || !IsSafeComponent(entry.Week) || !IsSafeComponent(entry.Stem)))
                throw new IOException("转写导出索引内容无效。");
            return entries;
        }
        catch (JsonException error) { throw new IOException("转写导出索引内容无效。", error); }
    }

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
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? FileName { get; set; }
        public Dictionary<string, string>? Digests { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? PendingWrites { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public MoveTarget? PendingMove { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public FolderName[]? Preserved { get; set; }
        [JsonIgnore] public string EffectiveFileName => string.IsNullOrWhiteSpace(FileName) ? "转写稿.md" : FileName;
        [JsonIgnore] public string Folder => Path.Combine(Root, Week, Stem);

        public bool MatchesStem(string stem) => Paths.Equals(SuggestedStem ?? Stem, stem)
            || SuggestedStem is null && Stem.StartsWith(stem + "-", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(Stem.AsSpan(stem.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var suffix) && suffix >= 2;

        public IEnumerable<Entry> Locations()
        {
            yield return this;
            foreach (var folder in Preserved ?? []) yield return new(Root, RecordingId, folder.Week, folder.Stem) { FileName = FileName, Digests = Digests };
        }
    }
    private sealed record MoveTarget(string Week, string Stem, string SuggestedStem);
    private sealed record FolderName(string Week, string Stem);
}
