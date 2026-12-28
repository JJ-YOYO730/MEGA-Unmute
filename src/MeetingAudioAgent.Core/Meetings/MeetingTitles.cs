using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MeetingAudioAgent.Core.Meetings;

public static partial class MeetingTitles
{
    private const int LegacyMaxLength = 20;
    private const int MaxGeneratedLength = 240;

    internal static string Original(StoredMeeting meeting) =>
        string.IsNullOrWhiteSpace(meeting.Capture?.Title) ? Path.GetFileNameWithoutExtension(meeting.RecordingName) : meeting.Capture.Title.Trim();

    internal static bool IsDefault(StoredMeeting meeting, string original) =>
        GenericLabel(original) is not null || meeting.Capture is null || QuickMeeting().IsMatch(original.Trim()) ||
        SameName(original, Path.GetFileNameWithoutExtension(meeting.RecordingName)) || AudioFilename().IsMatch(original);

    internal static string ForTranscriptExport(string? savedTitle, string? captureTitle, string recordingName, bool isCombined)
    {
        const string merged = "（合并录音）";
        var stem = Path.GetFileNameWithoutExtension(recordingName);
        var title = !string.IsNullOrWhiteSpace(savedTitle) && !SameName(savedTitle, stem) ? savedTitle.Trim()
            : !string.IsNullOrWhiteSpace(captureTitle) && !SameName(captureTitle, stem) ? captureTitle.Trim()
            : TranscriptFilenameTitle(stem);
        if (isCombined && title.EndsWith(merged, StringComparison.Ordinal)) title = title[..^merged.Length].TrimEnd();
        if (isCombined && title.Equals("Meeting", StringComparison.OrdinalIgnoreCase)) title = "";
        if (GenericLabel(title) is { Length: > 0 } platform) title = platform;
        if (title.Length == 0) title = "未命名会议";
        return isCombined ? title + merged : title;
    }

    private static string TranscriptFilenameTitle(string stem)
    {
        var cleaned = MeetingTime.WithoutFilenameTimestamp(stem).Trim(' ', '\t', '_', '-', '.', '·');
        if (cleaned.Equals("Meeting", StringComparison.OrdinalIgnoreCase)) return "";
        if (cleaned.Length > 7 && cleaned.StartsWith("Meeting", StringComparison.OrdinalIgnoreCase)
            && cleaned[7] is ' ' or '\t' or '_' or '-' or '.')
            cleaned = cleaned[7..].TrimStart(' ', '\t', '_', '-', '.', '·');
        if (cleaned.StartsWith("capture_", StringComparison.OrdinalIgnoreCase) && Guid.TryParse(cleaned[8..], out _)
            || Guid.TryParse(cleaned, out _))
            return "";
        return cleaned;
    }

    internal static (string Title, string? SourceLabel, bool CanUndo) Display(StoredMeeting meeting, string? minutesTitle,
        bool preferLegacyTitle = false)
    {
        var original = Original(meeting);
        var previous = meeting.TitleBackfill;
        var manual = meeting.UserTitle ?? meeting.ManualMinutesTitle;
        var suggestion = previous?.SourceSpeakerExclusionVersion == meeting.Source.SpeakerExclusionVersion ? previous?.SuggestedTitle : null;
        var title = manual ?? (previous is { Undone: true } ? previous.OriginalTitle : suggestion)
            ?? ((preferLegacyTitle || !IsDefault(meeting, original)) && !string.IsNullOrWhiteSpace(minutesTitle) ? minutesTitle : original);
        var label = !SameName(title, original) ? ApplicationName(original) ?? FileApplicationName(meeting.RecordingName) : null;
        return (title, label, manual is null && previous is { Undone: false } && suggestion is not null);
    }

