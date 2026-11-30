namespace MeetingAudioAgent.Core.Assistant;

internal sealed partial class FollowUpRepository
{
    internal sealed partial class Session
    {
        internal (DateTimeOffset At, DateTimeOffset Due)[] ReminderHistory(string id)
        {
            using var command = Command("""
                SELECT claimed_at,max(trigger_at) FROM followup_claims WHERE task_id=$id
                GROUP BY claimed_at ORDER BY claimed_at
                """, ("$id", id));
            using var reader = command.ExecuteReader();
            var events = new List<(DateTimeOffset, DateTimeOffset)>();
            while (reader.Read())
                events.Add((new(reader.GetInt64(0), TimeSpan.Zero), new(reader.GetInt64(1), TimeSpan.Zero)));
            return events.ToArray();
        }
    }
}
