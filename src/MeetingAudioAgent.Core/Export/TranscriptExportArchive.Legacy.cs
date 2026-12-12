using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;

namespace MeetingAudioAgent.Core.Export;

internal sealed partial class TranscriptExportArchive
{
    private static readonly (ExportFormat Format, string Name)[] Formats =
        [(ExportFormat.Json, "转写稿.json"), (ExportFormat.Txt, "转写稿.txt"), (ExportFormat.Markdown, "转写稿.md"), (ExportFormat.Srt, "转写稿.srt")];

    private static IEnumerable<string> LegacyFolders(Entry entry)
    {
        yield return entry.Folder;
        if (entry.PendingMove is { } move)
            yield return Path.Combine(entry.Root, "原始转写", move.Week, move.Stem);
        foreach (var old in entry.Preserved ?? [])
            yield return Path.Combine(entry.Root, "原始转写", old.Week, old.Stem);
    }

    private static bool MatchesOwner(string folder, Guid id)
    {
        var marker = Path.Combine(folder, "转写稿.json");
        return Directory.Exists(folder) && Paths.Equals(Path.GetFullPath(folder), PathPolicy.Normalize(folder))
            && Attributes(marker) is { } attributes && PlainFile(attributes) && ReadOwner(marker) == id;
    }

    // The external response must be a byte-for-byte copy of this meeting's own internal result.
    private static void RetireResponses(string folder, Guid id, string internalRoot,
        IReadOnlyDictionary<string, string> responses)
    {
        if (responses.Count == 0 || !MatchesOwner(folder, id)) return;
        var directory = Path.Combine(folder, Responses);
        if (!Directory.Exists(directory) || !Paths.Equals(Path.GetFullPath(directory), PathPolicy.Normalize(directory))) return;
        foreach (var (name, source) in responses)
        {
            if (!IsSafeComponent(name) || !name.StartsWith("chunk-", StringComparison.Ordinal) ||
                !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || !Path.IsPathFullyQualified(source)) continue;
            var target = Path.Combine(directory, name);
            if (Attributes(target) is not { } t || !PlainFile(t) || Attributes(source) is not { } s || !PlainFile(s)) continue;
            var actual = PathPolicy.Normalize(source);
            if (!Paths.Equals(actual, target) && Paths.Equals(Path.GetFullPath(source), actual) &&
                PathPolicy.IsWithinNormalized(actual, Path.GetFullPath(internalRoot)) && Digest(target) == Digest(actual))
                File.Delete(target);
        }
        DeleteEmpty(directory);
    }

    internal void RetireIndexedResponses(Guid id, IReadOnlyDictionary<string, string> responses)
    {
        lock (Gate)
        {
            foreach (var entry in ReadIndex().Where(e => e.RecordingId == id))
            {
                var folders = entry.Legacy ? LegacyFolders(entry) : [entry.Folder];
                foreach (var folder in folders)
                    RetireResponses(folder, id, Path.Combine(dataRoot, "responses"), responses);
            }
        }
    }

    internal static void RetireLegacyCaptureResponses(Recording recording, string internalResponseDirectory,
        IReadOnlyDictionary<string, string> responses)
    {
        if (recording.Capture?.ResultsDirectory is not { } root || responses.Count == 0 || !Path.IsPathFullyQualified(root)) return;
        var id = recording.Id.ToString("N");
        var hash = recording.ContentHash ?? id;
        if (hash.Length < 8 || !hash[..8].All(Uri.IsHexDigit)) return;
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(Path.GetFileNameWithoutExtension(recording.Name).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).TrimEnd(' ', '.');
        if (string.IsNullOrWhiteSpace(name)) name = "录音";
        if (name.Length > 80) name = name[..80];
        var folder = Path.Combine(root, $"{name}-{hash[..8]}-{id[..8]}");
        lock (Gate) RetireResponses(folder, recording.Id, internalResponseDirectory, responses);
    }

