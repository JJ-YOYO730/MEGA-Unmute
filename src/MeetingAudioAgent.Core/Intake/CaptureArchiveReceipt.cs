using System.Text.Json;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core.Intake;

internal sealed record ImportedCapture(Guid Id, CaptureMetadata Metadata, long DurationMs);

internal static class CaptureArchiveReceipt
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private sealed record Receipt(int SchemaVersion, Guid Id, DateTimeOffset StartedAt, DateTimeOffset EndedAt,
        TimeSpan Duration, bool Interrupted, long FileLength, string? Sha256, Report? Report);
    private sealed record Report(string? Title);

    public static ImportedCapture? Read(SnapshotResult snapshot)
    {
        var source = snapshot.Version;
        if (!Path.GetExtension(source.Path).Equals(".mp3", StringComparison.OrdinalIgnoreCase)) return null;
        var directory = new FileInfo(source.Path).Directory;
        while (directory is not null && directory.Name != "原始录音") directory = directory.Parent;
        if (directory?.Parent is not { } archive) return null;
        var receipt = new FileInfo(source.Path + ".capture.json");
        try
        {
            if (!receipt.Exists || receipt.Length is <= 0 or > 1_048_576) return null;
            var value = JsonSerializer.Deserialize<Receipt>(File.ReadAllText(receipt.FullName), Options);
            if (value is not { SchemaVersion: 2 } || value.Id == Guid.Empty
                || !Path.GetFileNameWithoutExtension(source.Path).EndsWith("_capture_" + value.Id.ToString("N"), StringComparison.OrdinalIgnoreCase)
                || value.FileLength != source.Length || !string.Equals(value.Sha256, snapshot.Sha256, StringComparison.OrdinalIgnoreCase)
                || value.StartedAt == default || value.EndedAt < value.StartedAt || value.Duration <= TimeSpan.Zero) return null;
            var title = value.Report?.Title?.Trim();
            return new ImportedCapture(value.Id,
                new CaptureMetadata(archive.FullName, string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(source.Path) : title,
                    value.StartedAt, value.EndedAt, value.Interrupted), (long)value.Duration.TotalMilliseconds);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or FormatException) { return null; }
    }
}
