using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Export;

namespace MeetingAudioAgent.Core.Intake;

internal sealed record ImportedCapture(Guid Id, CaptureMetadata Metadata, long DurationMs);

internal sealed class CaptureArchiveReceipt(string stateRoot, string defaultOutput)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private sealed record Receipt(int SchemaVersion, Guid Id, DateTimeOffset StartedAt, DateTimeOffset EndedAt,
        TimeSpan Duration, bool Interrupted, long FileLength, string? Sha256, Report? Report);
    private sealed record Report(string? Title);

    private Dictionary<(long Length, string Sha), Receipt>? _receipts;

    public static bool HasEvidence(string path) => File.Exists(path + ".capture.json") || PortableCaptureTag.HasMarker(path);

    public static bool LooksLikeArchive(string path) =>
        Path.GetFileName(path).Equals("原始录音.mp3", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(path).EndsWith("_原始录音.mp3", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileNameWithoutExtension(path).Contains("_capture_", StringComparison.OrdinalIgnoreCase);

    // Per explicit import only. Read small metadata files at most once even for a multi-year archive.
    private Dictionary<(long, string), Receipt> LocalReceipts(CancellationToken ct)
    {
        if (_receipts is not null) return _receipts;
        var result = new Dictionary<(long, string), Receipt>();
        var directory = Path.Combine(stateRoot, "capture", "capture-metadata");
        try
        {
            if (Directory.Exists(directory))
                foreach (var path in Directory.EnumerateFiles(directory, "*.capture.json"))
                {
                    ct.ThrowIfCancellationRequested();
                    if (ReadReceipt(path) is { } receipt &&
                        Path.GetFileName(path).Equals(receipt.Id.ToString("N") + ".capture.json", StringComparison.OrdinalIgnoreCase))
                        result.TryAdd((receipt.FileLength, receipt.Sha256!.ToUpperInvariant()), receipt);
                }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return _receipts = result;
    }

    private static Receipt? ReadReceipt(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length is <= 0 or > 1_048_576 || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            var receipt = JsonSerializer.Deserialize<Receipt>(File.ReadAllText(path), Options);
            return receipt is { SchemaVersion: 2, FileLength: > 0, Sha256.Length: 64 } && receipt.Id != Guid.Empty &&
                receipt.StartedAt != default && receipt.EndedAt >= receipt.StartedAt &&
                receipt.Duration > TimeSpan.Zero && receipt.Duration <= TimeSpan.FromDays(365) ? receipt : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or FormatException) { return null; }
    }

    public ImportedCapture? Read(SnapshotResult snapshot, CancellationToken ct)
    {
        var source = snapshot.Version;
        if (!Path.GetExtension(source.Path).Equals(".mp3", StringComparison.OrdinalIgnoreCase)) return null;
        var stem = Path.GetFileNameWithoutExtension(source.Path);
        var directory = new FileInfo(source.Path).Directory;
        var receipt = ReadReceipt(source.Path + ".capture.json");
        if (receipt?.FileLength != source.Length || !string.Equals(receipt.Sha256, snapshot.Sha256, StringComparison.OrdinalIgnoreCase))
            receipt = null;
        if (receipt is null && LooksLikeArchive(source.Path) && !PortableCaptureTag.HasMarker(snapshot.SnapshotPath))
            receipt = LocalReceipts(ct).GetValueOrDefault((source.Length, snapshot.Sha256.ToUpperInvariant()));

        // A verified receipt already covers the full file including any tag.
        if (receipt is null)
        {
            if (PortableCaptureTag.Read(snapshot.SnapshotPath, ct) is not { } tag) return null;
            receipt = new(2, tag.Id, tag.Start, tag.End, tag.Duration, tag.Interrupted, source.Length, snapshot.Sha256, null);
        }

        var root = defaultOutput;
        var title = receipt.Report?.Title?.Trim();
        if (stem.EndsWith("_capture_" + receipt.Id.ToString("N"), StringComparison.OrdinalIgnoreCase))
        {
            var legacy = directory;
            while (legacy is not null && legacy.Name != "原始录音") legacy = legacy.Parent;
            if (legacy?.Parent is { } archive) root = archive.FullName;
        }
        else if (stem == "原始录音" && directory?.Parent is { Parent: { Parent: { } archiveRoot } week } calendar &&
            UnifiedArchiveLayout.TrySplitDay(calendar.Name, out var date) && week.Name == UnifiedArchiveLayout.WeekBucket(date))
        {
            root = archiveRoot.FullName;
            if (string.IsNullOrWhiteSpace(title) && directory.Name.IndexOf(' ') is > 0 and var space)
                title = directory.Name[(space + 1)..];
        }
        else if (stem.EndsWith("_原始录音", StringComparison.Ordinal) && stem.Length > 16 &&
            DateOnly.TryParseExact(stem[..10], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var day) && stem[10] == '_')
        {
            if (directory?.Parent?.Parent is { } archive && directory.Parent.Name == UnifiedArchiveLayout.WeekBucket(day))
                root = archive.FullName;
            if (string.IsNullOrWhiteSpace(title)) title = stem[11..^5];
        }
        return new(receipt.Id, new CaptureMetadata(root, string.IsNullOrWhiteSpace(title) ? stem : title,
            receipt.StartedAt, receipt.EndedAt, receipt.Interrupted), (long)receipt.Duration.TotalMilliseconds);
    }
}
