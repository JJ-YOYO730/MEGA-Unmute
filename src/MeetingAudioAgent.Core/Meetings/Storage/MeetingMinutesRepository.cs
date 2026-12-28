using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Meetings.Storage;

/// <summary>Independent store: existing ASR databases and their schema version are never migrated here.</summary>
public sealed partial class MeetingMinutesRepository(AppPaths paths, bool backfillTitles = true)
{
    internal const string UpgradedJobWithSteps = "旧版整理已有步骤记录。已保留原结果，可点击整理会议启动新版流程。";
    private readonly object gate = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> heldJobs = new();
    internal static void HoldJob(Guid id) => heldJobs.TryAdd(id, 0);
    internal static void ReleaseJob(Guid id) => heldJobs.TryRemove(id, out _);
    private static bool HasOwner(MinutesJob job)
    {
        if (job.OwnerProcessId == Environment.ProcessId) return heldJobs.ContainsKey(job.Id);
        if (job.OwnerProcessId is not { } pid) return false;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == job.OwnerProcessStartTicks;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }
    private static void ReclaimJobs(SqliteConnection c, SqliteTransaction tx, bool startup)
    {
        foreach (var job in Read<MinutesJob>(c, tx, "SELECT payload FROM jobs WHERE state=$s", ("$s", (int)MinutesJobState.Generating)))
            if (!HasOwner(job) && (startup || (job.StageStartedAtUtc ?? job.CreatedAtUtc) < DateTimeOffset.UtcNow.AddMinutes(-5)))
                RecoverInterruptedJob(c, tx, job);
    }
    private SqliteConnection Open() => MeetingAudioAgent.Core.Storage.SqliteDatabase.Open(paths.MeetingsDatabasePath);

    public void Initialize()
    {
        lock (gate)
        {
            paths.EnsureDirectories();
            using var c = Open();
            using var check = c.CreateCommand(); check.CommandText = "PRAGMA user_version";
            var version = Convert.ToInt32(check.ExecuteScalar());
            if (version > 1) throw new InvalidDataException("会议纪要数据库由较新版本创建");
            using var tx = c.BeginTransaction(deferred: false);
            Execute(c, tx, """
                CREATE TABLE IF NOT EXISTS meetings(id TEXT PRIMARY KEY,payload TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS jobs(id TEXT PRIMARY KEY,kind INTEGER NOT NULL,target TEXT NOT NULL,job_key TEXT NOT NULL UNIQUE,state INTEGER NOT NULL,payload TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS jobs_pending ON jobs(state,kind);
                CREATE INDEX IF NOT EXISTS jobs_target ON jobs(target,kind,state);
                CREATE TABLE IF NOT EXISTS versions(id TEXT PRIMARY KEY,meeting_id TEXT NOT NULL REFERENCES meetings(id),payload TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS versions_meeting ON versions(meeting_id);
                CREATE TABLE IF NOT EXISTS steps(job_id TEXT NOT NULL REFERENCES jobs(id),step_key TEXT NOT NULL,payload TEXT NOT NULL,PRIMARY KEY(job_id,step_key));
                CREATE TABLE IF NOT EXISTS questions(id TEXT PRIMARY KEY,meeting_id TEXT NOT NULL REFERENCES meetings(id),payload TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS days(day_key TEXT PRIMARY KEY,payload TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS day_versions(job_id TEXT PRIMARY KEY REFERENCES jobs(id),payload TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS day_digest_pending(day_key TEXT PRIMARY KEY, due_utc_ticks INTEGER NOT NULL);
                PRAGMA user_version=1;
                """ + ImportedSourcesSchema);
            using var pending = c.CreateCommand();
            pending.Transaction = tx;
            pending.CommandText = "SELECT 1 FROM pragma_table_info('day_digest_pending') WHERE name='context_json'";
            if (pending.ExecuteScalar() is null)
                Execute(c, tx, "ALTER TABLE day_digest_pending ADD COLUMN context_json TEXT");
            tx.Commit();
        }
    }

    private static void Execute(SqliteConnection c, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }
    private static IReadOnlyList<T> Read<T>(SqliteConnection c, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using var reader = cmd.ExecuteReader(); var values = new List<T>();
        while (reader.Read()) values.Add(JsonSerializer.Deserialize<T>(reader.GetString(0))!);
        return values;
    }
    private IReadOnlyList<T> Read<T>(string sql, params (string Name, object? Value)[] parameters)
    { using var c = Open(); return Read<T>(c, null, sql, parameters); }

    internal IReadOnlyList<StoredMeeting> GetMeetings() => Read<StoredMeeting>("SELECT payload FROM meetings ORDER BY id");
    private SqliteReadCache<IReadOnlyList<(StoredMeeting, MinutesVersionBrief?, bool)>>? summaryCache;
    private SqliteReadCache<IReadOnlyList<MinutesJob>>? jobsCache;

