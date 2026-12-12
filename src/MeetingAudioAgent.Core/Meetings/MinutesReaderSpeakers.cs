using System.Globalization;
using System.Text.Json.Nodes;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core.Meetings;

/// <summary>Projects speaker names for the Web reader without changing the stored minutes or transcript.</summary>
public sealed class MinutesReaderSpeakers
{
    private readonly record struct SpeakerKey(string? Identity, int? Chunk, string? Label);
    private readonly record struct QuoteSpan(int First, int Last);

    private readonly MeetingTranscript current;
    private readonly Dictionary<SpeakerKey, int> numbers = [];
    private int nextNumber = 1;

    public MinutesReaderSpeakers(MeetingTranscript current)
    {
        this.current = current;
        var numbered = current.Lines.Where(line => ConfirmedName(line) is null).ToArray();
        var reserved = numbered.Select(line => line.MeetingSpeakerNumber).OfType<int>().ToHashSet();
        foreach (var line in numbered)
        {
            var key = IdentityKey(line);
            if (numbers.ContainsKey(key)) continue;
            if (line.MeetingSpeakerNumber is > 0 and { } number)
            {
                numbers.Add(key, number);
                continue;
            }
            while (reserved.Contains(nextNumber)) nextNumber++;
            numbers.Add(key, nextNumber++);
        }
        while (reserved.Contains(nextNumber)) nextNumber++;
    }

    public string Display(MeetingLine line)
    {
        if (ConfirmedName(line) is { } confirmed) return confirmed;
        var observed = line.MeetingPageSpeakerName ?? line.DingTalkSpeakerName;
        return observed is not null
            ? $"{observed} · {line.MeetingPageSpeakerSource ?? DingTalkSpeakerAlignment.SourceName}"
            : DisplayParticipant(line);
    }

    // A per-line platform observation must not rename an entire acoustic speaker group.
    internal string DisplayParticipant(MeetingLine line) => ConfirmedName(line) ?? NumberedName(IdentityKey(line));

    public string[] ExcerptNames(MinutesVersion version, JsonObject data, MeetingTranscript? frozenSource)
    {
        if (data["quotes"] is not JsonArray { Count: > 0 } quotes) return [];
        var unknown = NumberedName(default);
        if (MinutesSourceEvidence.OriginalSource(current, version, frozenSource) is not { } original)
            return quotes.Select(_ => unknown).ToArray();

        var currentById = current.Lines.Select((line, index) => (Line: line, Index: index))
            .ToDictionary(item => item.Line.Id, StringComparer.Ordinal);
        var lines = original.Lines;
        var speakerLabels = new MinutesSpeakerLabels(lines);
        var auxiliary = version.Artifact.Auxiliary;
        var points = (auxiliary.DecisionEvidence ?? []).Concat(auxiliary.Highlights).ToLookup(point => point.Text, StringComparer.Ordinal);

        return quotes.Select(item => item is JsonObject quote ? NameFor(quote) : unknown).ToArray();

        string NameFor(JsonObject quote)
        {
            var text = ApprovedMinutesTemplate.S(quote, "text").Trim();
            if (!MinutesProofQuote.HasWords(text)) return unknown;
            var label = ApprovedMinutesTemplate.S(quote, "speaker").Trim();
            var refs = points[ApprovedMinutesTemplate.S(quote, "why")].SelectMany(point => point.LineIds).ToHashSet(StringComparer.Ordinal);

            // A saved speaker label and any saved references must both agree with the original quote span.
            var spans = ExactSpans(lines, text, label.Length > 0).Where(MatchesMetadata).ToArray();
            if (spans.Length == 0)
            {
                spans = Enumerable.Range(0, lines.Count).Select(index => new QuoteSpan(index, index))
                    .Where(span => MatchesMetadata(span) && MinutesProofQuote.FromOriginalLine(lines[span.First].Text, text) is not null)
                    .ToArray();
            }
            var matches = spans.Select(CurrentSpeaker).Distinct().Take(2).ToArray();
            return matches.Length == 1 && matches[0] is { } match ? match.Name : unknown;

            bool MatchesMetadata(QuoteSpan span)
            {
                var matchesReference = refs.Count == 0;
                for (var index = span.First; index <= span.Last; index++)
                {
                    var line = lines[index];
                    if (label.Length > 0 && !MatchesLabel(line, label)) return false;
                    matchesReference |= refs.Contains(line.Id);
                }
                return matchesReference;
            }
        }

        bool MatchesLabel(MeetingLine line, string label) => label == line.Speaker?.Trim() || speakerLabels.Matches(line, label)
            || currentById.TryGetValue(line.Id, out var latest) && label == latest.Line.Speaker?.Trim();

        (SpeakerKey Key, string Name)? CurrentSpeaker(QuoteSpan span)
        {
            if (!currentById.TryGetValue(lines[span.First].Id, out var first)) return null;
            var key = IdentityKey(first.Line);
            var name = Display(first.Line);
            for (var index = span.First; index <= span.Last; index++)
            {
                var line = lines[index];
                if (!currentById.TryGetValue(line.Id, out var latest) || latest.Index != first.Index + (index - span.First)
                    || !MinutesSourceEvidence.IsCurrentQuote(line, latest.Line) || IdentityKey(latest.Line) != key
                    || Display(latest.Line) != name)
                    return null;
            }
            return (key, name);
        }
    }

