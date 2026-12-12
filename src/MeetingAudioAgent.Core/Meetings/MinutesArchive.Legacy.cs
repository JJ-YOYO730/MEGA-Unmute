using System.Globalization;

namespace MeetingAudioAgent.Core.Meetings;

internal sealed partial class MinutesArchive
{
    private static (string Html, string Text) LegacyPair(string root, ArchiveLocation location) =>
        (Path.Combine(root, "HTML", location.Week, location.Stem + ".html"),
            Path.Combine(root, "TXT", location.Week, location.Stem + ".txt"));

    // Earlier releases wrote two parallel files. Validate both, even though only the HTML is
    // published today. A copy discovered by matching bytes never grants deletion rights.
    private static ArchiveContent? FindLegacyContent(List<ArchiveEntry> entries, string root, MinutesVersion version,
        DateOnly? day, TimeOnly? time, string? legacyDirectory, MinutesArtifact? saved)
    {
        var legacyRoot = Path.Combine(root, ArchiveName);
        if (!Directory.Exists(legacyRoot) || !IsPlainPath(legacyRoot)) return null;
        var indexed = entries.Where(e => FileNames.Equals(e.Root, legacyRoot) && e.Current.Location.FileName is null).ToList();
        if (indexed.Find(e => e.MeetingId == version.MeetingId) is { } entry)
        {
            foreach (var target in entry.Retired.Prepend(entry.Current))
            {
                var (html, text) = LegacyPair(legacyRoot, target.Location);
                if (ReadVerified(html, text, target.Digests) is { } content) return content;
            }
            return null;
        }

        var known = new HashSet<ArchiveDigests>();
        void Remember(MinutesArtifact artifact)
        {
            known.Add(new(Digest(artifact.Html), Digest(ApprovedMinutesTemplate.CurrentPlainText(artifact))));
            known.Add(new(Digest(artifact.Html), Digest(artifact.PlainText)));
        }
        Remember(version.Artifact);
        if (saved is not null) Remember(saved);
        if (legacyDirectory is not null && Directory.Exists(legacyDirectory) && IsPlainPath(legacyDirectory) &&
            Path.GetFileName(legacyDirectory).EndsWith("_" + version.MeetingId.ToString("N"), StringComparison.OrdinalIgnoreCase))
            known.Add(new(ReadDigest(Path.Combine(legacyDirectory, "会议纪要.html")), ReadDigest(Path.Combine(legacyDirectory, "会议纪要.txt"))));

        var buckets = new List<(string Week, string Prefix)>();
        if (day.HasValue)
        {
            buckets.Add((Export.UnifiedArchiveLayout.WeekBucket(day), day.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "_"));
            buckets.Add((Export.UnifiedArchiveLayout.WeekBucket(day), day.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture)));
        }
        if (time is null || day is null) buckets.Add(("日期未知", "日期未知_"));
        ArchiveContent? match = null;
        foreach (var (week, prefix) in buckets)
        {
            var folder = Path.Combine(legacyRoot, "HTML", week);
            if (!Directory.Exists(folder) || !IsPlainPath(folder)) continue;
            foreach (var html in Directory.EnumerateFiles(folder, "*.html"))
            {
                var stem = Path.GetFileNameWithoutExtension(html);
                if (!IsSafeComponent(stem) || !stem.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var location = new ArchiveLocation(week, stem);
                if (!IsAvailable(indexed, legacyRoot, location, version.MeetingId)) continue;
                var (_, text) = LegacyPair(legacyRoot, location);
                var digests = new ArchiveDigests(ReadDigest(html), ReadDigest(text));
                if (!known.Contains(digests) || ReadVerified(html, text, digests) is not { } verified) continue;
                if (match is not null) return null;
                match = verified;
            }
        }
        return match;
    }

    private static ArchiveContent? ReadVerified(string html, string text, ArchiveDigests expected)
    {
        if (expected.Html is null or DirectoryDigest || expected.Text is null or DirectoryDigest ||
            ReadDigest(html) != expected.Html || ReadDigest(text) != expected.Text) return null;
        var bytes = ArchiveContent.FromBytes(File.ReadAllBytes(html));
        return bytes.Digests.Html == expected.Html ? bytes : null;
    }
}
