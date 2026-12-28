namespace MeetingAudioAgent.Core.Meetings;

internal sealed partial class MinutesArchive
{
    // Owned by one reconciliation pass. Interactive updates and every index mutation
    // continue to parse their own copy. All accesses to this view are under Gate.
    private ScanIndex? IndexForScan { get; init; }
    internal MinutesArchive OpenScan() => new(dataRoot) { IndexForScan = new() };

    private ArchiveEntry? ReadEntry(string root, Guid id)
    {
        using var file = OpenIndex();
        if (file is null) return null;
        return IndexForScan is { } scan && file.Length <= 4 * 1024 * 1024
            ? scan.Lookup(file, root, id)
            : FindEntry(ParseIndex(file), root, id);
    }

    private sealed class ScanIndex
    {
        private byte[]? previous;
        private byte[] buffer = [];
        private readonly Dictionary<string, Dictionary<Guid, ArchiveEntry>> byRoot = new(FileNames);

        internal ArchiveEntry? Lookup(FileStream file, string root, Guid id)
        {
            // Compare actual bytes even after an atomic replace with the same size and
            // timestamp. Never reuse knowledge of the HTML file or its digest.
            var length = checked((int)file.Length);
            if (buffer.Length < length) buffer = new byte[length];
            var content = buffer.AsSpan(0, length);
            file.ReadExactly(content);
            if (file.Position != file.Length) throw new IOException("会议纪要归档索引正在更新。");
            if (previous is null || !content.SequenceEqual(previous))
            {
                using var image = new MemoryStream(buffer, 0, length, writable: false);
                var entries = ParseIndex(image);
                byRoot.Clear();
                foreach (var entry in entries)
                {
                    if (entry.Current.Location.FileName is null) continue;
                    if (!byRoot.TryGetValue(entry.Root, out var index))
                        byRoot[entry.Root] = index = [];
                    index.TryAdd(entry.MeetingId, entry); // Same first match as FindEntry.
                }
                previous = content.ToArray();
            }
            return byRoot.GetValueOrDefault(root)?.GetValueOrDefault(id);
        }
    }
}
