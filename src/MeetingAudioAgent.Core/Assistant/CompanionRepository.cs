using System.Text.Json;

namespace MeetingAudioAgent.Core.Assistant;

internal sealed partial class FollowUpRepository
{
    internal sealed partial class Session
    {
        internal void CreateCompanionTables() => Execute("""
            CREATE TABLE IF NOT EXISTS companion_settings(id INTEGER PRIMARY KEY CHECK(id=1), payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS companion_cards(id TEXT PRIMARY KEY, profile_id TEXT NOT NULL, kind INTEGER NOT NULL,
                state INTEGER NOT NULL, created_at INTEGER NOT NULL, presented_at INTEGER, payload TEXT NOT NULL, undo TEXT);
            CREATE INDEX IF NOT EXISTS companion_cards_pending ON companion_cards(profile_id,state,created_at);
            CREATE INDEX IF NOT EXISTS companion_cards_presentations ON companion_cards(kind,presented_at);
            CREATE TABLE IF NOT EXISTS companion_voice_admissions(admitted_at INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS companion_voice_admissions_time ON companion_voice_admissions(admitted_at);
            CREATE TABLE IF NOT EXISTS companion_history(id INTEGER PRIMARY KEY AUTOINCREMENT, profile_id TEXT NOT NULL,
                task_id TEXT NOT NULL REFERENCES followup_tasks(id), kind INTEGER NOT NULL, at INTEGER NOT NULL, before_due INTEGER, after_due INTEGER);
            CREATE INDEX IF NOT EXISTS companion_history_profile_time ON companion_history(profile_id,at);
            CREATE TABLE IF NOT EXISTS companion_memory_reset(id INTEGER PRIMARY KEY CHECK(id=1), payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS companion_memory_deletions(profile_id TEXT NOT NULL, id TEXT NOT NULL, payload TEXT NOT NULL,
                PRIMARY KEY(profile_id,id));
            """);

        internal bool CompanionTablesExist()
        {
            using var command = Command("SELECT 1 FROM sqlite_master WHERE type='table' AND name='companion_cards'");
            return command.ExecuteScalar() is not null;
        }

        internal CompanionSettings? ReadCompanionSettings() => One<CompanionSettings>("SELECT payload FROM companion_settings WHERE id=1");

        internal void SaveCompanionSettings(CompanionSettings settings) => Execute("""
            INSERT INTO companion_settings(id,payload) VALUES(1,$payload) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload
            """, ("$payload", JsonSerializer.Serialize(settings)));

        internal CompanionCard? CompanionCard(Guid? profileId, string id) => One<CompanionCard>(
            "SELECT payload FROM companion_cards WHERE profile_id=$profile AND id=$id",
            ("$profile", ProfileKey(profileId)), ("$id", id));

        internal IReadOnlyList<CompanionCard> PendingCompanionCards(Guid? profileId) => All<CompanionCard>("""
            SELECT payload FROM companion_cards WHERE profile_id=$profile AND state=$state ORDER BY created_at,rowid
            """, ("$profile", ProfileKey(profileId)), ("$state", (int)CompanionCardState.Pending));

        internal bool HasPendingCompanionCards(Guid? profileId)
        {
            using var command = Command("SELECT 1 FROM companion_cards WHERE profile_id=$profile AND state=$state LIMIT 1",
                ("$profile", ProfileKey(profileId)), ("$state", (int)CompanionCardState.Pending));
            return command.ExecuteScalar() is not null;
        }

        internal bool HasCompanionCard(Guid? profileId, string id)
        {
            using var command = Command("SELECT 1 FROM companion_cards WHERE profile_id=$profile AND id=$id",
                ("$profile", ProfileKey(profileId)), ("$id", id));
            return command.ExecuteScalar() is not null;
        }

