namespace MeetingAudioAgent.Core.Assistant;

public sealed partial class FollowUpService
{
    internal FollowUpSettings ReadProfileIdentity() => ReadSettings();

    internal IReadOnlyList<FollowUpTask> ReadCompanionTasks(FollowUpRepository.Session db, Guid profileId)
    {
        var visible = Volatile.Read(ref lastVisible);
        var projects = db.Projects();
        var removed = DeletedMeetingIds();
        return db.Tasks(profileId)
            .Where(task => task.State is not (FollowUpTaskState.Suggested or FollowUpTaskState.Dismissed)
                || !task.Evidence.Any(item => removed.Contains(item.MeetingId)))
            .Select(task => WithProject(task, projects) with { Evidence = WithVisibility(task.Evidence, visible, removed) }).ToArray();
    }

    internal IReadOnlyList<ProfileCalendarEvent> ReadProfileCalendar(Guid personId) => repository.Read(db => db.Schedules()
        .Where(entry => entry.OwnerPersonId == personId)
        .Select(entry => new ProfileCalendarEvent("schedule:" + entry.Id.ToString("N"), entry.Title, entry.StartsUtc,
            null, "会前回顾 · 本机日程")).ToArray(), () => []);
}