    // Standalone repository callers do not own a lifetime. Only the coordinator opts into caching.
    internal void StartReadCache()
    {
        summaryCache ??= new(paths.MeetingsDatabasePath);
        jobsCache ??= new(paths.MeetingsDatabasePath);
    }

    internal void StopReadCache()
    {
        summaryCache?.Dispose();
        jobsCache?.Dispose();
    }

    internal IReadOnlyList<StoredMeeting> GetMeetingsById(IReadOnlyCollection<Guid> ids) =>
        ids.Count == 0 ? [] : Read<StoredMeeting>(
            "SELECT payload FROM meetings WHERE id IN (SELECT value FROM json_each($ids)) ORDER BY id",
            ("$ids", JsonSerializer.Serialize(ids)));

    internal IReadOnlyList<(StoredMeeting Meeting, MinutesVersionBrief? Version, bool HasLines)> GetMeetingSummaryRows() =>
        summaryCache?.Read(ReadMeetingSummaryRows) ?? ReadMeetingSummaryRows();

    private IReadOnlyList<(StoredMeeting, MinutesVersionBrief?, bool)> ReadMeetingSummaryRows()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT json_remove(meeting.payload, '$.Source.Lines'),
                CASE WHEN version.id IS NULL THEN NULL ELSE json_object(
                    'Id', version.id,
                    'CreatedAtUtc', json_extract(version.payload, '$.CreatedAtUtc'),
                    'InputVersion', json_extract(version.payload, '$.InputVersion'),
                    'ConfigurationVersion', json_extract(version.payload, '$.ConfigurationVersion'),
                    'TemplateVersion', json_extract(version.payload, '$.TemplateVersion'),
                    'Title', json_extract(version.payload, '$.Artifact.Auxiliary.Title'),
                    'Summary', json_extract(version.payload, '$.Artifact.Auxiliary.Summary'),
                    'IsManualEdit', json(CASE WHEN json_extract(version.payload, '$.IsManualEdit') = 1 THEN 'true' ELSE 'false' END),
                    'IsPartial', json(CASE WHEN json_extract(version.payload, '$.IsPartial') = 1 THEN 'true' ELSE 'false' END),
                    'HasDecisionEvidence', json(CASE WHEN json_array_length(version.payload, '$.Artifact.Auxiliary.DecisionEvidence') > 0
                        THEN 'true' ELSE 'false' END),
                    'IsProvisional', json(CASE WHEN json_extract(version.payload, '$.Artifact.IsProvisional') = 1 THEN 'true'
                        WHEN json_extract(version.payload, '$.TemplateVersion') = $oldTemplate
                            AND json_valid(version.payload ->> '$.Artifact.DataJson') = 1 THEN
                            CASE WHEN trim(json_extract(version.payload ->> '$.Artifact.DataJson', '$.lead')) = ''
                                AND json_array_length(version.payload ->> '$.Artifact.DataJson', '$.decisions') = 0
                                AND json_array_length(version.payload ->> '$.Artifact.DataJson', '$.actions') = 0
                                AND json_array_length(version.payload ->> '$.Artifact.DataJson', '$.topics') = 1
                                AND json_extract(version.payload ->> '$.Artifact.DataJson', '$.topics[0].title') = $reviewTitle
                            THEN 'true' ELSE 'false' END
                        ELSE 'false' END),
                    'SourceSpeakerExclusionVersion', json_extract(version.payload, '$.SourceSpeakerExclusionVersion'),
                    'RecordingToMinutesElapsed', json_extract(version.payload, '$.RecordingToMinutesElapsed')
                ) END,
                json_type(meeting.payload, '$.Source.Lines[0]') IS NOT NULL
            FROM meetings AS meeting LEFT JOIN versions AS version ON version.id=json_extract(meeting.payload, '$.CurrentVersionId')
            ORDER BY meeting.id
            """;
        command.Parameters.AddWithValue("$oldTemplate", MinutesGenerator.SegmentedFactsTemplateVersion);
        command.Parameters.AddWithValue("$reviewTitle", MinutesPresentation.UnmergedTopic);
        using var rows = command.ExecuteReader();
        var result = new List<(StoredMeeting, MinutesVersionBrief?, bool)>();
        while (rows.Read())
            result.Add((JsonSerializer.Deserialize<StoredMeeting>(rows.GetString(0))!,
                rows.IsDBNull(1) ? null : JsonSerializer.Deserialize<MinutesVersionBrief>(rows.GetString(1)), rows.GetBoolean(2)));
        return result;
    }
    internal StoredMeeting? GetMeeting(Guid id) => Read<StoredMeeting>("SELECT payload FROM meetings WHERE id=$id", ("$id", id.ToString())).SingleOrDefault();

    internal (StoredMeeting Meeting, IReadOnlyList<MinutesVersion> Versions) ReadMeetingWithVersions(Guid id, bool currentOnly = false)
    {
        using var connection = Open();
        using var snapshot = connection.BeginTransaction(deferred: true);
        var key = ("$id", id.ToString());
        var meeting = Read<StoredMeeting>(connection, snapshot, "SELECT payload FROM meetings WHERE id=$id", key).SingleOrDefault()
            ?? throw new KeyNotFoundException("会议不存在");
        IReadOnlyList<MinutesVersion> versions = currentOnly
            ? meeting.CurrentVersionId is { } current
                ? Read<MinutesVersion>(connection, snapshot, "SELECT payload FROM versions WHERE meeting_id=$id AND id=$version",
                    key, ("$version", current.ToString())) : []
            : Read<MinutesVersion>(connection, snapshot, "SELECT payload FROM versions WHERE meeting_id=$id ORDER BY rowid DESC", key);
        snapshot.Commit();
        return (meeting, versions);
    }

    internal bool TryGetMeetingStartTime(Guid id, out DateTimeOffset? startUtc)
    {
        startUtc = null;
        if (!File.Exists(paths.MeetingsDatabasePath)) return false;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = paths.MeetingsDatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json_extract(payload, '$.StartUtc') FROM meetings WHERE id=$id";
        command.Parameters.AddWithValue("$id", id.ToString());
        using var row = command.ExecuteReader();
        if (!row.Read()) return false;
        if (!row.IsDBNull(0)) startUtc = row.GetDateTimeOffset(0);
        return true;
    }

    internal string? GetTranscriptExportTitle(Guid id)
    {
        if (!File.Exists(paths.MeetingsDatabasePath)) return null;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = paths.MeetingsDatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT coalesce(nullif(trim(json_extract(payload, '$.UserTitle')), ''),
                nullif(trim(json_extract(payload, '$.ManualMinutesTitle')), ''),
                CASE WHEN json_extract(payload, '$.TitleBackfill.Undone') = 1
                    THEN json_extract(payload, '$.TitleBackfill.OriginalTitle')
                    WHEN json_extract(payload, '$.TitleBackfill.SourceSpeakerExclusionVersion')
                        IS json_extract(payload, '$.Source.SpeakerExclusionVersion')
                    THEN json_extract(payload, '$.TitleBackfill.SuggestedTitle') END)
            FROM meetings WHERE id=$id
            """;
        command.Parameters.AddWithValue("$id", id.ToString());
        return command.ExecuteScalar() as string;
    }

    internal void SaveMeeting(StoredMeeting meeting)
    {
        lock (gate) { using var c = Open(); SaveMeeting(c, null, meeting); }
    }
    private static void SaveMeeting(SqliteConnection c, SqliteTransaction? tx, StoredMeeting value) =>
        Execute(c, tx, "INSERT INTO meetings(id,payload) VALUES($id,$p) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload",
            ("$id", value.Id.ToString()), ("$p", JsonSerializer.Serialize(value)));
    internal void UpdateMeeting(Guid id, Func<StoredMeeting, StoredMeeting> update)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            var meeting = Read<StoredMeeting>(c, tx, "SELECT payload FROM meetings WHERE id=$id", ("$id", id.ToString())).Single();
            var updated = update(meeting);
            SaveMeeting(c, tx, updated); tx.Commit();
            NotifyTranscriptMetadataChanged(meeting, updated);
        }
    }

    internal IReadOnlyList<MinutesJob> GetJobs() => Read<MinutesJob>("SELECT payload FROM jobs ORDER BY rowid");
    internal IReadOnlyList<MinutesJob> GetJobBriefs() => jobsCache?.Read(ReadJobBriefs) ?? ReadJobBriefs();
    private IReadOnlyList<MinutesJob> ReadJobBriefs() =>
        Read<MinutesJob>("SELECT json_remove(payload, '$.InputJson', '$.ConfigurationJson') FROM jobs ORDER BY rowid");
    internal MinutesJob? GetJob(Guid id) => Read<MinutesJob>("SELECT payload FROM jobs WHERE id=$id", ("$id", id.ToString())).SingleOrDefault();
    // An unresolved attempt still exists after switching the model, endpoint or key.
    internal MinutesJob? FindDayJob(string target, string inputVersion) =>
        Read<MinutesJob>("""
            SELECT json_remove(payload, '$.InputJson', '$.ConfigurationJson') FROM jobs
                WHERE kind=$kind AND target=$target AND json_extract(payload,'$.InputVersion')=$input
                ORDER BY rowid DESC LIMIT 1
            """, ("$kind", (int)MinutesJobKind.Day), ("$target", target), ("$input", inputVersion)).SingleOrDefault();
    internal MinutesJob? LatestDayAttempt(string target) =>
        Read<MinutesJob>("SELECT payload FROM jobs WHERE kind=$kind AND target=$target ORDER BY rowid DESC LIMIT 1",
            ("$kind", (int)MinutesJobKind.Day), ("$target", target)).SingleOrDefault();
    internal MinutesJob? FindSourceJob(MinutesVersion version) => Read<MinutesJob>("""
        SELECT payload FROM jobs WHERE kind=$kind AND target=$target AND state=$state
            AND json_extract(payload,'$.InputVersion')=$input AND json_extract(payload,'$.ConfigurationVersion')=$config
            AND json_extract(payload,'$.TemplateVersion')=$template ORDER BY rowid DESC LIMIT 1
        """, ("$kind", (int)MinutesJobKind.Meeting), ("$target", version.MeetingId.ToString()),
        ("$state", (int)MinutesJobState.Completed), ("$input", version.InputVersion), ("$config", version.ConfigurationVersion),
        ("$template", version.TemplateVersion)).FirstOrDefault();
    internal MinutesJob EnsureJob(MinutesJob job)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            if (job.Kind == MinutesJobKind.Meeting)
            {
                var active = Read<MinutesJob>(c, tx,
                    "SELECT payload FROM jobs WHERE kind=$kind AND target=$target AND state IN ($queued,$running) ORDER BY rowid DESC LIMIT 1",
                    ("$kind", (int)MinutesJobKind.Meeting), ("$target", job.Target), ("$queued", (int)MinutesJobState.Queued), ("$running", (int)MinutesJobState.Generating)).SingleOrDefault();
                if (active is not null && active.SourceSpeakerExclusionVersion == job.SourceSpeakerExclusionVersion) { tx.Commit(); return active; }
            }
            var existing = Read<MinutesJob>(c, tx, "SELECT payload FROM jobs WHERE job_key=$k", ("$k", job.JobKey)).SingleOrDefault();
            if (existing is not null)
            {
                if (existing.Kind is MinutesJobKind.MeetingSegment or MinutesJobKind.Meeting && existing.State == MinutesJobState.NotRequested)
                {
                    var retried = existing with { State = MinutesJobState.Queued, Error = null, InputJson = job.InputJson };
                    SaveJob(c, tx, retried); tx.Commit(); return retried;
                }
                tx.Commit(); return existing;
            }
            SaveJob(c, tx, job); tx.Commit(); return job;
        }
    }
    internal MinutesJob EnsureForcedMeetingJob(MinutesJob job, bool reviewedCredentialChange = false)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            var active = Read<MinutesJob>(c, tx,
                "SELECT payload FROM jobs WHERE kind=$kind AND target=$target AND state IN ($queued,$running) ORDER BY rowid DESC LIMIT 1",
                ("$kind", (int)MinutesJobKind.Meeting), ("$target", job.Target), ("$queued", (int)MinutesJobState.Queued), ("$running", (int)MinutesJobState.Generating)).SingleOrDefault();
            if (active is not null && active.SourceSpeakerExclusionVersion == job.SourceSpeakerExclusionVersion) { tx.Commit(); return active; }
            var latest = Read<MinutesJob>(c, tx, "SELECT payload FROM jobs WHERE kind=$kind AND target=$target ORDER BY rowid DESC",
                ("$kind", (int)MinutesJobKind.Meeting), ("$target", job.Target)).FirstOrDefault(previous => previous.InputVersion == job.InputVersion
                    && previous.ConfigurationVersion == job.ConfigurationVersion && previous.TemplateVersion == job.TemplateVersion);
            if (latest?.State is MinutesJobState.Failed or MinutesJobState.Uncertain &&
                !(reviewedCredentialChange && job.CredentialBinding is not null && latest.CredentialBinding != job.CredentialBinding))
                throw new InvalidOperationException("当前整理失败或结果不确定，请使用重试以复用已保存步骤；不确定请求重试可能再次产生费用");
            var forced = job with { JobKey = job.JobKey + "|manual|" + job.Id.ToString("N") };
            SaveJob(c, tx, forced); tx.Commit(); return forced;
        }
    }
    private static void SaveJob(SqliteConnection c, SqliteTransaction? tx, MinutesJob job) =>
        Execute(c, tx, "INSERT INTO jobs(id,kind,target,job_key,state,payload) VALUES($id,$kind,$target,$key,$state,$p) ON CONFLICT(id) DO UPDATE SET job_key=excluded.job_key,state=excluded.state,payload=excluded.payload",
            ("$id", job.Id.ToString()), ("$kind", (int)job.Kind), ("$target", job.Target), ("$key", job.JobKey), ("$state", (int)job.State), ("$p", JsonSerializer.Serialize(job)));
    internal void SetJobState(Guid id, MinutesJobState state, string? error = null)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            var job = Read<MinutesJob>(c, tx, "SELECT payload FROM jobs WHERE id=$id", ("$id", id.ToString())).Single();
            SaveJob(c, tx, job with { State = state, Error = error }); tx.Commit();
        }
    }
    internal MinutesJob? TryClaimNextJob() => TryClaimNextJob(hold: false);
    internal MinutesJob? TryClaimNextJob(bool hold)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            ReclaimJobs(c, tx, startup: false);
            // Wait for current meetings before requesting a digest of their shared results.
            var job = Read<MinutesJob>(c, tx, """
                SELECT queued.payload FROM jobs AS queued WHERE queued.state=$queued AND NOT EXISTS (
                    SELECT 1 FROM jobs AS active WHERE
                        (active.state=$generating AND (
                            (queued.kind<>$segment AND active.kind=queued.kind AND active.target=queued.target)
                            OR (active.kind=$meeting AND queued.kind=$day)))
                        OR (queued.kind=$meeting AND active.kind=$segment AND active.target=queued.target
                            AND active.state IN ($queued,$generating)
                            AND json_extract(active.payload,'$.ConfigurationVersion')=json_extract(queued.payload,'$.ConfigurationVersion')))
                ORDER BY queued.kind=$day,queued.rowid LIMIT 1
                """, ("$queued", (int)MinutesJobState.Queued), ("$generating", (int)MinutesJobState.Generating),
                ("$meeting", (int)MinutesJobKind.Meeting), ("$day", (int)MinutesJobKind.Day), ("$segment", (int)MinutesJobKind.MeetingSegment)).SingleOrDefault();
            if (job is not null)
            {
                job = job with { State = MinutesJobState.Generating, Error = null, Stage = null, StageStartedAtUtc = DateTimeOffset.UtcNow,
                    OwnerProcessId = Environment.ProcessId, OwnerProcessStartTicks = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks };
                SaveJob(c, tx, job);
            }
            tx.Commit();
            if (hold && job is not null) HoldJob(job.Id);
            return job;
        }
    }
    internal void SetJobStage(Guid id, string stage)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            var job = Read<MinutesJob>(c, tx, "SELECT payload FROM jobs WHERE id=$id", ("$id", id.ToString())).Single();
            if (job.State == MinutesJobState.Generating && job.Stage != stage)
                SaveJob(c, tx, job with { Stage = stage, StageStartedAtUtc = DateTimeOffset.UtcNow });
            tx.Commit();
        }
    }

    internal void RecoverInterruptedJobs()
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            ReclaimJobs(c, tx, startup: true);
            tx.Commit();
        }
    }
    internal void RecoverInterruptedJob(Guid id)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            var job = Read<MinutesJob>(c, tx, "SELECT payload FROM jobs WHERE id=$id", ("$id", id.ToString())).Single();
            if (job.State == MinutesJobState.Generating) RecoverInterruptedJob(c, tx, job);
            tx.Commit();
        }
    }

    // A rejected receipt may have been billed, regardless of step name. A cancelled
    // request that never left this machine and an explicit Requeue have no error.
    private static bool RejectedResponse(GenerationStep step) =>
        step is { State: CheckpointState.Invalid, Error: not null };

    private static void RecoverInterruptedJob(SqliteConnection c, SqliteTransaction tx, MinutesJob job)
    {
        var steps = Read<GenerationStep>(c, tx, "SELECT payload FROM steps WHERE job_id=$id", ("$id", job.Id.ToString()));
        var unknown = steps.Any(s => s.State is CheckpointState.Requesting or CheckpointState.Uncertain);
        foreach (var step in steps.Where(s => s.State == CheckpointState.Requesting))
            SaveStep(c, tx, step with { State = CheckpointState.Uncertain, Error = "程序退出前未保存完整响应；重试可能再次产生费用" });
        var rejected = steps.Any(RejectedResponse);
        SaveJob(c, tx, job with
        {
            State = unknown ? MinutesJobState.Uncertain : rejected ? MinutesJobState.Failed : MinutesJobState.Queued,
            Error = unknown ? "请求结果不确定；请确认后手动重试"
                : rejected ? "文字服务已返回结果，未通过校验，可能已计费。已保留成功步骤，请核对后手动重试。" : null
        });
    }
    internal void UpgradeQueuedJobs(string templateVersion, IReadOnlyList<MeetingAudioAgent.Core.Contracts.MeetingPersonName>? roster = null)
    {
        lock (gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: false);
            var queued = Read<MinutesJob>(connection, tx, "SELECT payload FROM jobs WHERE state=$s ORDER BY rowid",
                ("$s", (int)MinutesJobState.Queued));
            bool Exists(string sql, string value)
            {
                using var cmd = connection.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$value", value);
                return Convert.ToInt32(cmd.ExecuteScalar()) == 1;
            }

            foreach (var job in queued)
            {
                var hasSteps = Exists("SELECT EXISTS (SELECT 1 FROM steps WHERE job_id=$value)", job.Id.ToString());
                if (job.Kind == MinutesJobKind.MeetingSegment)
                {
                    SaveJob(connection, tx, job with
                    {
                        State = hasSteps ? MinutesJobState.Failed : MinutesJobState.NotRequested,
                        Error = hasSteps ? UpgradedJobWithSteps : null
                    });
                    continue;
                }
                if (job.TemplateVersion == templateVersion) continue;
                var manualTag = "|manual|" + job.Id.ToString("N");
                var manualSuffix = job.JobKey.EndsWith(manualTag, StringComparison.Ordinal) ? manualTag : "";
                var oldSuffix = "|" + job.TemplateVersion + manualSuffix;
                if (!job.JobKey.EndsWith(oldSuffix, StringComparison.Ordinal) || hasSteps
                    || templateVersion == MinutesGenerator.SpeakerCodeTemplateVersion && job.Kind == MinutesJobKind.Meeting
                        && HasLegacySegmentRequests(connection, tx, job.Target))
                {
                    SaveJob(connection, tx, job with { State = MinutesJobState.Failed, Error = UpgradedJobWithSteps });
                    continue;
                }

                var newKey = job.JobKey[..^oldSuffix.Length] + "|" + templateVersion + manualSuffix;
                if (Exists("SELECT EXISTS (SELECT 1 FROM jobs WHERE job_key=$value)", newKey))
                {
                    SaveJob(connection, tx, job with { State = MinutesJobState.Failed, Error = "已存在对应的新版整理任务。" });
                    continue;
                }
                var input = job.InputJson;
                if (job.Kind == MinutesJobKind.Meeting && roster is { Count: > 0 }
                    && JsonSerializer.Deserialize<MeetingTranscript>(input) is { } source)
                    input = JsonSerializer.Serialize(source with { PersonRoster = MeetingPersonNames.ForRequest(source, roster) });
                SaveJob(connection, tx, job with { JobKey = newKey, TemplateVersion = templateVersion, InputJson = input });
            }
            tx.Commit();
        }
    }

    internal int RetryFailedMeetings(IReadOnlyDictionary<Guid, string> attempts, bool allowSplit = false)
    {
        if (attempts.Count == 0) return 0;
        lock (gate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction(deferred: false);
            var queued = 0;
            foreach (var (id, attempt) in attempts)
            {
                var job = Read<MinutesJob>(c, tx, "SELECT payload FROM jobs WHERE id=$id", ("$id", id.ToString())).SingleOrDefault();
                if (job is not { Kind: MinutesJobKind.Meeting, State: MinutesJobState.Failed, AllowPartial: false }
                    || job.AttemptKey != attempt) continue;
                Requeue(c, tx, job, allowSplit);
                queued++;
            }
            tx.Commit();
            return queued;
        }
    }

    internal void RetryJob(Guid jobId, bool allowSplit = false)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            var job = Read<MinutesJob>(c, tx, "SELECT payload FROM jobs WHERE id=$id", ("$id", jobId.ToString())).Single();
            if (job.State is MinutesJobState.Queued or MinutesJobState.Generating or MinutesJobState.Completed) { tx.Commit(); return; }
            Requeue(c, tx, job, allowSplit);
            tx.Commit();
        }
    }

    private static void Requeue(SqliteConnection c, SqliteTransaction tx, MinutesJob job, bool allowSplit)
    {
        var steps = Read<GenerationStep>(c, tx, "SELECT payload FROM steps WHERE job_id=$id", ("$id", job.Id.ToString()));
        // A capacity failure occurs before any request. An explicit retry may grant
        // the split permission without changing the identity of already paid work.
        if (allowSplit && steps.Count == 0 && job.Kind == MinutesJobKind.Meeting
            && JsonSerializer.Deserialize<TextProcessing.TextApiConfiguration>(job.ConfigurationJson) is { EnableLongMeetingSplit: false } config)
            job = job with { ConfigurationJson = JsonSerializer.Serialize(config with { EnableLongMeetingSplit = true }) };
        foreach (var step in steps.Where(s => s.State != CheckpointState.ResponseSaved))
            SaveStep(c, tx, step with { State = CheckpointState.Invalid, Error = null, Response = null });
        SaveJob(c, tx, job with { State = MinutesJobState.Queued, Error = null });
    }

    internal bool HasLegacySegmentRequests(Guid meetingId)
    {
        using var connection = Open();
        return HasLegacySegmentRequests(connection, null, meetingId.ToString());
    }

    private static bool HasLegacySegmentRequests(SqliteConnection connection, SqliteTransaction? transaction, string target)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT EXISTS (
                SELECT 1 FROM jobs JOIN steps ON steps.job_id=jobs.id
                WHERE jobs.kind=$kind AND jobs.target=$target
            )
            """;
        command.Parameters.AddWithValue("$kind", (int)MinutesJobKind.MeetingSegment);
        command.Parameters.AddWithValue("$target", target);
        return Convert.ToInt32(command.ExecuteScalar()) == 1;
    }

    internal GenerationStep? GetStep(Guid jobId, string key) => Read<GenerationStep>("SELECT payload FROM steps WHERE job_id=$id AND step_key=$key", ("$id", jobId.ToString()), ("$key", key)).SingleOrDefault();
    private static void SaveStep(SqliteConnection c, SqliteTransaction? tx, GenerationStep step) =>
        Execute(c, tx, "INSERT INTO steps(job_id,step_key,payload) VALUES($id,$key,$p) ON CONFLICT(job_id,step_key) DO UPDATE SET payload=excluded.payload",
            ("$id", step.JobId.ToString()), ("$key", step.Key), ("$p", JsonSerializer.Serialize(step)));
    internal GenerationStep BeginStep(Guid jobId, string key, string fingerprint, out bool started)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            var previous = Read<GenerationStep>(c, tx, "SELECT payload FROM steps WHERE job_id=$id AND step_key=$key", ("$id", jobId.ToString()), ("$key", key)).SingleOrDefault();
            // A new request fingerprint does not authorize retrying a rejected receipt.
            if (previous is not null && (previous.State is CheckpointState.Requesting or CheckpointState.Uncertain
                || RejectedResponse(previous)
                || previous.Fingerprint == fingerprint && previous.State != CheckpointState.Invalid))
            { started = false; tx.Commit(); return previous; }
            var step = new GenerationStep(jobId, key, fingerprint, CheckpointState.Requesting);
            SaveStep(c, tx, step); started = true; tx.Commit(); return step;
        }
    }
    internal void SaveStep(GenerationStep step) { lock (gate) { using var c = Open(); SaveStep(c, null, step); } }

    internal IReadOnlyList<MinutesVersion> GetVersions(Guid id) => Read<MinutesVersion>("SELECT payload FROM versions WHERE meeting_id=$id ORDER BY rowid DESC", ("$id", id.ToString()));
    internal MinutesVersion? GetVersion(Guid? id) => id.HasValue ? Read<MinutesVersion>("SELECT payload FROM versions WHERE id=$id", ("$id", id.Value.ToString())).SingleOrDefault() : null;
    internal void SaveGeneratedVersion(MinutesJob job, MinutesVersion version)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            var existingJob = Read<MinutesJob>(c, tx, "SELECT payload FROM jobs WHERE id=$id", ("$id", job.Id.ToString())).Single();
            if (existingJob.State == MinutesJobState.Completed) { tx.Commit(); return; }
            var meeting = Read<StoredMeeting>(c, tx, "SELECT payload FROM meetings WHERE id=$id", ("$id", version.MeetingId.ToString())).Single();
            if (version.RestoredLocally && (meeting.CurrentVersionId.HasValue || meeting.CandidateVersionId.HasValue
                || existingJob.Target != version.MeetingId.ToString() || existingJob.Kind != MinutesJobKind.Meeting
                || existingJob.InputVersion != version.InputVersion || meeting.Source.InputVersion != version.InputVersion
                || existingJob.State != MinutesJobState.Failed))
                throw new InvalidOperationException("只能从当前转写的失败任务恢复首份纪要");
            Execute(c, tx, "INSERT INTO versions(id,meeting_id,payload) VALUES($id,$m,$p)", ("$id", version.Id.ToString()), ("$m", version.MeetingId.ToString()), ("$p", JsonSerializer.Serialize(version)));
            var updated = ApplyTitle(meeting with { CurrentVersionId = version.Id, CandidateVersionId = null }, version);
            SaveMeeting(c, tx, updated);
            UpsertQuestions(c, tx, version.MeetingId, version.Artifact.Auxiliary.Questions);
            SaveJob(c, tx, existingJob with { State = MinutesJobState.Completed, Error = null }); tx.Commit();
            NotifyTranscriptMetadataChanged(meeting, updated);
        }
    }
    internal MinutesVersion SaveManualVersion(Guid meetingId, MinutesArtifact artifact, int expectedRevision, DateTimeOffset now,
        Guid expectedVersionId, string? manualTitle = null)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            var meeting = Read<StoredMeeting>(c, tx, "SELECT payload FROM meetings WHERE id=$id", ("$id", meetingId.ToString())).Single();
            var current = meeting.CurrentVersionId.HasValue ? Read<MinutesVersion>(c, tx, "SELECT payload FROM versions WHERE id=$id", ("$id", meeting.CurrentVersionId.Value.ToString())).SingleOrDefault() : null;
            if (current is null) throw new InvalidOperationException("请先生成会议纪要");
            if (current.Id != expectedVersionId || current.EditRevision != expectedRevision)
                throw new InvalidOperationException("纪要已由其他操作更新或切换版本，请重新载入后编辑");
            var edited = current with { Id = Guid.NewGuid(), CreatedAtUtc = now, Artifact = artifact, IsManualEdit = true, EditRevision = expectedRevision + 1 };
            Execute(c, tx, "INSERT INTO versions(id,meeting_id,payload) VALUES($id,$m,$p)", ("$id", edited.Id.ToString()), ("$m", meetingId.ToString()), ("$p", JsonSerializer.Serialize(edited)));
            var updated = meeting with { CurrentVersionId = edited.Id, ManualMinutesTitle = manualTitle ?? meeting.ManualMinutesTitle };
            SaveMeeting(c, tx, updated);
            UpsertQuestions(c, tx, meetingId, artifact.Auxiliary.Questions); tx.Commit();
            NotifyTranscriptMetadataChanged(meeting, updated);
            return edited;
        }
    }
    internal void UseVersion(Guid meetingId, Guid versionId)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            var version = Read<MinutesVersion>(c, tx, "SELECT payload FROM versions WHERE id=$id AND meeting_id=$m", ("$id", versionId.ToString()), ("$m", meetingId.ToString())).SingleOrDefault() ?? throw new ArgumentException("所选版本不属于当前会议");
            var meeting = Read<StoredMeeting>(c, tx, "SELECT payload FROM meetings WHERE id=$id", ("$id", meetingId.ToString())).Single();
            var updated = ApplyTitle(meeting with
            {
                CurrentVersionId = versionId, CandidateVersionId = null
            }, version);
            SaveMeeting(c, tx, updated);
            UpsertQuestions(c, tx, meetingId, version.Artifact.Auxiliary.Questions); tx.Commit();
            NotifyTranscriptMetadataChanged(meeting, updated);
        }
    }
    private static void UpsertQuestions(SqliteConnection c, SqliteTransaction tx, Guid meetingId, IReadOnlyList<EvidencePoint> questions)
    {
        var existing = Read<MeetingQuestion>(c, tx, "SELECT payload FROM questions WHERE meeting_id=$m", ("$m", meetingId.ToString()));
        foreach (var old in existing) SaveQuestion(c, tx, old with { IsCurrent = false });
        foreach (var point in questions)
        {
            // Provider numbering is unstable: confirmation belongs to the same content and evidence, never an ordinal.
            var normalizedText = Regex.Replace(point.Text.Normalize(NormalizationForm.FormKC).Trim(), @"\s+", " ");
            var identity = JsonSerializer.Serialize(new { Text = normalizedText,
                LineIds = point.LineIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() });
            var id = meetingId.ToString("N") + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            var old = existing.SingleOrDefault(q => q.Id == id);
            SaveQuestion(c, tx, new(id, meetingId, point.Text, point.LineIds, old?.Confirmed ?? false));
        }
    }
    private static void SaveQuestion(SqliteConnection c, SqliteTransaction? tx, MeetingQuestion question) =>
        Execute(c, tx, "INSERT INTO questions(id,meeting_id,payload) VALUES($id,$m,$p) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload",
            ("$id", question.Id), ("$m", question.MeetingId.ToString()), ("$p", JsonSerializer.Serialize(question)));
    internal IReadOnlyList<MeetingQuestion> GetQuestions(Guid? meetingId = null) => meetingId.HasValue
        ? Read<MeetingQuestion>("SELECT payload FROM questions WHERE meeting_id=$m ORDER BY rowid", ("$m", meetingId.Value.ToString()))
        : Read<MeetingQuestion>("SELECT payload FROM questions ORDER BY rowid");
    internal void SetQuestionConfirmed(string id, bool confirmed)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            var question = Read<MeetingQuestion>(c, tx, "SELECT payload FROM questions WHERE id=$id", ("$id", id)).SingleOrDefault() ?? throw new KeyNotFoundException("待确认项不存在");
            SaveQuestion(c, tx, question with { Confirmed = confirmed }); tx.Commit();
        }
    }
    internal StoredDay? GetDay(string key) => Read<StoredDay>("SELECT payload FROM days WHERE day_key=$k", ("$k", key)).SingleOrDefault();
    internal StoredDay? GetDayVersion(Guid jobId) => Read<StoredDay>("SELECT payload FROM day_versions WHERE job_id=$id", ("$id", jobId.ToString())).SingleOrDefault();
    internal void RestoreDayVersion(Guid jobId)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            var day = Read<StoredDay>(c, tx, "SELECT payload FROM day_versions WHERE job_id=$id", ("$id", jobId.ToString())).SingleOrDefault();
            if (day is not null)
                Execute(c, tx, "INSERT INTO days(day_key,payload) VALUES($k,$p) ON CONFLICT(day_key) DO UPDATE SET payload=excluded.payload", ("$k", day.Key), ("$p", JsonSerializer.Serialize(day)));
            tx.Commit();
        }
    }
    internal void SaveDay(MinutesJob job, StoredDay day, bool activate = true)
    {
        lock (gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(deferred: false);
            Execute(c, tx, "INSERT INTO day_versions(job_id,payload) VALUES($id,$p) ON CONFLICT(job_id) DO UPDATE SET payload=excluded.payload", ("$id", job.Id.ToString()), ("$p", JsonSerializer.Serialize(day)));
            if (activate) Execute(c, tx, "INSERT INTO days(day_key,payload) VALUES($k,$p) ON CONFLICT(day_key) DO UPDATE SET payload=excluded.payload", ("$k", day.Key), ("$p", JsonSerializer.Serialize(day)));
            SaveJob(c, tx, job with { State = MinutesJobState.Completed, Error = null }); tx.Commit();
        }
    }
}
