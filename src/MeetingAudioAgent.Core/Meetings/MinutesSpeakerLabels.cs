namespace MeetingAudioAgent.Core.Meetings;

internal sealed class MinutesSpeakerLabels
{
    private readonly Dictionary<string, Speaker> byIdentity = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Speaker> byCode = new(StringComparer.OrdinalIgnoreCase);

    internal MinutesSpeakerLabels(IReadOnlyList<MeetingLine> lines, bool confirmedOnly = false)
    {
        // A confirmed person is shown by name only; the code is kept only when two speakers share a name.
        var names = lines.Where(line => !string.IsNullOrWhiteSpace(line.SpeakerIdentity))
            .GroupBy(line => line.SpeakerIdentity!).Select(group => SourceName(group.First()))
            .GroupBy(name => name).ToDictionary(group => group.Key, group => group.Count());
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line.SpeakerIdentity) || byIdentity.ContainsKey(line.SpeakerIdentity)) continue;
            var code = $"S{byIdentity.Count + 1:00}";
            var name = SourceName(line);
            var display = line.SpeakerIdentity.StartsWith("chunk:", StringComparison.Ordinal)
                || line.SpeakerIdentity.StartsWith("meeting-speaker:", StringComparison.Ordinal) || (confirmedOnly && !IsConfirmed(line))
                ? $"发言人 {code}" : names.GetValueOrDefault(name) > 1 ? $"{name}（{code}）" : name;
            var speaker = new Speaker(code, display);
            byIdentity.Add(line.SpeakerIdentity, speaker);
            byCode.Add(speaker.Code, speaker);
        }
    }

    internal string? Code(MeetingLine line) => Find(line)?.Code;
    internal string Display(MeetingLine line) => Find(line)?.Display ?? SourceName(line);
    internal string Display(string value) => byCode.TryGetValue(value.Trim(), out var speaker) ? speaker.Display : value;

    internal bool Matches(MeetingLine line, string label) => label == SourceName(line)
        || Find(line) is { } speaker && (label == speaker.Code || label == speaker.Display || label == $"发言人 {speaker.Code}");

    internal static bool IsConfirmed(MeetingLine line) => line.Identity is "Manual" or "已确认";

    private Speaker? Find(MeetingLine line) => line.SpeakerIdentity is { } identity ? byIdentity.GetValueOrDefault(identity) : null;
    private static string SourceName(MeetingLine line) => long.TryParse(line.Speaker, out _) ? "说话人 " + line.Speaker : line.Speaker;
    private sealed record Speaker(string Code, string Display);
}
