using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Assistant;

internal sealed partial class FollowUpRepository
{
    private readonly string path;
    private readonly bool readOnly;
    private readonly Lazy<bool> initialized;

    internal FollowUpRepository(string path, bool readOnly)
    {
        this.path = path;
        this.readOnly = readOnly;
        initialized = new(Initialize);
    }

    internal T Read<T>(Func<Session, T> read, Func<T> missing)
    {
        if (!initialized.Value) return missing();
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        return read(new Session(connection, transaction));
    }

    internal T Write<T>(Func<Session, T> write)
    {
        if (readOnly) throw new InvalidOperationException("离线预览中的行动中心只读。");
        _ = initialized.Value;
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var result = write(new Session(connection, transaction));
        transaction.Commit();
        return result;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, DefaultTimeout = 10,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate
        }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA foreign_keys = ON";
            command.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private bool Initialize()
    {
        if (readOnly && !File.Exists(path)) return false;
        if (!readOnly) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: readOnly);
        var session = new Session(connection, transaction);
        using var check = session.Command("PRAGMA user_version");
        var version = Convert.ToInt32(check.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        if (version > 2) throw new InvalidDataException("行动中心数据库由较新版本创建。");
        if (version == 0)
        {
            if (readOnly) return false;
            session.Execute("""
                CREATE TABLE IF NOT EXISTS followup_settings(id INTEGER PRIMARY KEY CHECK(id=1), payload TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS followup_tasks(id TEXT PRIMARY KEY, profile_id TEXT NOT NULL, state INTEGER NOT NULL, payload TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS followup_tasks_profile ON followup_tasks(profile_id, state);
                CREATE TABLE IF NOT EXISTS followup_updates(id TEXT PRIMARY KEY, task_id TEXT NOT NULL REFERENCES followup_tasks(id), payload TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS followup_updates_task ON followup_updates(task_id);
                CREATE TABLE IF NOT EXISTS followup_claims(task_id TEXT NOT NULL REFERENCES followup_tasks(id), trigger_at INTEGER NOT NULL,
                    claimed_at INTEGER NOT NULL, claim_token TEXT NOT NULL, PRIMARY KEY(task_id, trigger_at));
                CREATE TABLE IF NOT EXISTS followup_projects(meeting_id TEXT PRIMARY KEY, name TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS followup_schedule(id TEXT PRIMARY KEY, payload TEXT NOT NULL);
                PRAGMA user_version=2;
                """);
        }
        if (version == 1 && !readOnly) session.Execute("ALTER TABLE followup_claims ADD COLUMN claim_token TEXT; PRAGMA user_version=2;");
        if (!readOnly) session.CreateCompanionTables();
        transaction.Commit();
        return true;
    }

    internal sealed partial class Session(SqliteConnection connection, SqliteTransaction transaction)
    {
        internal FollowUpSettings? Settings() => One<FollowUpSettings>("SELECT payload FROM followup_settings WHERE id=1");

        internal void SaveSettings(FollowUpSettings settings) => Execute("""
            INSERT INTO followup_settings(id,payload) VALUES(1,$payload) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload
            """, ("$payload", JsonSerializer.Serialize(settings)));

        internal IReadOnlyList<FollowUpTask> Tasks(Guid profileId) =>
            All<FollowUpTask>("SELECT payload FROM followup_tasks WHERE profile_id=$profile ORDER BY rowid", ("$profile", profileId.ToString("N")));

        internal IReadOnlyList<FollowUpTask> TasksWithMeetingEvidence(string meetingIdsJson) =>
            All<FollowUpTask>("""
                SELECT payload FROM followup_tasks WHERE EXISTS(
                    SELECT 1 FROM json_each(payload, '$.Evidence') WHERE json_extract(value, '$.MeetingId') IN
                    (SELECT value FROM json_each($ids)))
                """, ("$ids", meetingIdsJson));

        internal IReadOnlyList<FollowUpTask> OpenTasks(Guid profileId) => All<FollowUpTask>("""
            SELECT payload FROM followup_tasks WHERE profile_id=$profile AND state=$open ORDER BY rowid
            """, ("$profile", profileId.ToString("N")), ("$open", (int)FollowUpTaskState.Open));

        internal FollowUpTask? Task(string id) => One<FollowUpTask>("SELECT payload FROM followup_tasks WHERE id=$id", ("$id", id));

        internal void SaveTask(FollowUpTask task) => Execute("""
            INSERT INTO followup_tasks(id,profile_id,state,payload) VALUES($id,$profile,$state,$payload)
            ON CONFLICT(id) DO UPDATE SET state=excluded.state,payload=excluded.payload
            """, ("$id", task.Id), ("$profile", task.SelfPersonId.ToString("N")),
            ("$state", (int)task.State), ("$payload", JsonSerializer.Serialize(task)));

