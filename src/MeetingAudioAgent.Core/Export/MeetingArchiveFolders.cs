using System.Text.Json;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Export;

// Both durable indexes double as reservations. Hold this gate from selection through saving
// the pending entry, so reverse completion, a process restart or a locked file cannot swap IDs.
internal sealed class MeetingArchiveFolders
{
    internal static readonly object Gate = new();
    internal sealed record Slot(Guid Id, string Root, string Week, string Stem, string Requested, bool Current);
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private readonly Slot[] reservations;
    private readonly string root;
    private readonly Guid owner;
    private readonly HashSet<string> raw;

    internal MeetingArchiveFolders(string dataRoot, string root, Guid id, IEnumerable<string>? ownedRaw = null,
        string? captureJournal = null)
    {
        this.root = root;
        owner = id;
        raw = (ownedRaw ?? []).ToHashSet(Paths);
        reservations = new TranscriptExportArchive(dataRoot).Reservations()
            .Concat(new MinutesArchive(dataRoot).Reservations())
            .Concat(CaptureReservations(captureJournal ?? Path.Combine(dataRoot, "capture", "capture-journal")))
            .Where(slot => Paths.Equals(root, slot.Root)).ToArray();
    }

    private sealed record PendingCapture(Guid Id, string? TargetPath, string? DestinationPath);
    private static readonly JsonSerializerOptions CaptureJson = new(JsonSerializerDefaults.Web);

    // Between preparing a capture and opening its encoder the directory may still be empty.
    // The recovery journal reserves that slot even after a crash. Never infer an owner from a title.
    private static IEnumerable<Slot> CaptureReservations(string journal)
    {
        if (!Directory.Exists(journal)) yield break;
        foreach (var path in Directory.EnumerateFiles(journal, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)) continue;
            PendingCapture? capture;
            try
            {
                using var stream = File.OpenRead(path);
                capture = JsonSerializer.Deserialize<PendingCapture>(stream, CaptureJson);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
            { continue; }
            if (capture is null || (capture.DestinationPath ?? capture.TargetPath) is not { Length: > 0 } file
                || capture.Id != id || !Path.IsPathFullyQualified(file)
                || Path.GetDirectoryName(file) is not { } folder || Path.GetDirectoryName(folder) is not { } bucket
                || Path.GetDirectoryName(bucket) is not { } root) continue;
            var stem = Path.GetFileName(folder);
            var dayPath = Path.Combine(Path.GetFileName(root), Path.GetFileName(bucket));
            if (UnifiedArchiveLayout.IsDayBucket(dayPath) && Path.GetDirectoryName(root) is { } archive)
                yield return new(id, archive, dayPath, stem, stem, false);
            else
                yield return new(id, root, Path.GetFileName(bucket), stem, stem, false);
        }
    }

    internal IEnumerable<string> Candidates(string week, string requested)
    {
        var preferred = reservations.Where(s => s.Id == owner && s.Current && Paths.Equals(s.Week, week) &&
                Paths.Equals(s.Requested, requested)).Select(s => s.Stem).Distinct(Paths).ToArray();
        foreach (var stem in preferred)
            if (CanUse(week, stem)) yield return stem;
        // A capture may have got a suffix before either text artifact existed.
        foreach (var file in raw)
        {
            var folder = Path.GetDirectoryName(file);
            if (folder is not null && Paths.Equals(Path.GetDirectoryName(folder), Path.Combine(root, week)) &&
                Path.GetFileName(folder) is { } actual && Matches(actual, requested) && CanUse(week, actual)) yield return actual;
        }
        for (var n = 1; n <= 10000; n++)
        {
            var stem = n == 1 ? requested : FormattableString.Invariant($"{requested}-{n:00}");
            if (!preferred.Contains(stem, Paths) && CanUse(week, stem)) yield return stem;
        }
        throw new IOException("没有可用的会议归档目录，请检查同名文件或目录。");
    }

    private static bool Matches(string value, string requested) =>
        Paths.Equals(value, requested) || value.StartsWith(requested + "-", StringComparison.OrdinalIgnoreCase) &&
        int.TryParse(value.AsSpan(requested.Length + 1), out var number) && number >= 2;

    public bool CanUse(string week, string stem, bool allowUntracked = false)
    {
        var matches = reservations.Where(slot => Paths.Equals(slot.Week, week) && Paths.Equals(slot.Stem, stem)).ToArray();
        if (matches.Any(slot => slot.Id != owner)) return false;
        var folder = Path.Combine(root, week, stem);
        if (!Paths.Equals(PathPolicy.Normalize(folder), folder) || File.Exists(folder)) return false;
        if (matches.Length > 0 || !Directory.Exists(folder) || allowUntracked) return true;
        // No index entry: never infer ownership from a similar title, a suffix, or equal text.
        return Directory.EnumerateFileSystemEntries(folder).All(raw.Contains);
    }

    internal static string NumberedFile(string name, int n) =>
        FormattableString.Invariant($"{Path.GetFileNameWithoutExtension(name)}-{n:00}{Path.GetExtension(name)}");
}