    // A former output folder may have different sharing permissions. Never send new
    // text there. Only after saving the redacted copy in the selected folder, and only
    // on an explicit exclusion/refresh, retire verified managed copies of this ID.
    // Inspection (responses == null) is always read-only.
    internal string? CheckEarlierCopies(Guid id, string currentRoot, IReadOnlyDictionary<string, string>? responses = null)
    {
        lock (Gate)
        {
            var root = PathPolicy.Normalize(currentRoot);
            var entries = ReadIndex();
            var changed = false;
            var warnings = new List<string>();
            foreach (var entry in entries.Where(e => e.RecordingId == id && (e.Legacy || !Paths.Equals(root, e.Root))).ToArray())
            {
                try
                {
                    // A disconnected share is not proof that its old files disappeared.
                    if (!Directory.Exists(entry.Root))
                    {
                        warnings.Add($"原导出目录暂时不可用，恢复连接后请刷新归档。{entry.Root}");
                        continue;
                    }
                    RequirePlain(entry.Root);
                    if (entry.Legacy)
                    {
                        if (responses is not null && entry.Digests is not null)
                            PurgeLegacy(entry, responses, null);
                        var old = LegacyFolders(entry).FirstOrDefault(Directory.Exists);
                        if (old is not null)
                        {
                            warnings.Add($"旧版外部稿件可能含已排除的内容，请核对 {old}");
                            continue;
                        }
                    }
                    else
                    {
                        var targets = (entry.Retired ?? []).Prepend(entry.Target()).ToArray();
                        if (responses is not null)
                            foreach (var target in targets) Retire(entry.Root, target);
                        var old = targets.Concat(entry.Edited ?? []).Select(item => item.PathIn(entry.Root)).FirstOrDefault(File.Exists);
                        if (old is not null)
                        {
                            warnings.Add($"原导出目录仍有旧稿，可能含已排除的内容，请核对 {old}");
                            continue;
                        }
                    }
                    if (responses is not null) changed |= entries.Remove(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    warnings.Add($"原导出目录有旧稿待核对，请解除占用后刷新归档。{entry.Root}");
                }
            }
            if (changed) SaveIndex(entries);
            return warnings.Count == 0 ? null : string.Join("\n", warnings.Distinct());
        }
    }

    // Old multi-format sets keep the ownership marker until all verified files are gone.
    // A partial or edited set is preserved if any byte cannot be independently attributed.
    private void PurgeLegacy(Entry entry, IReadOnlyDictionary<string, string> responses, TranscriptDocument? document)
    {
        foreach (var folder in LegacyFolders(entry))
        {
            if (!MatchesOwner(folder, entry.RecordingId)) continue;
            RetireResponses(folder, entry.RecordingId, Path.Combine(dataRoot, "responses"), responses);
            var digests = entry.Digests ?? LegacyTranscriptDigests(document);
            var files = Directory.GetFileSystemEntries(folder);
            if (files.Any(file => !Formats.Any(pair => pair.Name == Path.GetFileName(file)) ||
                Attributes(file) is not { } attr || !PlainFile(attr) ||
                !MatchesLegacyDigest(file, digests, entry.PendingWrites))) continue;
            foreach (var file in files.OrderBy(path => Path.GetFileName(path) == "转写稿.json")) File.Delete(file);
            DeleteEmpty(folder);
            DeleteEmpty(Path.GetDirectoryName(folder)!);
        }
    }

    private static bool MatchesLegacyDigest(string file, Dictionary<string, string>? digests, Dictionary<string, string>? pending)
    {
        var digest = Digest(file);
        return digest == digests?.GetValueOrDefault(Path.GetFileName(file)) || digest == pending?.GetValueOrDefault(Path.GetFileName(file));
    }

    private static Dictionary<string, string>? LegacyTranscriptDigests(TranscriptDocument? document)
    {
        if (document is null) return null;
        var digests = new Dictionary<string, string>();
        foreach (var (format, name) in Formats)
            ExportService.Export(document, format, name, (_, text) => digests[name] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
        return digests;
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

}