    private static IEnumerable<QuoteSpan> ExactSpans(IReadOnlyList<MeetingLine> lines, string text, bool allowSpanning)
    {
        for (var first = 0; first < lines.Count; first++)
        {
            var line = lines[first];
            if (line.Text.Contains(text, StringComparison.Ordinal)) yield return new(first, first);
            if (!allowSpanning || string.IsNullOrWhiteSpace(line.SpeakerIdentity)) continue;

            // Only the suffix of the first line and prefix of its same-speaker continuations can form a spanning quote.
            var sideLimit = text.Length - 1;
            var firstLength = Math.Min(sideLimit, line.Text.Length);
            if (firstLength == 0) continue;
            var joined = line.Text[^firstLength..];
            for (var last = first + 1; last < lines.Count && lines[last].SpeakerIdentity == line.SpeakerIdentity; last++)
            {
                var priorLength = joined.Length;
                var remaining = sideLimit - (priorLength - firstLength);
                if (remaining == 0) break;
                var continuation = lines[last].Text;
                joined += continuation[..Math.Min(remaining, continuation.Length)];
                var offset = joined.IndexOf(text, Math.Max(0, priorLength - text.Length + 1), StringComparison.Ordinal);
                if (offset >= 0 && offset < firstLength) yield return new(first, last);
            }
        }
    }

    internal static string? ConfirmedName(MeetingLine line)
    {
        var label = line.Speaker?.Trim();
        var matched = (line.Identity == "GroupInherited" || line is { Identity: "Suggested", MeetingSpeakerNumber: > 0 })
            && line.SpeakerIdentity?.StartsWith("person:", StringComparison.Ordinal) == true;
        return (MinutesSpeakerLabels.IsConfirmed(line) || matched) && line.SpeakerIdentity?.StartsWith("chunk:", StringComparison.Ordinal) != true
            && label is { Length: > 0 } && !long.TryParse(label, out _) && !MinutesIdentityText.IsUnknownRole(label) ? label : null;
    }

    private static SpeakerKey IdentityKey(MeetingLine line)
    {
        if (!string.IsNullOrWhiteSpace(line.SpeakerIdentity)) return new(line.SpeakerIdentity, null, null);
        var label = line.Speaker?.Trim();
        return label is null or "" or "未知" or "未知说话人" or "发言人未确认" or "发言人待确认"
            ? default : new(null, line.ChunkIndex, label);
    }

    private string NumberedName(SpeakerKey key) => "说话人 " + numbers.GetValueOrDefault(key, nextNumber).ToString(CultureInfo.InvariantCulture);
}