    internal static MeetingTitleBackfill? FromVersion(StoredMeeting meeting, MinutesVersion version)
    {
        var original = Original(meeting);
        if (meeting.UserTitle is not null || meeting.ManualMinutesTitle is not null || !IsDefault(meeting, original)
            || meeting.TitleBackfill is { Undone: true }
            || meeting.TitleBackfill?.VersionId == version.Id || version.Artifact.IsProvisional
            || version.SourceSpeakerExclusionVersion != meeting.Source.SpeakerExclusionVersion
            || MinutesPresentation.IsHistoricalFallback(version))
            return null;

        var proposed = ExtractTitle(version.Artifact, original, meeting.RecordingName, legacy: !version.UseFullTitle);
        if (proposed is null && meeting.TitleBackfill is { } previous
            && previous.SourceSpeakerExclusionVersion == version.SourceSpeakerExclusionVersion)
            proposed = previous.SuggestedTitle;
        return new(original, proposed, version.Id, SourceSpeakerExclusionVersion: version.SourceSpeakerExclusionVersion);
    }

    internal static string? ExtractTitle(MinutesArtifact artifact, string original, string recordingName, bool legacy = true)
    {
        JsonObject? data = null;
        try { data = JsonNode.Parse(artifact.DataJson) as JsonObject; }
        catch (JsonException) { /* A legacy artifact may only have its saved plain-text representation. */ }

        if (UsableTitle(artifact.Auxiliary.Title, original, recordingName, legacy, data) is { } saved) return saved;
        if (data is not null && TitleFromData(data, original, recordingName, legacy) is { } title) return title;

        using var reader = new StringReader(artifact.PlainText ?? "");
        for (var index = 0; index < 6 && reader.ReadLine() is { } line; index++)
        {
            var match = PlainTextHeading().Match(line);
            if (match.Success && UsableTitle(match.Groups["title"].Value, original, recordingName, legacy) is { } heading) return heading;
        }
        return null;
    }

    internal static string? TitleFromData(JsonObject data, string original, string recordingName, bool legacy = false)
    {
        if (UsableTitle(Text(data), original, recordingName, legacy, data) is { } title) return title;

        foreach (var group in new[] { "topics", "chapters" })
        {
            if (data[group] is not JsonArray headings) continue;
            foreach (var heading in headings.OfType<JsonObject>())
                if (UsableTitle(Text(heading), original, recordingName, legacy) is { } topic) return topic;
        }
        return null;
    }

    private static string? UsableTitle(string? value, string original, string recordingName, bool legacy,
        JsonObject? data = null)
    {
        if (legacy) value = Untruncated(value, data);
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = MinutesIdentityText.Clean(Whitespace().Replace(value, " ").Trim());
        text = text.Trim(' ', '。', '.', '！', '!', '？', '?', '，', ',', '；', ';', '：', ':');
        if (text.Length == 0 || SameName(text, original) || SameName(text, recordingName) ||
            SameName(text, Path.GetFileNameWithoutExtension(recordingName)) || GenericLabel(text) is not null ||
            AudioFilename().IsMatch(text) || GenericHeading().IsMatch(text) || !text.EnumerateRunes().Any(Rune.IsLetter))
            return null;

        var boundaries = StringInfo.ParseCombiningCharacters(text);
        if (boundaries.Length < 2) return null;
        // For new minutes, fall back to a complete topic if the model returned a paragraph.
        // The archive already limits folder names independently of the displayed title.
        if (!legacy) return boundaries.Length <= MaxGeneratedLength ? text : null;
        return boundaries.Length <= LegacyMaxLength ? text : Shorten(text, boundaries[LegacyMaxLength]);
    }

    /// <summary>Cuts a long title without splitting a Latin word or number and without ending on a joining word.</summary>
    internal static string Shorten(string text, int cut)
    {
        static bool Word(char value) => char.IsAsciiLetterOrDigit(value);
        if (Word(text[cut - 1]) && Word(text[cut]))
        {
            var start = cut;
            while (start > 0 && Word(text[start - 1])) start--;
            if (start > 0) cut = start;
        }
        var shortened = text[..cut];
        string previous;
        do
        {
            previous = shortened;
            shortened = shortened.TrimEnd(' ', '·', '、', '，', ',', '；', ';', '：', ':', '-', '/', '（', '(');
            foreach (var joiner in new[] { "以及", "及", "与", "和", "并", "或" })
                if (shortened.Length > joiner.Length + 1 && shortened.EndsWith(joiner, StringComparison.Ordinal))
                { shortened = shortened[..^joiner.Length]; break; }
        } while (shortened != previous);
        return shortened.Length == 0 ? text[..cut] : shortened;
    }

