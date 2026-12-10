using System.Text.RegularExpressions;

namespace MeetingAudioAgent.Core.Assistant;

/// <summary>A subject that comes back across meetings, such as a product code (5678, SDK) or a phrase (数据迁移).</summary>
public sealed record MeetingTopic(string Label, IReadOnlyList<Guid> MeetingIds);

/// <summary>
/// Finds recurring subjects from meeting titles, locally and without a model. Project names the user set by hand come
/// first. Identical titles count once, so a recording imported twice does not make a topic.
/// </summary>
public static partial class MeetingTopics
{
    private const int MinimumCodeTitles = 2;
    private const int MinimumPhraseTitles = 3;

    public static IReadOnlyList<MeetingTopic> Find(IEnumerable<(Guid Id, string Title)> meetings,
        IReadOnlyDictionary<Guid, string>? projects = null, int limit = 12)
    {
        var list = meetings.Where(meeting => !string.IsNullOrWhiteSpace(meeting.Title)).ToArray();
        var topics = new List<MeetingTopic>();
        if (projects is not null)
            foreach (var project in projects.Where(item => list.Any(meeting => meeting.Id == item.Key))
                         .GroupBy(item => item.Value.Trim(), StringComparer.OrdinalIgnoreCase))
                topics.Add(new(project.Key, project.Select(item => item.Key).ToArray()));

        var candidates = new Dictionary<string, (bool Code, HashSet<string> Titles, List<Guid> Meetings)>(StringComparer.Ordinal);
        foreach (var (id, title) in list)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match code in Code().Matches(title))
                if (code.Value.Length >= 3) keys.Add("c:" + code.Value.ToUpperInvariant());
            foreach (Match run in Han().Matches(title))
                for (var length = 4; length >= 3; length--)
                    for (var start = 0; start + length <= run.Value.Length; start++)
                    {
                        var gram = run.Value.Substring(start, length);
                        if (!Joiners.Contains(gram[0]) && !Joiners.Contains(gram[^1])) keys.Add("p:" + gram);
                    }
            foreach (var key in keys)
            {
                if (!candidates.TryGetValue(key, out var entry)) candidates[key] = entry = (key[0] == 'c', [], []);
                entry.Titles.Add(title.Trim());
                entry.Meetings.Add(id);
            }
        }

        var ranked = candidates.Where(item => item.Value.Titles.Count >= (item.Value.Code ? MinimumCodeTitles : MinimumPhraseTitles))
            .OrderByDescending(item => item.Value.Titles.Count).ThenByDescending(item => item.Key.Length).ThenBy(item => item.Key, StringComparer.Ordinal);
        foreach (var (key, entry) in ranked)
        {
            if (topics.Count >= limit) break;
            var label = key[2..];
            var set = entry.Meetings.ToHashSet();
            // "数据迁移" and "据迁移方" describe the same meetings; keep the first, stronger one.
            if (topics.Any(topic => topic.Label.Equals(label, StringComparison.OrdinalIgnoreCase)
                    || !entry.Code && SharesTwoCharacters(topic.Label, label) && Overlap(topic.MeetingIds, set) >= 0.6))
                continue;
            topics.Add(new(label, entry.Meetings.Distinct().ToArray()));
        }
        return topics;
    }

    private static readonly HashSet<char> Joiners = ['与', '和', '及', '的', '了', '在', '对', '是', '中', '后', '向', '并', '或'];

    private static bool SharesTwoCharacters(string left, string right)
    {
        for (var i = 0; i + 2 <= right.Length; i++)
            if (left.Contains(right.Substring(i, 2), StringComparison.Ordinal)) return true;
        return false;
    }

    private static double Overlap(IReadOnlyList<Guid> left, HashSet<Guid> right) =>
        right.Count == 0 ? 0 : left.Count(right.Contains) / (double)Math.Min(left.Count, right.Count);

    [GeneratedRegex(@"[A-Za-z]*\d{3,}[A-Za-z0-9]*|[A-Z][A-Za-z]*[A-Z][A-Za-z0-9]*")]
    private static partial Regex Code();

    [GeneratedRegex(@"[一-鿿]+")]
    private static partial Regex Han();
}
