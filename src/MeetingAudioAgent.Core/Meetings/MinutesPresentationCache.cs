using System.Diagnostics.CodeAnalysis;

namespace MeetingAudioAgent.Core.Meetings;

// Rebuildable views only. Limit both the number of retained speaker maps and the
// UTF-16 payload of the rendered minutes. The source of truth remains in SQLite.
internal sealed class MinutesPresentationCache<T>(Func<T, MinutesVersion> versionOf,
    int capacity, long textBytes) where T : class
{
    private sealed record Entry(Guid Key, T Value, long Size);
    private readonly Dictionary<Guid, LinkedListNode<Entry>> items = [];
    private readonly LinkedList<Entry> order = new();
    private readonly object gate = new();
    private long size;

    public bool TryGetValue(MinutesVersion source, [NotNullWhen(true)] out T? value)
    {
        lock (gate)
        {
            if (items.TryGetValue(source.Id, out var node))
            {
                var version = versionOf(node.Value.Value);
                if (version.EditRevision == source.EditRevision && version.InputVersion == source.InputVersion
                    && version.MeetingId == source.MeetingId)
                {
                    order.Remove(node);
                    order.AddFirst(node);
                    value = node.Value.Value;
                    return true;
                }
            }
        }
        value = null;
        return false;
    }

    public T Store(T value)
    {
        var version = versionOf(value);
        var a = version.Artifact;
        var bytes = sizeof(char) * ((long)(a.DataJson?.Length ?? 0) + (a.Html?.Length ?? 0) + (a.PlainText?.Length ?? 0));
        lock (gate)
        {
            if (items.TryGetValue(version.Id, out var previous)) Remove(previous);
            if (bytes > textBytes || capacity <= 0) return value;
            while ((items.Count >= capacity || size + bytes > textBytes) && order.Last is { } last) Remove(last);
            items.Add(version.Id, order.AddFirst(new Entry(version.Id, value, bytes)));
            size += bytes;
        }
        return value;
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        items.Remove(node.Value.Key);
        order.Remove(node);
        size -= node.Value.Size;
    }
}
