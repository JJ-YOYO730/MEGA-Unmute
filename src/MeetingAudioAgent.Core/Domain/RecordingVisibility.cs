namespace MeetingAudioAgent.Core.Domain;

public enum RecordingVisibility { Library, Filtered, RecentlyDeleted }

internal sealed record AudioRecycleEntry(Guid SourceId, string BackupPath, bool Moved = false);

internal sealed record RecordingExclusion(Guid RecordingId, RecordingVisibility Visibility, DateTimeOffset SinceUtc)
{
    internal static RecordingExclusion Filtered(Guid id, DateTimeOffset now, string reason) => new(id, RecordingVisibility.Filtered, now)
    { FilteredAtUtc = now, FilterReason = reason };

    public DateTimeOffset? FilteredAtUtc { get; init; }
    public string? FilterReason { get; init; }
    public Guid? DeletionGroup { get; init; }
    public IReadOnlyDictionary<Guid, string>? RecycleSourceVersions { get; init; }
    public bool RecycleCompleted { get; init; }
    public bool RestoreRequested { get; init; }
    public bool Purging { get; init; }
    public IReadOnlyList<AudioRecycleEntry> Audio { get; init; } = [];
}