        internal bool TryInsertCompanionCard(Guid? profileId, CompanionCard card) => Execute("""
            INSERT INTO companion_cards(id,profile_id,kind,state,created_at,presented_at,payload)
            VALUES($id,$profile,$kind,$state,$created,$presented,$payload) ON CONFLICT(id) DO NOTHING
            """, ("$id", card.Id), ("$profile", ProfileKey(profileId)), ("$kind", (int)card.Kind),
            ("$state", (int)card.State), ("$created", card.CreatedAtUtc.UtcTicks),
            ("$presented", Ticks(card.PresentedAtUtc)), ("$payload", JsonSerializer.Serialize(card))) == 1;

        internal void SaveCompanionCard(CompanionCard card) => Execute("""
            UPDATE companion_cards SET state=$state,presented_at=$presented,payload=$payload WHERE id=$id
            """, ("$id", card.Id), ("$state", (int)card.State), ("$presented", Ticks(card.PresentedAtUtc)),
            ("$payload", JsonSerializer.Serialize(card)));

        internal int CompanionPresentationCount(CompanionKind kind, DateTimeOffset first, DateTimeOffset last)
        {
            using var command = Command("""
                SELECT count(*) FROM companion_cards WHERE kind=$kind AND presented_at >= $first AND presented_at < $last
                """, ("$kind", (int)kind), ("$first", first.UtcTicks), ("$last", last.UtcTicks));
            return (int)(long)command.ExecuteScalar()!;
        }

        internal int VoiceQuestionCount(DateTimeOffset first, DateTimeOffset last)
        {
            using var command = Command("""
                SELECT count(*) FROM companion_voice_admissions WHERE admitted_at >= $first AND admitted_at < $last
                """, ("$first", first.UtcTicks), ("$last", last.UtcTicks));
            return (int)(long)command.ExecuteScalar()!;
        }

        internal void RecordVoiceQuestionAdmission(DateTimeOffset now)
        {
            Execute("DELETE FROM companion_voice_admissions WHERE admitted_at < $before", ("$before", now.AddDays(-3).UtcTicks));
            Execute("INSERT INTO companion_voice_admissions(admitted_at) VALUES($at)", ("$at", now.UtcTicks));
        }

        internal CompanionTaskChange[] CompanionUndo(string id) => One<CompanionTaskChange[]>(
            "SELECT undo FROM companion_cards WHERE id=$id", ("$id", id)) ?? [];

        internal void SaveCompanionUndo(string id, CompanionTaskChange[] changes) => Execute(
            "UPDATE companion_cards SET undo=$undo WHERE id=$id", ("$id", id),
            ("$undo", changes.Length == 0 ? DBNull.Value : JsonSerializer.Serialize(changes)));

        internal long[] RecordCompanionChanges(FollowUpTask before, FollowUpTask after)
        {
            var ids = new List<long>();
            if (before.State == FollowUpTaskState.Suggested && after.State == FollowUpTaskState.Open)
                ids.Add(RecordCompanionChange(before, after, CompanionChangeKind.Accepted));
            var dueChanged = before.State == FollowUpTaskState.Open && before.DueUtc != after.DueUtc;
            var completed = before.State != FollowUpTaskState.Completed && after.State == FollowUpTaskState.Completed;
            var reopened = before.State is FollowUpTaskState.Completed or FollowUpTaskState.Archived && after.State == FollowUpTaskState.Open;
            if ((!dueChanged && !completed && !reopened) || ReadCompanionSettings()?.HabitsEnabled == false) return ids.ToArray();
            if (dueChanged)
                ids.Add(RecordCompanionChange(before, after, CompanionChangeKind.Rescheduled));
            if (completed)
                ids.Add(RecordCompanionChange(before, after, CompanionChangeKind.Completed));
            if (reopened)
                ids.Add(RecordCompanionChange(before, after, CompanionChangeKind.Reopened));
            return ids.ToArray();
        }

        private long RecordCompanionChange(FollowUpTask before, FollowUpTask after, CompanionChangeKind kind)
        {
            using var command = Command("""
                INSERT INTO companion_history(profile_id,task_id,kind,at,before_due,after_due)
                VALUES($profile,$task,$kind,$at,$before,$after) RETURNING id
                """, ("$profile", ProfileKey(after.SelfPersonId)), ("$task", after.Id),
                ("$kind", (int)kind), ("$at", after.UpdatedAtUtc.UtcTicks),
                ("$before", Ticks(before.DueUtc)), ("$after", Ticks(after.DueUtc)));
            return (long)command.ExecuteScalar()!;
        }

