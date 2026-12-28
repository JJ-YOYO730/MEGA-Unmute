namespace MeetingAudioAgent.Core.Storage;

public sealed partial class SqliteRepository
{
    // Keep the speech provider's word-level JSON out of search and follow-up queries.
    // The covering index lives in the same DB and changes/deletes with each source row.
    internal Dictionary<Guid, string> ReadOriginalTexts(Guid id)
    {
        using var db = SqliteDatabase.Open(Paths.DatabasePath, readOnly: true);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT id,json_extract(payload,'$.OriginalText') FROM utterances
            WHERE recording_id=$id
            """;
        cmd.Parameters.AddWithValue("$id", id.ToString());
        using var rows = cmd.ExecuteReader();
        var originals = new Dictionary<Guid, string>();
        while (rows.Read())
            if (!rows.IsDBNull(1) && rows.GetString(1) is { } text && !string.IsNullOrWhiteSpace(text))
                originals[rows.GetGuid(0)] = text;
        return originals;
    }

    // These are only upper bounds. A hit is always rechecked on the *visible* transcript,
    // including exclusions and edits. Unknown/out-of-sync recordings must be loaded normally.
    internal Dictionary<Guid, int> ReadLookupBounds(IEnumerable<Guid> scope, IReadOnlyDictionary<Guid, string> imported,
        Func<string, int> score, int maxScore, CancellationToken ct)
    {
        var bounds = new Dictionary<Guid, int>();
        using var db = SqliteDatabase.Open(Paths.DatabasePath, readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        using var version = db.CreateCommand();
        version.Transaction = tx;
        version.CommandText = "SELECT revision FROM recording_source_revisions WHERE recording_id=$id";
        var key = version.Parameters.AddWithValue("$id", "");
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT json_extract(payload,'$.OriginalText'), json_extract(payload,'$.EditedText')
            FROM utterances INDEXED BY utterances_lookup_text WHERE recording_id=$id
            """;
        var recording = cmd.Parameters.AddWithValue("$id", "");
        foreach (var id in scope)
        {
            ct.ThrowIfCancellationRequested();
            if (!imported.TryGetValue(id, out var stamp) || string.IsNullOrEmpty(stamp)) continue;
            key.Value = recording.Value = id.ToString();
            if (version.ExecuteScalar() as string != stamp) continue;
            using var rows = cmd.ExecuteReader();
            var best = 0;
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (!rows.IsDBNull(0)) best = Math.Max(best, score(rows.GetString(0)));
                if (!rows.IsDBNull(1)) best = Math.Max(best, score(rows.GetString(1)));
                if (best == maxScore) break;
            }
            bounds.Add(id, best);
        }
        tx.Commit();
        return bounds;
    }
}
