using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Intake;

public sealed record RecordingContinuation(Guid FirstId, string FirstName, DateTimeOffset FirstStartUtc,
    Guid SecondId, string SecondName, DateTimeOffset SecondStartUtc, long GapMs, bool SharedMeetingTitle, bool NumberedParts, bool RestartTiming = false);

internal static partial class RecordingContinuations
{
    internal sealed record Part(Recording Recording, string Directory, DateTimeOffset StartUtc, string TitleKey, int? Number, bool GenericTitle, string? RecorderFamily);

    private static readonly HashSet<string> GenericTitles = new(StringComparer.Ordinal)
    {
        "", "MEETING", "RECORD", "RECORDING", "AUDIO", "会议", "录音", "录音文件", "会议录音", "线上会议",
        "飞书会议", "MEETING飞书会议", "腾讯会议", "MEETING腾讯会议", "ZOOM", "ZOOM会议", "TEAMS", "TEAMSMEETING"
    };

    private static readonly HashSet<string> GenericCaptureTitles = new(StringComparer.Ordinal)
    {
        "手动录音", "自动录音", "本机录音", "企业微信", "企业微信会议", "钉钉", "钉钉会议", "WWMAPP会议", "WEMEETAPP会议",
        "ZOOMMEETING", "TEAMS会议", "MSTEAMS会议", "MSTEAMSMODULEHOST会议", "MICROSOFTTEAMS", "FEISHU会议", "DINGTALK会议", "WEBEX会议"
    };

    internal static Part? Identify(Recording recording, string sourcePath, string zone)
    {
        DateTimeOffset start;
        string title;
        var capture = recording.Capture;
        if (capture is not null)
        {
            start = capture.StartedAt.ToUniversalTime();
            title = capture.Title;
        }
        else
        {
            var stem = Path.GetFileNameWithoutExtension(recording.Name);
            if (MeetingTime.FilenameStartUtc(stem, zone) is not { } namedStart || !MeetingTime.HasSecondPrecision(stem)) return null;
            start = namedStart;
            title = MeetingTime.WithoutFilenameTimestamp(stem);
        }
        title = title.Normalize(NormalizationForm.FormKC).Trim(' ', '-', '_', '·', '.');
        var suffix = PartSuffix().Match(title);
        int? part = suffix.Success && int.TryParse(suffix.Groups["part"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number is >= 1 and <= 99 ? number : null;
        if (part.HasValue) title = title[..suffix.Index];
        var key = new string(title.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        var recorder = key.StartsWith("MEETING", StringComparison.Ordinal) ? "MEETING"
            : key.StartsWith("飞书会议", StringComparison.Ordinal) ? "飞书会议"
            : key.StartsWith("腾讯会议", StringComparison.Ordinal) ? "腾讯会议" : null;
        var directory = capture?.ArchiveRoot ?? Path.GetDirectoryName(sourcePath);
        var generic = GenericTitles.Contains(key) || key.Length < 4 || capture is not null && GenericCaptureTitles.Contains(key);
        return directory is null ? null : new(recording, directory, start, key, part, generic, recorder);
    }

    internal static bool PlausibleTitles(Part first, Part second)
    {
        var left = first.Recording.Capture;
        var right = second.Recording.Capture;
        if ((left is not null || right is not null)
            && (left is null || right is null || !StringComparer.OrdinalIgnoreCase.Equals(left.ArchiveRoot, right.ArchiveRoot)
                || first.GenericTitle || second.GenericTitle || first.TitleKey != second.TitleKey)) return false;
        return (first.TitleKey == second.TitleKey || SameRecorderRestart(first, second))
            && (second.StartUtc - first.StartUtc).TotalSeconds is >= 2 and <= 86_400
            && (!second.Number.HasValue || second.Number == (first.Number ?? 1) + 1)
            && (!first.Number.HasValue || second.Number.HasValue);
    }

    internal static bool SameRecorderRestart(Part first, Part second) => first.GenericTitle && first.RecorderFamily is not null
        && first.RecorderFamily == second.RecorderFamily && (second.StartUtc - first.StartUtc).TotalSeconds <= 450;

    internal static RecordingContinuation? CheckGap(Part first, Part second, long firstDurationMs, long? secondDurationMs)
    {
        if (firstDurationMs < 1000 || !PlausibleTitles(first, second)) return null;
        var gap = (long)(second.StartUtc - first.StartUtc).TotalMilliseconds - firstDurationMs;
        var sharedTitle = first.TitleKey == second.TitleKey && !first.GenericTitle && !second.GenericTitle;
        var numbered = second.Number == (first.Number ?? 1) + 1;
        var restart = !sharedTitle && !numbered && SameRecorderRestart(first, second);
        var candidate = new RecordingContinuation(first.Recording.Id, first.Recording.Name, first.StartUtc,
            second.Recording.Id, second.Recording.Name, second.StartUtc, gap, sharedTitle, numbered,
            restart && (first.TitleKey != second.TitleKey || gap > 15_000));
        return MatchesDurations(candidate, firstDurationMs, secondDurationMs) ? candidate : null;
    }

    internal static bool MatchesDurations(RecordingContinuation candidate, long firstDurationMs, long? secondDurationMs)
    {
        var gap = (long)(candidate.SecondStartUtc - candidate.FirstStartUtc).TotalMilliseconds - firstDurationMs;
        if (gap < -1500 || firstDurationMs < 1000) return false;
        if (candidate.SharedMeetingTitle || candidate.NumberedParts) return gap <= 120_000;
        if (candidate.RestartTiming)
            return gap <= 90_000 && firstDurationMs <= 360_000
                && secondDurationMs >= Math.Max(7 * 60_000, firstDurationMs * 2);
        return gap <= 15_000;
    }

    [GeneratedRegex(@"(?:(?:^|[\s._·\-（(])part\s*|(?:第|片段|续录)\s*)(?<part>[0-9]{1,2})\s*[段片）)]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PartSuffix();
}
