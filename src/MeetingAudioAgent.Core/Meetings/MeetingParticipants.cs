namespace MeetingAudioAgent.Core.Meetings;

public enum MeetingParticipantKind { Named, Anonymous, Pending, Unassigned }

public sealed record MeetingParticipant(string Name, Guid? PersonId, MeetingParticipantKind Kind,
    IReadOnlyList<Guid> LineIds, long SpeechMs, long ConfirmedSpeechMs);

/// <summary>Shared estimate of speaking time and participants for the meeting reader and Today.</summary>
public sealed record MeetingParticipants(IReadOnlyList<MeetingParticipant> Speakers, long TotalSpeechMs)
{
    public int? Share(long speechMs) =>
        TotalSpeechMs > 0 ? (int)Math.Round(100d * speechMs / TotalSpeechMs, MidpointRounding.AwayFromZero) : null;

    public static MeetingParticipants From(MeetingTranscript source)
    {
        var lines = source.Lines.Where(line => !string.IsNullOrWhiteSpace(line.Text) && line.RecognitionWarning is null)
            .Select((line, index) => new Entry(line, index, MinutesReaderSpeakers.ConfirmedName(line),
                PersonOf(line), MeetingGroup(line))).ToArray();
        var named = lines.Where(entry => entry.Name is not null).GroupBy(entry => entry.PersonKey).ToArray();

        // A name can cover only part of a group. Keep the remaining lines accessible
        // without showing another attendee or adding uncertain time to the person's share.
        var namedGroups = named.SelectMany(group => group.Select(entry => entry.Group))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var speakers = named.Select(group => Make(group.First().Name!, group.First().Person, MeetingParticipantKind.Named, group))
            .ToList();
        var pending = new List<Entry>();
        var unassigned = new List<Entry>();
        var anonymous = lines.Where(entry => entry.Name is null)
            .GroupBy(entry => entry.Group ?? ChunkGroup(entry.Line));
        var reader = new Lazy<MinutesReaderSpeakers>(() => new(source));
        foreach (var group in anonymous)
        {
            if (group.Key is null)
            {
                unassigned.AddRange(group);
                continue;
            }
            if (group.Key.StartsWith("chunk:", StringComparison.Ordinal) || namedGroups.Contains(group.Key)
                || !group.Select(entry => entry.Line.ChunkIndex).Distinct().Skip(1).Any())
            {
                pending.AddRange(group);
                continue;
            }
            speakers.Add(Make(reader.Value.DisplayParticipant(group.First().Line), null, MeetingParticipantKind.Anonymous, group));
        }
        if (pending.Count != 0)
            speakers.Add(Make("待确认的发言", null, MeetingParticipantKind.Pending, pending.OrderBy(entry => entry.Index)));
        if (unassigned.Count != 0)
            speakers.Add(Make("无法归属的发言", null, MeetingParticipantKind.Unassigned, unassigned));

        return new(speakers, speakers.Sum(speaker => speaker.SpeechMs));
    }

    private static MeetingParticipant Make(string name, Guid? person, MeetingParticipantKind kind, IEnumerable<Entry> entries)
    {
        var lines = entries.Select(entry => entry.Line).ToArray();
        return new(name, person, kind, lines.Select(line => line.UtteranceId).Distinct().ToArray(),
            lines.Sum(Duration), kind == MeetingParticipantKind.Named
                ? lines.Where(MinutesSpeakerLabels.IsConfirmed).Sum(Duration) : 0);
    }

    private static long Duration(MeetingLine line) =>
        line.ReliableTiming && line.StartMs is >= 0 && line.EndMs > line.StartMs ? (line.EndMs - line.StartMs)!.Value : 0;

    private static Guid? PersonOf(MeetingLine line) =>
        line.SpeakerIdentity is { } identity && identity.StartsWith("person:", StringComparison.Ordinal)
            && Guid.TryParse(identity.AsSpan(7), out var id) ? id : null;

    // A number is allocated per meeting. Older snapshots may only have the
    // meeting key. Raw chunk-local labels do not establish a meeting group.
    private static string? MeetingGroup(MeetingLine line) => line.MeetingSpeakerNumber is > 0 and { } number
        ? "number:" + number
        : line.SpeakerIdentity is { } identity && identity.StartsWith("meeting-speaker:", StringComparison.Ordinal)
            ? identity : null;

    private static string? ChunkGroup(MeetingLine line) =>
        line.SpeakerIdentity is { } identity && identity.StartsWith("chunk:", StringComparison.Ordinal) ? identity : null;

    private sealed record Entry(MeetingLine Line, int Index, string? Name, Guid? Person, string? Group)
    {
        public string PersonKey => Person is { } id ? "person:" + id.ToString("N") : "legacy-name:" + Name;
    }
}
