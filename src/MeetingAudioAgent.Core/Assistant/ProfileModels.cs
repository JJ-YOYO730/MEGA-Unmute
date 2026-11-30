namespace MeetingAudioAgent.Core.Assistant;

[Flags]
public enum ProfileSources { None = 0, Minutes = 1, Transcript = 2, Calendar = 4, Manual = 8 }

public enum ProfileSection { Work, Project, Habit, Collaboration, Schedule }
public enum ProfileEvidenceType { Minutes, Transcript, Calendar, Manual }
public enum ProfileEntryStatus { Statement, RecordedAction, Planned, UserProvided }

public sealed record ProfileEvidence(ProfileEvidenceType Type, string Source, string Text, DateTimeOffset? TimeUtc,
    Guid? MeetingId = null, Guid? UtteranceId = null, long? StartMs = null, long? EndMs = null, DateOnly? AllDay = null)
{
    internal string Anchor { get; init; } = "";
}

public sealed record ProfileEntry(string Id, ProfileSection Section, ProfileEntryStatus Status, string Text,
    IReadOnlyList<ProfileEvidence> Evidence, bool UserEdited = false);

public sealed record ProfileOverview(Guid? PersonId, string? Name, string TimeZoneId, ProfileSources Sources,
    IReadOnlyList<ProfileEntry> Entries)
{
    internal long Revision { get; init; }
}

internal sealed record ProfileIdentity(Guid PersonId, string Name, string TimeZoneId, IReadOnlyDictionary<Guid, string> People);
internal sealed record ProfileMinutes(Guid MeetingId, string Title, DateTimeOffset? StartsUtc, IReadOnlyList<Meetings.MeetingActionEvidence> Actions);
internal sealed record ProfileTranscript(Guid MeetingId, string Title, DateTimeOffset? StartsUtc, IReadOnlyList<Domain.Utterance> Lines);
internal sealed record ProfileCalendarEvent(string Id, string Title, DateTimeOffset? StartsUtc, DateOnly? AllDay, string Source);
internal sealed record ProfileCorrection(string Id, ProfileSection Section, string? Text, DateTimeOffset UpdatedUtc, string[] Anchors);
internal sealed record ProfileState(ProfileSources Sources, ProfileCorrection[] Corrections, ProfileCalendarEvent[] Calendar, long Revision = 0)
{
    internal static readonly ProfileState Empty = new(ProfileSources.None, [], []);
}