    /// <summary>
    /// Earlier versions stored a title cut at <see cref="LegacyMaxLength"/> characters. When that title is the start of a
    /// longer section heading, use the heading so it can be shortened at a sensible place.
    /// </summary>
    private static string? Untruncated(string? title, JsonObject? data)
    {
        if (string.IsNullOrWhiteSpace(title) || data is null) return title;
        var prefix = title.Trim();
        foreach (var group in new[] { "topics", "chapters" })
        {
            if (data[group] is not JsonArray headings) continue;
            foreach (var heading in headings.OfType<JsonObject>())
                if (Text(heading)?.Trim() is { } full && full.Length > prefix.Length
                    && full.StartsWith(prefix, StringComparison.Ordinal)) return full;
        }
        return title;
    }

    private static bool SameName(string left, string right) => left.Trim().Equals(right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string? Text(JsonObject value) =>
        value["title"] is JsonValue node && node.TryGetValue<string>(out var title) ? title : null;

    /// <summary>Returns a platform label, an empty string for an unnamed meeting, or null for a specific title.</summary>
    public static string? GenericLabel(string title) => TitleSeparators().Replace(title, "").ToLowerInvariant() switch
    {
        "钉钉会议" or "钉钉" or "dingtalk" or "dingtalk会议" or "dingtalkmeeting" => "钉钉会议",
        "飞书会议" or "飞书" or "feishu会议" or "larkmeeting" => "飞书会议",
        "腾讯会议" or "wemeet" or "wemeet会议" or "wemeetapp会议" or "tencentmeeting" => "腾讯会议",
        "企业微信会议" or "企业微信" or "wecom" or "wecommeeting" or "wwmapp" or "wwmapp会议" or "wxwork" or "wxwork会议"
            or "wxworkmeeting" => "企业微信会议",
        "微信会议" or "wechatmeeting" => "微信会议",
        "zoom会议" or "zoommeeting" => "Zoom 会议",
        "teams会议" or "teamsmeeting" or "microsoftteamsmeeting" => "Teams 会议",
        "会议" or "会议纪要" or "会议录音" or "未命名会议" or "meeting" => "",
        _ => null
    };

    private static string? ApplicationName(string title) => GenericLabel(title) is { Length: > 0 } label ? label : null;

    private static string? FileApplicationName(string filename)
    {
        var stem = Path.GetFileNameWithoutExtension(filename);
        return ApplicationName(stem) ?? FilenameParts().Split(stem).Select(ApplicationName).FirstOrDefault(label => label is not null);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>Tencent Meeting and WeCom name an unscheduled meeting "&lt;host&gt;的快速会议".</summary>
    [GeneratedRegex(@"^\S{1,24}的快速会议$")]
    private static partial Regex QuickMeeting();

    [GeneratedRegex(@"[\s\p{Pd}_·]+")]
    private static partial Regex TitleSeparators();

    [GeneratedRegex(@"\.(?:mp3|wav|m4a|flac|aac|ogg|opus|wma|mp4|mkv|webm|amr|caf)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AudioFilename();

    [GeneratedRegex(@"[_·–—\-【】\[\]（）()]+")]
    private static partial Regex FilenameParts();

    [GeneratedRegex(@"^(?:智能纪要|会议主题|会议标题|纪要标题)\s*[:：]\s*(?<title>.+?)(?:\s+\d{4}[-年]\d{1,2}[-月].*)?$")]
    private static partial Regex PlainTextHeading();

    [GeneratedRegex(@"^(?:智能纪要|无|暂无|无主题|未命名|未知|相关讨论|分段讨论记录|讨论情况|讨论要点|讨论议题\s*\d+|待确认事项|待确认|待核对|会议(纪要|记录|录音|主题|讨论|总结|概览)|本次会议|会话|手动录音|录音|audio|recording|untitled|meeting)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GenericHeading();
}
