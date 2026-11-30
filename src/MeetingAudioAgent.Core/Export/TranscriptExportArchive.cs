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
    private const string ArchiveName = "原始转写";
    private const string UnknownDate = "日期未知";
    private const string InvalidCharacters = "\\/:*?\"<>|";
    private const string FullWidthCharacters = "＼／：＊？＂＜＞｜";
    private const int MaximumTitleLength = 64;
    private const string Responses = "原始响应";
    private static readonly (ExportFormat Format, string Name)[] Formats =
        [(ExportFormat.Json, "转写稿.json"), (ExportFormat.Txt, "转写稿.txt"), (ExportFormat.Markdown, "转写稿.md"), (ExportFormat.Srt, "转写稿.srt")];
    private static readonly object Gate = new();
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private readonly string indexPath = Path.Combine(dataRoot, "transcript-export-index.json");

    internal void Write(string outputRoot, Guid recordingId, DateTimeOffset? localStart, string title,
        TranscriptDocument document, IReadOnlyDictionary<string, string> responses, bool omitResponses)
    {
        lock (Gate)
        {
            var entries = ReadIndex(recordingId);
            var entry = Resolve(entries, PathPolicy.Normalize(outputRoot), recordingId, localStart, title, document);
            var directory = entry.Folder;
            Directory.CreateDirectory(directory);
            if (omitResponses) RetireResponses(entry, responses);
            WriteTranscripts(entries, entry, document);
            if (!omitResponses)
            {
                foreach (var (name, source) in responses)
                    CopyResponse(entry, name, source);
            }
            SaveIndex(entries);
        }
    }

    private void WriteTranscripts(List<Entry> entries, Entry entry, TranscriptDocument document)
    {
        var known = entry.Digests ??= new();
        var planned = new Dictionary<string, (string? Before, string After, byte[] Bytes)>();
        foreach (var (format, name) in Formats)
            ExportService.Export(document, format, name, (_, text) =>
            {
                var path = Path.Combine(entry.Folder, name);
                var bytes = Encoding.UTF8.GetBytes(text);
                var desired = Convert.ToHexString(SHA256.HashData(bytes));
                var existing = File.Exists(path) ? Digest(path) : null;
                if (existing == desired) { known[name] = desired; return; }
                if (existing is not null && existing != known.GetValueOrDefault(name)
                    && existing != entry.PendingWrites?.GetValueOrDefault(name)) return;
                if (existing is not null) known[name] = existing;
                planned.Add(name, (existing, desired, bytes));
            });
        // Reserve the entire write before opening the first destination. On retry the database
        // may already contain a newer edit; either version from the interrupted write is ours.
        entry.PendingWrites = planned.Count == 0 ? null : planned.ToDictionary(p => p.Key, p => p.Value.After);
        if (planned.Count == 0) return;
        SaveIndex(entries);
        foreach (var (name, file) in planned)
        {
            var path = Path.Combine(entry.Folder, name);
            var current = Attributes(path);
            if (current.HasValue && (!PlainFile(current.Value) || file.Before is null || Digest(path) != file.Before)) continue;
            AtomicFile.WriteAllBytes(path, file.Bytes);
            known[name] = file.After;
        }
        entry.PendingWrites = null;
    }

    private static Dictionary<string, string>? AdoptLegacy(string folder, Guid id, Lazy<Dictionary<string, string>> expected)
    {
        var known = new Dictionary<string, string>();
        foreach (var (_, name) in Formats)
        {
            var path = Path.Combine(folder, name);
            if (!File.Exists(path)) continue;
            var digest = Digest(path);
            if (digest != expected.Value[name])
            {
                // A migrated folder may have only the original owner token, before its first full export.
                var marker = JsonSerializer.Serialize(new { Recording = new { Id = id } });
                if (name != "转写稿.json" || digest != Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(marker)))) return null;
            }
            known[name] = digest;
        }
        return known;
    }

    private Entry Resolve(List<Entry> entries, string root, Guid recordingId, DateTimeOffset? localStart, string title, TranscriptDocument document)
    {
        var archive = Path.Combine(root, ArchiveName);
        RequireContainer(archive);
        var (week, stem) = GetSuggestedLocation(localStart, title);
        var previous = entries.Find(entry => entry.RecordingId == recordingId && Paths.Equals(entry.Root, root));
        var reusable = previous is not null && IsContainer(Path.GetDirectoryName(previous.Folder)!)
            && Available(entries, previous) && CanUse(previous.Folder, recordingId, reserved: true);
        var expected = new Lazy<Dictionary<string, string>>(() => LegacyTranscriptDigests(document)!);
        var preserve = false;
        if (reusable && previous!.Digests is null)
        {
            previous.Digests = AdoptLegacy(previous.Folder, recordingId, expected);
            preserve = previous.Digests is null;
            reusable = !preserve;
        }
        if (reusable && Paths.Equals(previous!.Week, week) && previous.MatchesStem(stem)) return previous;
        var move = reusable && Directory.Exists(previous!.Folder);
        var bucket = Path.Combine(archive, week);
        if (move && !IsContainer(bucket)) return previous!;
        RequireContainer(bucket);
        for (var number = 1; ; number++)
        {
            var name = number == 1 ? stem : stem + "-" + number.ToString("00", CultureInfo.InvariantCulture);
            var next = new Entry(root, recordingId, week, name) { SuggestedStem = stem };
            if (previous is not null && (preserve && Paths.Equals(previous.Folder, next.Folder)
                || previous.Preserved?.Any(p => Paths.Equals(p.Week, week) && Paths.Equals(p.Stem, name)) == true)) continue;
            if (!Available(entries, next) || !CanUse(next.Folder, recordingId, reserved: false)) continue;
            if (move)
            {
                if (Paths.Equals(previous!.Folder, next.Folder)) return previous;
                if (Attributes(next.Folder).HasValue) continue;
                previous.PendingMove = new(week, name, stem);
                SaveIndex(entries);
                try
                {
                    Directory.CreateDirectory(bucket);
                    Directory.Move(previous.Folder, next.Folder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    previous.PendingMove = null;
                    SaveIndex(entries);
                    return previous;
                }
            }
            next.Digests = reusable ? previous!.Digests : AdoptLegacy(next.Folder, recordingId, expected);
            if (next.Digests is null) continue;
            next.PendingWrites = reusable ? previous!.PendingWrites : null;
            next.Preserved = preserve ? [.. previous!.Preserved ?? [], new(previous.Week, previous.Stem)] : previous?.Preserved;
            if (previous is not null) entries.Remove(previous);
            entries.Add(next);
            // If this commit is interrupted, the durable intent still identifies both locations.
            SaveIndex(entries);
            if (move && !Paths.Equals(previous!.Week, week)) DeleteEmpty(Path.GetDirectoryName(previous.Folder)!);
            return next;
        }
    }

    private void SaveIndex(List<Entry> entries) => AtomicFile.WriteAllText(indexPath, JsonSerializer.Serialize(entries));

    private static void CopyResponse(Entry entry, string name, string source)
    {
        var path = Path.Combine(entry.Folder, Responses, name);
        var key = Path.Combine(Responses, name);
        var input = new FileInfo(source);
        if (!input.Exists) return;
        if (Attributes(path) is { } attributes)
        {
            if (!PlainFile(attributes)) return;
            var output = new FileInfo(path);
            if (entry.Digests!.ContainsKey(key) && input.Length == output.Length && input.LastWriteTimeUtc == output.LastWriteTimeUtc) return;
            var existing = Digest(path);
            if (input.Length == output.Length && Digest(source) == existing)
            {
                entry.Digests[key] = existing;
                return;
            }
            if (existing != entry.Digests.GetValueOrDefault(key)) return;
        }
        var bytes = File.ReadAllBytes(source);
        AtomicFile.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, input.LastWriteTimeUtc);
        entry.Digests![key] = Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static void RetireResponses(Entry entry, IReadOnlyDictionary<string, string> responses)
    {
        var directory = Path.Combine(entry.Folder, Responses);
        if (Attributes(directory) is not { } attributes || !PlainDirectory(attributes)) return;
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            if (!OwnedResponse(entry, path, responses)) continue;
            File.Delete(path);
            entry.Digests?.Remove(Path.Combine(Responses, Path.GetFileName(path)));
        }
        DeleteEmpty(directory);
    }

    private static bool OwnedResponse(Entry entry, string path, IReadOnlyDictionary<string, string> responses)
    {
        if (Attributes(path) is not { } attributes || !PlainFile(attributes)) return false;
        var name = Path.GetFileName(path);
        var known = entry.Digests?.GetValueOrDefault(Path.Combine(Responses, name));
        if (known is not null) return Digest(path) == known;
        // Older indexes have no hashes. The retained provider response supplies independent proof.
        return responses.TryGetValue(name, out var source) && File.Exists(source) && Digest(path) == Digest(source);
    }

    internal bool? NeedsLegacyVerification(Guid id)
    {
        lock (Gate)
        {
            var entries = ReadIndex(id).Where(entry => entry.RecordingId == id).ToArray();
            return entries.Length == 0 ? null : entries.Any(entry => entry.Digests is null || entry.Preserved is { Length: > 0 });
        }
    }

    private static bool IsTrackedDirectory(List<Entry> entries, Entry entry)
    {
        var week = Path.GetDirectoryName(entry.Folder)!;
        return Paths.Equals(PathPolicy.Normalize(entry.Root), entry.Root) && IsContainer(Path.GetDirectoryName(week)!)
            && IsContainer(week) && Available(entries, entry) && Directory.Exists(entry.Folder)
            && CanUse(entry.Folder, entry.RecordingId, reserved: true);
    }

    internal void RetireIndexedResponses(Guid id, IReadOnlyDictionary<string, string> responses)
    {
        lock (Gate)
        {
            var entries = ReadIndex(id);
            foreach (var entry in entries.Where(e => e.RecordingId == id).SelectMany(e => e.Locations()).Where(e => IsTrackedDirectory(entries, e)))
                RetireResponses(entry, responses);
        }
    }

    internal static void RetireLegacyCaptureResponses(Recording recording, string internalResponseDirectory,
        IReadOnlyDictionary<string, string> responses)
    {
        if (recording.Capture?.ResultsDirectory is not { } root || responses.Count == 0 || !Path.IsPathFullyQualified(root)) return;
        var id = recording.Id.ToString("N");
        var hash = recording.ContentHash ?? id;
        if (hash.Length < 8 || !hash[..8].All(Uri.IsHexDigit)) return;
        // 0.31.7/8 used this single deterministic child for captures with a custom results directory.
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(Path.GetFileNameWithoutExtension(recording.Name).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).TrimEnd(' ', '.');
        if (string.IsNullOrWhiteSpace(name)) name = "录音";
        if (name.Length > 80) name = name[..80];
        var folder = Path.Combine(root, $"{name}-{hash[..8]}-{id[..8]}");
        lock (Gate)
        {
            if (!Directory.Exists(folder) || !Paths.Equals(Path.GetFullPath(folder), PathPolicy.Normalize(folder))
                || !CanUse(folder, recording.Id, reserved: false)) return;
            var directory = Path.Combine(folder, Responses);
            if (!Directory.Exists(directory)) return;
            var internalRoot = Path.GetFullPath(internalResponseDirectory);
            foreach (var (filename, source) in responses)
            {
                var target = Path.Combine(directory, filename);
                if (!IsSafeComponent(filename) || Attributes(target) is not { } targetAttributes || !PlainFile(targetAttributes)
                    || !Path.IsPathFullyQualified(source) || Attributes(source) is not { } sourceAttributes || !PlainFile(sourceAttributes)) continue;
                var actualSource = PathPolicy.Normalize(source);
                if (PathPolicy.IsWithinNormalized(actualSource, internalRoot) && Paths.Equals(Path.GetFullPath(source), actualSource)
                    && !Paths.Equals(target, actualSource) && Digest(target) == Digest(actualSource))
                    File.Delete(target);
            }
            DeleteEmpty(directory);
        }
    }

    internal void Purge(Guid id, IReadOnlyDictionary<string, string> responses, TranscriptDocument? legacy)
    {
        lock (Gate)
        {
            var entries = ReadIndex(id);
            var matched = entries.Where(e => e.RecordingId == id).ToArray();
            foreach (var tracked in matched)
            {
                foreach (var entry in tracked.Locations().Where(e => IsTrackedDirectory(entries, e)))
                {
                    var owned = VerifiedFiles(entry, responses, legacy);
                    if (owned is not null)
                    {
                        foreach (var file in owned) File.Delete(file);
                        DeleteEmpty(Path.Combine(entry.Folder, Responses));
                        DeleteEmpty(entry.Folder);
                        DeleteEmpty(Path.GetDirectoryName(entry.Folder)!);
                    }
                }
                entries.Remove(tracked);
            }
            if (matched.Length > 0) SaveIndex(entries);
        }
    }

    private static List<string>? VerifiedFiles(Entry entry, IReadOnlyDictionary<string, string> responses, TranscriptDocument? legacy)
    {
        var owned = new List<string>();
        var digests = entry.Digests ?? LegacyTranscriptDigests(legacy);
        foreach (var path in Directory.EnumerateFileSystemEntries(entry.Folder))
        {
            var name = Path.GetFileName(path);
            if (name == Responses)
            {
                foreach (var response in Directory.EnumerateFileSystemEntries(path))
                {
                    if (!OwnedResponse(entry, response, responses)) return null;
                    owned.Add(response);
                }
            }
            else
            {
                if (!Formats.Any(format => format.Name == name)) return null;
                var digest = Digest(path);
                if (digests?.GetValueOrDefault(name) != digest && entry.PendingWrites?.GetValueOrDefault(name) != digest) return null;
                owned.Add(path);
            }
        }
        // Retain the ownership marker until the last removal in case another file is locked.
        return owned.OrderBy(path => Path.GetFileName(path) == "转写稿.json").ToList();
    }

    private static Dictionary<string, string>? LegacyTranscriptDigests(TranscriptDocument? document)
    {
        if (document is null) return null;
        var digests = new Dictionary<string, string>();
        foreach (var (format, name) in Formats)
            ExportService.Export(document, format, name, (_, text) => digests[name] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
        return digests;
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
        catch (IOException) { /* Another file may still use this directory. */ }
        catch (UnauthorizedAccessException) { }
    }

    internal static (string Week, string Stem) GetSuggestedLocation(DateTimeOffset? localStart, string title)
    {
        var safeTitle = CleanTitle(title);
        if (localStart is not { } start) return (UnknownDate, $"{UnknownDate} {safeTitle}");
        var day = DateOnly.FromDateTime(start.DateTime);
        var monday = day.AddDays(-((int)day.DayOfWeek + 6) % 7);
        var sunday = monday.AddDays(Math.Min(6, DateOnly.MaxValue.DayNumber - monday.DayNumber));
        return (FormattableString.Invariant($"{monday:yyyy-MM-dd}至{sunday:yyyy-MM-dd}"),
            FormattableString.Invariant($"{start:yyyy-MM-dd HH-mm} {safeTitle}"));
    }

    private static string CleanTitle(string title)
    {
        var safe = new string(title.Select(character =>
        {
            var invalid = InvalidCharacters.IndexOf(character);
            return invalid >= 0 ? FullWidthCharacters[invalid] : char.IsControl(character) ? '_' : character;
        }).ToArray()).Trim().Trim(' ', '.');
        const string merged = "（合并录音）";
        var suffix = safe.EndsWith(merged, StringComparison.Ordinal) ? merged : "";
        if (suffix.Length > 0) safe = safe[..^suffix.Length].TrimEnd(' ', '.');
        var limit = MaximumTitleLength - suffix.Length;
        if (safe.Length > limit)
            safe = safe[..(char.IsHighSurrogate(safe[limit - 1]) ? limit - 1 : limit)].TrimEnd(' ', '.');
        return (safe.Length == 0 ? "未命名会议" : safe) + suffix;
    }

    private static bool Available(List<Entry> entries, Entry candidate) => !entries.Any(entry =>
        entry.RecordingId != candidate.RecordingId && Paths.Equals(entry.Root, candidate.Root)
        && (Paths.Equals(entry.Week, candidate.Week) && Paths.Equals(entry.Stem, candidate.Stem)
            || entry.PendingMove is { } pending && Paths.Equals(pending.Week, candidate.Week) && Paths.Equals(pending.Stem, candidate.Stem)
            || entry.Preserved?.Any(p => Paths.Equals(p.Week, candidate.Week) && Paths.Equals(p.Stem, candidate.Stem)) == true));

    private static bool CanUse(string folder, Guid recordingId, bool reserved)
    {
        if (Attributes(folder) is not { } attributes) return true;
        if (!PlainDirectory(attributes)) return false;

        var marker = Path.Combine(folder, "转写稿.json");
        if (Attributes(marker) is not { } ownerFile)
            return reserved && !Directory.EnumerateFileSystemEntries(folder).Any();
        if (!PlainFile(ownerFile) || ReadOwner(marker) != recordingId || !IsContainer(Path.Combine(folder, "原始响应")))
            return false;
        foreach (var extension in new[] { "txt", "md", "srt" })
            if (Attributes(Path.Combine(folder, "转写稿." + extension)) is { } file && !PlainFile(file))
                return false;
        return true;
    }

    private static Guid? ReadOwner(string marker)
    {
        try
        {
            // The export serializes Recording.Id in the opening object, before the potentially long transcript.
            Span<byte> prefix = stackalloc byte[4096];
            using var file = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var buffered = prefix[..file.ReadAtLeast(prefix, prefix.Length, false)];
            if (buffered.StartsWith(Encoding.UTF8.Preamble)) buffered = buffered[Encoding.UTF8.Preamble.Length..];
            var reader = new Utf8JsonReader(buffered, isFinalBlock: false, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            while (reader.Read())
            {
                if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("Recording"u8)) continue;
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
                while (reader.Read() && reader.CurrentDepth >= 2)
                    if (reader.CurrentDepth == 2 && reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("Id"u8))
                        return reader.Read() && reader.TokenType == JsonTokenType.String && reader.TryGetGuid(out var id) ? id : null;
                return null;
            }
            return null;
        }
        catch (JsonException) { return null; }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private List<Entry> ReadIndex(Guid id)
    {
        try
        {
            if (Attributes(indexPath) is not { } attributes) return [];
            if (!PlainFile(attributes)) throw new IOException("转写导出索引不是普通文件。");
            var entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(indexPath));
            if (entries is null || entries.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Root)
                || !Path.IsPathFullyQualified(entry.Root) || entry.RecordingId == Guid.Empty
                || !IsSafeComponent(entry.Week) || !IsSafeComponent(entry.Stem)
                || entry.PendingMove is { } move && (!IsSafeComponent(move.Week) || !IsSafeComponent(move.Stem)
                    || !IsSafeComponent(move.SuggestedStem))
                || entry.Preserved?.Any(p => p is null || !IsSafeComponent(p.Week) || !IsSafeComponent(p.Stem)) == true))
                throw new IOException("转写导出索引内容无效。");
            foreach (var previous in entries.Where(e => e.RecordingId == id && e.PendingMove is not null).ToArray())
            {
                var move = previous.PendingMove!;
                var destination = previous with { Week = move.Week, Stem = move.Stem, SuggestedStem = move.SuggestedStem, PendingMove = null };
                // A failed or never-started rename leaves the original in place. A completed one
                // leaves the durable reservation plus the owner's marker at the destination.
                if (!IsTrackedDirectory(entries, previous) && IsTrackedDirectory(entries, destination))
                {
                    entries[entries.IndexOf(previous)] = destination;
                    if (!Paths.Equals(previous.Week, destination.Week) && IsContainer(Path.GetDirectoryName(previous.Folder)!))
                        DeleteEmpty(Path.GetDirectoryName(previous.Folder)!);
                }
                else previous.PendingMove = null;
                SaveIndex(entries);
            }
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
        public Dictionary<string, string>? Digests { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? PendingWrites { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public MoveTarget? PendingMove { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public FolderName[]? Preserved { get; set; }
        [JsonIgnore] public string Folder => Path.Combine(Root, ArchiveName, Week, Stem);

        public bool MatchesStem(string stem) => Paths.Equals(SuggestedStem ?? Stem, stem)
            || SuggestedStem is null && Stem.StartsWith(stem + "-", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(Stem.AsSpan(stem.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var suffix) && suffix >= 2;

        public IEnumerable<Entry> Locations()
        {
            yield return this;
            foreach (var folder in Preserved ?? []) yield return new(Root, RecordingId, folder.Week, folder.Stem);
        }
    }
    private sealed record MoveTarget(string Week, string Stem, string SuggestedStem);
    private sealed record FolderName(string Week, string Stem);
}
