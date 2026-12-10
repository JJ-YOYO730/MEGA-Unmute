using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
namespace MeetingAudioAgent.Core.Export;

public static class ExportService
{
    private static readonly JsonSerializerOptions ExportJson = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    public static ExportResult Export(TranscriptDocument document, ExportFormat format, string path)
        => Export(document, format, path, AtomicFile.WriteAllText);

    internal static ExportResult Export(TranscriptDocument document, ExportFormat format, string path, Action<string, string> writeText)
    {
        var warnings = new List<string>(); var output = new StringBuilder(); var written = 0;
        if (format == ExportFormat.Json)
        {
            // Diarization can split one source sentence across people. Those shared diagnostic fields
            // can still contain an excluded voice's exact words even on a visible turn.
            if (document.Speakers.Any(speaker => speaker.IsExcluded) || document.AllUtterances.Count > document.Utterances.Count)
                document = document with { Utterances = document.Utterances.Select(line => line with { OriginalSentenceText = null, OriginalWordsJson = null }).ToArray() };
            writeText(path, JsonSerializer.Serialize(document, ExportJson));
            return new(path, document.Utterances.Count, warnings);
        }
        if (format == ExportFormat.Markdown) output.AppendLine("# " + document.Recording.Name).AppendLine().AppendLine($"状态：{document.Recording.State}").AppendLine();
        if (format != ExportFormat.Srt && MeetingTime.AtOffset(document.MeetingStartUtc, 0, document.MeetingTimeZoneId) is { } startTime)
            output.AppendLine("会议开始 " + startTime.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)).AppendLine();
        foreach (var u in document.Utterances.OrderBy(u => u.StartMs ?? long.MaxValue).ThenBy(u => u.Index))
        {
            var speaker = u.PersonId is { } id && document.PersonNames.TryGetValue(id, out var name) ? name : "未知说话人";
            var identity = u.IdentitySource switch
            {
                IdentitySource.GroupInherited => "重叠·同组继承",
                _ when u.VoiceRecheckPending => "待补算",
                _ when u.IsOverlapping && u.PrincipalSpeakerRanges is { Count: > 0 } && u.PersonId.HasValue => "重叠发言·主讲",
                IdentitySource.Manual => "已确认",
                IdentitySource.Suggested => "推测",
                _ => "未知"
            };
            if (format == ExportFormat.Srt) { if (u.StartMs is not { } s || u.EndMs is not { } e || s < 0 || e <= s) { warnings.Add($"语句 {u.Id} 缺少有效时间，已跳过字幕"); continue; } output.AppendLine((++written).ToString()).AppendLine($"{SrtTime(s)} --> {SrtTime(e)}").AppendLine($"{speaker}（{identity}）：{u.DisplayText}").AppendLine(); }
            else
            {
                written++;
                var clock = u.TimingWarning is null && u.EndMs > u.StartMs
                    ? MeetingTime.AtOffset(document.MeetingStartUtc, u.StartMs, document.MeetingTimeZoneId) : null;
                var time = clock is { } actual ? "[" + actual.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture) + "] "
                    : u.StartMs is { } start && start >= 0 ? $"[{(document.MeetingStartUtc.HasValue ? "+" : "")}{Time(start)}] " : "";
                output.AppendLine(format == ExportFormat.Markdown ? $"{time}**{speaker}（{identity}）**：{u.DisplayText}  " : $"{time}{speaker}（{identity}）：{u.DisplayText}");
            }
        }
        writeText(path, output.ToString()); return new(path, written, warnings);
    }
    private static string Time(long ms) => $"{ms / 3600000:D2}:{ms / 60000 % 60:D2}:{ms / 1000 % 60:D2}";
    private static string SrtTime(long ms) => $"{Time(ms)},{ms % 1000:D3}";
}
