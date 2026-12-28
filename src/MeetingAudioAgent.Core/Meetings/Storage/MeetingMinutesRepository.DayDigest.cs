using System.Text.Json;

namespace MeetingAudioAgent.Core.Meetings.Storage;

internal sealed record PendingDayContext(Guid Id, string ConfigurationVersion, string TemplateVersion, Guid? CredentialBinding,
    bool Held = false);

public sealed partial class MeetingMinutesRepository
{
    internal void MigrateDayFingerprints(
        Func<MinutesJob, (string Version, IReadOnlyDictionary<Guid, string?>? Sources)?> project)
    {
        lock (gate)
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            var oldJobs = Read<MinutesJob>(connection, transaction, """
                SELECT payload FROM jobs WHERE kind=$kind AND json_extract(payload, '$.DayFingerprintVersion') IS NULL ORDER BY rowid
                """, ("$kind", (int)MinutesJobKind.Day));
            foreach (var job in oldJobs)
            {
                var source = project(job);
                SaveJob(connection, transaction, job with { InputVersion = source?.Version ?? job.InputVersion, DayFingerprintVersion = 1 });
                if (source is not { } updated) continue;
                var oldVersion = Read<StoredDay>(connection, transaction, "SELECT payload FROM day_versions WHERE job_id=$id",
                    ("$id", job.Id.ToString())).SingleOrDefault();
                if (oldVersion is null) continue;
                var replacement = oldVersion with { InputVersion = updated.Version, SourceExclusionVersions = updated.Sources };
                var payload = JsonSerializer.Serialize(replacement);
                Execute(connection, transaction, "UPDATE day_versions SET payload=$payload WHERE job_id=$id",
                    ("$payload", payload), ("$id", job.Id.ToString()));
                Execute(connection, transaction, """
                    UPDATE days SET payload=$payload WHERE day_key=$key
                        AND json_extract(payload, '$.InputVersion')=$old
                        AND json_extract(payload, '$.CreatedAtUtc')=$created
                        AND json_extract(payload, '$.ConfigurationVersion')=$config
                        AND json_extract(payload, '$.TemplateVersion')=$template
                    """, ("$payload", payload), ("$key", oldVersion.Key), ("$old", oldVersion.InputVersion),
                    ("$created", JsonSerializer.Serialize(oldVersion.CreatedAtUtc).Trim('"')),
                    ("$config", oldVersion.ConfigurationVersion), ("$template", oldVersion.TemplateVersion));
            }
            transaction.Commit();
        }
    }

    internal void MarkDayDigestPending(string key, long dueTicks, PendingDayContext context)
    {
        using var connection = Open();
        // Keep the original destination while coalescing subsequent edits, even after a restart.
        Execute(connection, null, "INSERT OR IGNORE INTO day_digest_pending(day_key,due_utc_ticks,context_json) VALUES($key,$due,$context)",
            ("$key", key), ("$due", dueTicks), ("$context", JsonSerializer.Serialize(context)));
    }

    internal PendingDayContext? GetPendingDayDigest(string key)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT context_json FROM day_digest_pending WHERE day_key=$key";
        command.Parameters.AddWithValue("$key", key);
        var value = command.ExecuteScalar();
        if (value is null) return null;
        if (value is string json)
        {
            try
            {
                if (JsonSerializer.Deserialize<PendingDayContext>(json) is { } context && context.Id != Guid.Empty)
                    return context;
            }
            catch (JsonException) { }
        }
        // A pre-upgrade or unreadable pending row is not permission to use a new account.
        return new(Guid.Empty, "", "", null, Held: true);
    }

    internal void HoldPendingDayDigest(string key, PendingDayContext context)
    {
        using var connection = Open();
        Execute(connection, null, "UPDATE day_digest_pending SET due_utc_ticks=$never,context_json=$context WHERE day_key=$key",
            ("$never", long.MaxValue), ("$context", JsonSerializer.Serialize(context with { Held = true })), ("$key", key));
    }

    internal void ClearPendingDayDigest(string key)
    {
        using var connection = Open();
        Execute(connection, null, "DELETE FROM day_digest_pending WHERE day_key=$key", ("$key", key));
    }

    internal IReadOnlyList<string> GetDueDayDigests(long utcTicks)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT day_key FROM day_digest_pending WHERE due_utc_ticks <= $now ORDER BY due_utc_ticks, day_key";
        command.Parameters.AddWithValue("$now", utcTicks);
        using var reader = command.ExecuteReader();
        var dates = new List<string>();
        while (reader.Read()) dates.Add(reader.GetString(0));
        return dates;
    }

    internal bool HasActiveDayDigest(string key)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM jobs WHERE kind=$kind AND target=$key AND state IN ($queued, $generating) LIMIT 1";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$kind", (int)MinutesJobKind.Day);
        command.Parameters.AddWithValue("$queued", (int)MinutesJobState.Queued);
        command.Parameters.AddWithValue("$generating", (int)MinutesJobState.Generating);
        return command.ExecuteScalar() is not null;
    }
}
