using System.Text.Json.Nodes;

namespace MeetingAudioAgent.Core.Meetings;

public sealed record MinutesSourceQuote(MeetingLine Line, MeetingLine? Before, MeetingLine? After);

/// <summary>Resolves reader selections through references saved with the displayed minutes version.</summary>
public static class MinutesSourceEvidence
{
    public static MinutesSourceQuote? Resolve(MeetingDetail detail, MinutesVersion version, JsonObject data,
        string kind, int index, string text, MeetingTranscript? frozenSource = null)
    {
        if (index < 0 || string.IsNullOrWhiteSpace(text) || version.MeetingId != detail.Meeting.Id) return null;
        var (row, field) = kind switch
        {
            "decision" => (Row(data, "decisions", index), "outcome"),
            "commitment" => (Commitments(data).ElementAtOrDefault(index), "text"),
            "action" => (Row(data, "actions", index), "task"),
            "owner" => (Row(data, "actions", index), "owner"),
            _ => (null, "")
        };
        if (row is null || Text(row, field) != text || OriginalSource(detail.Source, version, frozenSource) is not { } original)
            return null;
        return new LineLookup(detail.Source, original).Resolve(version, kind, row, text);
    }

    /// <summary>Lists displayed rows with usable evidence, reusing the transcript lookup across all rows.</summary>
    public static IReadOnlyDictionary<string, int[]> AvailableIndexes(MeetingDetail detail, MinutesVersion version,
        JsonObject data, MeetingTranscript? frozenSource = null)
    {
        if (version.MeetingId != detail.Meeting.Id || OriginalSource(detail.Source, version, frozenSource) is not { } original)
            return new Dictionary<string, int[]>();
        var lines = new LineLookup(detail.Source, original);
        var actions = IndexedRows(data, "actions");
        return new Dictionary<string, int[]>(StringComparer.Ordinal)
        {
            ["decision"] = Available(IndexedRows(data, "decisions"), "decision", "outcome"),
            ["commitment"] = Available(Commitments(data), "commitment", "text"),
            ["action"] = Available(actions, "action", "task"),
            ["owner"] = Available(actions, "owner", "owner")
        };

        int[] Available(IEnumerable<JsonObject?> rows, string kind, string field) => rows
            .Select((row, index) => (Row: row, Index: index))
            .Where(item => item.Row is { } row && !string.IsNullOrWhiteSpace(Text(row, field))
                && lines.Resolve(version, kind, row, Text(row, field)) is not null)
            .Select(item => item.Index).ToArray();
    }

    internal static MeetingTranscript? OriginalSource(MeetingTranscript current, MinutesVersion version, MeetingTranscript? frozenSource)
    {
        if (current.MeetingId != version.MeetingId || version.SourceSpeakerExclusionVersion != current.SpeakerExclusionVersion)
            return null;
        var original = version.InputVersion == current.InputVersion ? current : frozenSource;
        return original is not null && original.MeetingId == current.MeetingId && original.InputVersion == version.InputVersion
            && original.SpeakerExclusionVersion == version.SourceSpeakerExclusionVersion ? original : null;
    }

    private sealed class LineLookup(MeetingTranscript current, MeetingTranscript original)
    {
        private readonly Dictionary<string, (MeetingLine Line, int Position)> positions = current.Lines
            .Select((line, position) => (Line: line, Position: position))
            .ToDictionary(item => item.Line.Id, StringComparer.Ordinal);
        private readonly Dictionary<string, MeetingLine>? originalLines = ReferenceEquals(original, current) ? null :
            original.Lines.ToDictionary(line => line.Id, StringComparer.Ordinal);
        private MinutesSpeakerLabels? speakers;

        internal MinutesSourceQuote? Resolve(MinutesVersion version, string kind, JsonObject row, string text)
        {
            var auxiliary = version.Artifact.Auxiliary;
            var action = kind is "action" or "owner" ? MatchAction(version, row) : null;
            var refs = kind switch
            {
                "decision" => MatchPoint(auxiliary.DecisionEvidence, text)?.LineIds,
                // An edited label can turn any highlight into an apparent commitment.
                "commitment" when !version.IsManualEdit => MatchPoint(auxiliary.Highlights, text)?.LineIds,
                _ => action?.LineIds
            };
            if (refs is not { Count: > 0 }) return null;

            foreach (var id in refs)
            {
                if (!positions.TryGetValue(id, out var match)) continue;
                var (line, position) = match;
                var originalLine = originalLines is null ? line : originalLines.GetValueOrDefault(id);
                if (originalLine is null || !IsCurrentQuote(originalLine, line) || !MinutesProofQuote.HasWords(line.Text)) continue;
                if (kind == "owner" && !MinutesFactEvidence.SupportsOwnerEvidence(action!, originalLine, line, original,
                        speakers ??= new MinutesSpeakerLabels(original.Lines)))
                    continue;

                return new MinutesSourceQuote(line, position > 0 ? current.Lines[position - 1] : null,
                    position + 1 < current.Lines.Count ? current.Lines[position + 1] : null);
            }
            return null;
        }
    }

    internal static bool IsCurrentQuote(MeetingLine original, MeetingLine current) =>
        original.UtteranceId == current.UtteranceId && original.Text == current.Text
        && current.RecognitionWarning is null && original.RecognitionWarning is null;

    public static MeetingActionEvidence? MatchAction(MinutesVersion version, JsonObject displayedAction)
    {
        var task = Text(displayedAction, "task");
        var owner = Text(displayedAction, "owner");
        var due = Text(displayedAction, "due");
        if (string.IsNullOrWhiteSpace(task)) return null;
        var matches = (version.Artifact.Auxiliary.ActionEvidence ?? []).Where(action =>
            MinutesPresentation.PresentAction(action.Action, action.Assignment, action.Condition) == task
            && (action.Owner ?? "") == owner && (action.DueRaw ?? "") == due).Take(2).ToArray();
        return matches is [var match] ? match : null;
    }

    private static EvidencePoint? MatchPoint(IReadOnlyList<EvidencePoint>? points, string text) =>
        (points ?? []).Where(point => point.Text == text).Take(2).ToArray() is [var point] ? point : null;

    private static JsonObject? Row(JsonObject data, string key, int index) =>
        data[key] is JsonArray rows && index < rows.Count ? rows[index] as JsonObject : null;

    private static IEnumerable<JsonObject?> IndexedRows(JsonObject data, string key) =>
        data[key] is JsonArray rows ? rows.Select(row => row as JsonObject) : [];

    private static IEnumerable<JsonObject> Commitments(JsonObject data) =>
        Rows(data, "topics").SelectMany(topic => Rows(topic, "groups"))
            .SelectMany(group => Rows(group, "items")).Where(item => Text(item, "label") == "承诺");

    private static IEnumerable<JsonObject> Rows(JsonObject node, string key) =>
        node[key] is JsonArray rows ? rows.OfType<JsonObject>() : [];

    private static string Text(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
}
