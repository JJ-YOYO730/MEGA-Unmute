using System.Globalization;

namespace MeetingAudioAgent.Core.Export;

public static class UnifiedArchiveLayout
{
    public const string DefaultRootName = "Unmute";
    public const string LegacyCleanupDirectoryName = "_旧归档待清理";
    public const string FilteredDirectoryName = "已过滤";
    public const string UnknownDate = "日期未知";
    private const string InvalidCharacters = "\\/:*?\"<>|";
    private const string FullWidthCharacters = "＼／：＊？＂＜＞｜";
    private const int MaximumTitleLength = 64;

    public static string DefaultRootPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), DefaultRootName);

    public static bool IsIgnoredDirectoryName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && (name.Equals(LegacyCleanupDirectoryName, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith('_'));

    public static string CleanTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return "未命名会议";

        var safe = new string(title.Select(character =>
        {
            var invalid = InvalidCharacters.IndexOf(character);
            return invalid >= 0 ? FullWidthCharacters[invalid] : char.IsControl(character) ? '_' : character;
        }).ToArray()).Trim().Trim(' ', '.');

        const string merged = "（合并录音）";
        var suffix = safe.EndsWith(merged, StringComparison.Ordinal) ? merged : "";
        if (suffix.Length > 0)
            safe = safe[..^suffix.Length].TrimEnd(' ', '.');

        var limit = MaximumTitleLength - suffix.Length;
        if (safe.Length > limit)
            safe = safe[..(char.IsHighSurrogate(safe[limit - 1]) ? limit - 1 : limit)].TrimEnd(' ', '.');

        return (safe.Length == 0 ? "未命名会议" : safe) + suffix;
    }

    public static string WeekBucket(DateOnly? day)
    {
        if (day is not { } known)
            return UnknownDate;

        var monday = known.AddDays(-(((int)known.DayOfWeek + 6) % 7));
        var sunday = monday.AddDays(Math.Min(6, DateOnly.MaxValue.DayNumber - monday.DayNumber));
        return FormattableString.Invariant($"{monday:yyyy-MM-dd}至{sunday:yyyy-MM-dd}");
    }

    public static string WeekBucket(DateTimeOffset? localStart) =>
        localStart is { } start ? WeekBucket(DateOnly.FromDateTime(start.DateTime)) : UnknownDate;

    // The existing index field "Week" is a relative bucket. Older entries have a single
    // component. Only accept a second component if it exactly matches a generated calendar path.
    private const string Weekdays = "日一二三四五六";
    public static string DayBucket(DateOnly? day) =>
        day is { } date ? Path.Combine(WeekBucket(day),
            FormattableString.Invariant($"{date:yyyy-MM-dd} 星期{Weekdays[(int)date.DayOfWeek]}")) : UnknownDate;

    public static string DayBucket(DateTimeOffset? localStart) =>
        DayBucket(localStart is { } start ? DateOnly.FromDateTime(start.DateTime) : (DateOnly?)null);

    internal static bool IsDayBucket(string? bucket)
    {
        if (string.IsNullOrEmpty(bucket)) return false;
        return TrySplitDay(Path.GetFileName(bucket), out var day) && bucket == DayBucket(day);
    }

    internal static bool TrySplitDay(string? directory, out DateOnly day)
    {
        day = default;
        if (directory is not { Length: 14 } || !DateOnly.TryParseExact(directory.AsSpan(0, 10), "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out day)) return false;
        return directory == Path.GetFileName(DayBucket(day));
    }

    internal static void DeleteEmptyBucket(string root, string bucket)
    {
        var folder = Path.Combine(root, bucket);
        DeleteIfEmpty(folder);
        if (IsDayBucket(bucket)) DeleteIfEmpty(Path.GetDirectoryName(folder)!);
    }

    internal static void DeleteIfEmpty(string folder)
    {
        try
        {
            if (Directory.Exists(folder) && StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(folder),
                Intake.PathPolicy.Normalize(folder))) Directory.Delete(folder, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static string FolderStem(DateOnly? day, TimeOnly? startTime, string? title)
    {
        var safeTitle = CleanTitle(title);
        if (day is null) return $"{UnknownDate} {safeTitle}";
        return startTime is { } time
            ? FormattableString.Invariant($"{time:HH-mm} {safeTitle}")
            : $"时间未知 {safeTitle}";
    }

    public static string FolderStem(DateTimeOffset? localStart, string? title) =>
        localStart is { } start
            ? FolderStem(DateOnly.FromDateTime(start.DateTime), TimeOnly.FromDateTime(start.DateTime), title)
            : FolderStem(null, null, title);

    public static string FilePrefix(DateOnly? day, string? title)
    {
        var safeTitle = CleanTitle(title);
        return day is { } known
            ? FormattableString.Invariant($"{known:yyyy-MM-dd}_{safeTitle}")
            : safeTitle;
    }

    public static string FilePrefix(DateTimeOffset? localStart, string? title) =>
        FilePrefix(localStart is { } start ? DateOnly.FromDateTime(start.DateTime) : null, title);

    public static string RawAudioFileName(DateOnly? day, string? title, string extension, int? segmentIndex = null)
    {
        var ext = string.IsNullOrWhiteSpace(extension) ? ".mp3" : extension.StartsWith('.') ? extension : "." + extension;
        return segmentIndex is { } index
            ? FormattableString.Invariant($"原始录音-{index:00}{ext}")
            : $"原始录音{ext}";
    }

    public static string RawAudioFileName(DateTimeOffset? localStart, string? title, string extension, int? segmentIndex = null) =>
        RawAudioFileName(localStart is { } start ? DateOnly.FromDateTime(start.DateTime) : null, title, extension, segmentIndex);

    public const string TranscriptName = "原始转写稿.md";
    public const string MinutesName = "会议纪要.html";
}