        internal void RemoveCompanionChange(long id) => Execute("DELETE FROM companion_history WHERE id=$id", ("$id", id));

        internal IReadOnlyList<CompanionChange> CompanionHistory(Guid? profileId, DateTimeOffset since)
        {
            using var command = Command("""
                SELECT id,task_id,kind,at,before_due,after_due FROM companion_history
                WHERE profile_id=$profile AND at >= $since ORDER BY id DESC
                """, ("$profile", ProfileKey(profileId)), ("$since", since.UtcTicks));
            using var reader = command.ExecuteReader();
            var history = new List<CompanionChange>();
            while (reader.Read())
                history.Add(new(reader.GetInt64(0), reader.GetString(1), (CompanionChangeKind)reader.GetInt32(2),
                    new DateTimeOffset(reader.GetInt64(3), TimeSpan.Zero),
                    reader.IsDBNull(4) ? null : new DateTimeOffset(reader.GetInt64(4), TimeSpan.Zero),
                    reader.IsDBNull(5) ? null : new DateTimeOffset(reader.GetInt64(5), TimeSpan.Zero)));
            return history;
        }

        internal long LastCompanionChangeId()
        {
            using var command = Command("SELECT coalesce((SELECT seq FROM sqlite_sequence WHERE name='companion_history'),0)");
            return (long)command.ExecuteScalar()!;
        }

        internal CompanionMemoryReset? ReadCompanionMemoryReset() => One<CompanionMemoryReset>(
            "SELECT payload FROM companion_memory_reset WHERE id=1");

        internal IReadOnlyDictionary<string, CompanionMemoryDeletion> CompanionMemoryDeletions(Guid? profileId) =>
            All<CompanionMemoryDeletion>("SELECT payload FROM companion_memory_deletions WHERE profile_id=$profile",
                ("$profile", ProfileKey(profileId))).ToDictionary(item => item.Id, StringComparer.Ordinal);

        internal void DeleteCompanionMemory(Guid? profileId, CompanionMemoryDeletion deletion) => Execute("""
            INSERT INTO companion_memory_deletions(profile_id,id,payload) VALUES($profile,$id,$payload)
            ON CONFLICT(profile_id,id) DO UPDATE SET payload=excluded.payload
            """, ("$profile", ProfileKey(profileId)), ("$id", deletion.Id), ("$payload", JsonSerializer.Serialize(deletion)));

        internal void ClearCompanionMemories(CompanionMemoryReset reset)
        {
            Execute("""
                INSERT INTO companion_memory_reset(id,payload) VALUES(1,$payload) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload
                """, ("$payload", JsonSerializer.Serialize(reset)));
            Execute("DELETE FROM companion_memory_deletions");
            Execute("DELETE FROM companion_history WHERE kind<>$accepted", ("$accepted", (int)CompanionChangeKind.Accepted));
            StripCompanionHabits(null, null);
        }

        internal void StripCompanionHabits(Guid? profileId, string? habitId)
        {
            var cards = habitId is null
                ? All<CompanionCard>("SELECT payload FROM companion_cards WHERE kind=$kind", ("$kind", (int)CompanionKind.WrapUp))
                : All<CompanionCard>("SELECT payload FROM companion_cards WHERE profile_id=$profile AND kind=$kind",
                    ("$profile", ProfileKey(profileId)), ("$kind", (int)CompanionKind.WrapUp));
            foreach (var card in cards)
                if (card.WrapUp?.Habit is { } habit && (habitId is null || habit.Id == habitId))
                    SaveCompanionCard(CompanionService.WithoutHabit(card));
        }

        private static string ProfileKey(Guid? id) => (id ?? Guid.Empty).ToString("N");
        private static object Ticks(DateTimeOffset? value) => value is { } date ? date.UtcTicks : DBNull.Value;
    }
}