        internal IReadOnlyList<FollowUpUpdate> Updates(Guid profileId) => All<FollowUpUpdate>("""
            SELECT followup_updates.payload FROM followup_updates JOIN followup_tasks ON task_id=followup_tasks.id
            WHERE profile_id=$profile ORDER BY followup_updates.rowid
            """, ("$profile", profileId.ToString("N")));

        internal FollowUpUpdate? Update(string id) => One<FollowUpUpdate>("SELECT payload FROM followup_updates WHERE id=$id", ("$id", id));

        internal void SaveUpdate(FollowUpUpdate update) => Execute("""
            INSERT INTO followup_updates(id,task_id,payload) VALUES($id,$task,$payload)
            ON CONFLICT(id) DO UPDATE SET payload=excluded.payload
            """, ("$id", update.Id), ("$task", update.TaskId), ("$payload", JsonSerializer.Serialize(update)));

        internal IReadOnlyList<FollowUpSchedule> Schedules() => All<FollowUpSchedule>("SELECT payload FROM followup_schedule");
        internal FollowUpSchedule? Schedule(Guid id) => One<FollowUpSchedule>("SELECT payload FROM followup_schedule WHERE id=$id", ("$id", id.ToString("N")));

        internal void SaveSchedule(FollowUpSchedule schedule) => Execute("""
            INSERT INTO followup_schedule(id,payload) VALUES($id,$payload) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload
            """, ("$id", schedule.Id.ToString("N")), ("$payload", JsonSerializer.Serialize(schedule)));

        internal void RemoveSchedule(Guid id) => Execute("DELETE FROM followup_schedule WHERE id=$id", ("$id", id.ToString("N")));

        internal IReadOnlyDictionary<Guid, string> Projects()
        {
            using var command = Command("SELECT meeting_id,name FROM followup_projects");
            using var reader = command.ExecuteReader();
            var result = new Dictionary<Guid, string>();
            while (reader.Read()) result.Add(Guid.Parse(reader.GetString(0)), reader.GetString(1));
            return result;
        }

        internal void LinkProject(Guid meetingId, string? name)
        {
            var id = meetingId.ToString("N");
            if (name is null) Execute("DELETE FROM followup_projects WHERE meeting_id=$id", ("$id", id));
            else Execute("""
                INSERT INTO followup_projects(meeting_id,name) VALUES($id,$name) ON CONFLICT(meeting_id) DO UPDATE SET name=excluded.name
                """, ("$id", id), ("$name", name));
        }

        internal bool TryClaim(string taskId, DateTimeOffset trigger, DateTimeOffset now, Guid token) => Execute("""
            INSERT INTO followup_claims(task_id,trigger_at,claimed_at,claim_token) VALUES($id,$trigger,$now,$token) ON CONFLICT DO NOTHING
            """, ("$id", taskId), ("$trigger", trigger.UtcTicks), ("$now", now.UtcTicks), ("$token", token.ToString("N"))) == 1;

        internal bool HasClaim(FollowUpReminder reminder)
        {
            using var command = Command("SELECT claim_token FROM followup_claims WHERE task_id=$id AND trigger_at=$trigger",
                ("$id", reminder.TaskId), ("$trigger", reminder.TriggerAtUtc.UtcTicks));
            return command.ExecuteScalar() is string token && token == reminder.ClaimToken.ToString("N");
        }

        internal void ReleaseClaim(string taskId, DateTimeOffset trigger, Guid token) => Execute("""
            DELETE FROM followup_claims WHERE task_id=$id AND trigger_at=$trigger AND claim_token=$token
            """, ("$id", taskId), ("$trigger", trigger.UtcTicks), ("$token", token.ToString("N")));

        internal SqliteCommand Command(string sql, params (string Name, object Value)[] parameters)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            return command;
        }

        internal int Execute(string sql, params (string Name, object Value)[] parameters)
        {
            using var command = Command(sql, parameters);
            return command.ExecuteNonQuery();
        }

        private T? One<T>(string sql, params (string Name, object Value)[] parameters) where T : class
        {
            using var command = Command(sql, parameters);
            return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<T>(json) : null;
        }

        private IReadOnlyList<T> All<T>(string sql, params (string Name, object Value)[] parameters)
        {
            using var command = Command(sql, parameters);
            using var reader = command.ExecuteReader();
            var result = new List<T>();
            while (reader.Read()) result.Add(JsonSerializer.Deserialize<T>(reader.GetString(0))!);
            return result;
        }
    }
}
