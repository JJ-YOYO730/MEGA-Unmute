using System.Collections.Concurrent;
using System.Text.Json;
using MeetingAudioAgent.Core.Contracts;

namespace MeetingAudioAgent.Core.Meetings;

public sealed partial class MeetingMinutesCoordinator
{
    internal Func<Guid?>? ReadSelfPersonId { get; set; }

    private readonly ConcurrentDictionary<Guid, NamePresentation> namePresentations = new();
    private sealed record NamePresentation(string SourceVersion, string RosterVersion, MinutesVersion Version);

    private async Task<IReadOnlyList<MeetingPersonName>> ReadNameRosterAsync(CancellationToken ct)
    {
        var people = await engine.GetMeetingPeopleAsync(ct).ConfigureAwait(false);
        return people.Count == 0 ? [] : MeetingPersonNames.Roster(people, ReadSelfPersonId?.Invoke());
    }

    private VersionPresentation PresentPersonNames(StoredMeeting meeting, VersionPresentation presentation,
        string rosterVersion, Lazy<MeetingPersonNames> names)
    {
        var version = presentation.Version;
        if (namePresentations.TryGetValue(version.Id, out var cached) && cached.SourceVersion == meeting.Source.InputVersion
            && cached.RosterVersion == rosterVersion) return presentation with { Version = cached.Version };
        try
        {
            var frozen = version.InputVersion == meeting.Source.InputVersion ? null : FindFrozenSource(version);
            version = MinutesNamePresentation.Apply(version, meeting.Source, frozen, names.Value);
        }
        catch (Exception error) when (error is JsonException or FormatException) { }
        namePresentations[version.Id] = new(meeting.Source.InputVersion, rosterVersion, version);
        return presentation with { Version = version };
    }
}
