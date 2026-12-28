using System.Text.Json;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.App.ViewModels;

internal sealed record MicrophoneFilter(bool? Requested, bool Enabled, bool? Applied, string? Reason, bool Known, string? Lock, bool SafetyBypassed)
{
    public string Status => (Applied, Reason) switch
    {
        (true, null) => "本场已应用麦克风过滤，保留未确认的发言",
        (true, _) => "本场部分片段未过滤：" + Reason,
        (_, not null) => "本场未过滤：" + Reason,
        _ when Requested is null && Lock is not null && Applied is null => "本场未过滤：没有历史过滤记录",
        _ when Enabled => "本场已请求过滤，等待转写核实",
        _ => "本场未过滤：开关已关闭"
    };
    public bool CanConfirmLayout { get; init; }
    public string? Action => Reason switch
    {
        _ when CanConfirmLayout => "确认声道",
        _ when SafetyBypassed => null,
        { } r when r.Contains("需要按声道重新转写") => "按声道重新转写",
        { } r when r.Contains("混合转写") => null,
        { } r when r.Contains("声道") => "确认声道",
        { } r when r.Contains("模型不可用") => "检查本地模型",
        { } r when r.Contains("选择") || r.Contains("档案已不可用") => "去设置本人",
        not null => "去补声音样本",
        _ when Enabled && !Known && Lock is null => "确认声道",
        _ => null
    };

    internal static Task<Dictionary<Guid, MicrophoneFilter>> ReadAsync(AgentEngine engine, AppPaths paths,
        IReadOnlyList<RecordingSummary> summaries, bool reviewOnly, Dictionary<Guid, MicrophoneFilter> previous)
    {
        var stored = summaries.ToDictionary(s => s.Id);
        var facts = engine.GetMicrophoneFilterFacts(summaries);
        var filters = new Dictionary<Guid, MicrophoneFilter>(summaries.Count);
        foreach (var s in summaries)
        {
            var requested = s.SavedMicrophoneRequest;
            var editable = s.CanConfigureMicrophoneFilter && !s.PreparationStarted;
            if (editable || s.State is RecordingState.Queued or RecordingState.Preprocessing)
                requested ??= s.MicrophoneSelfOnlyRequested;
            if (s.SegmentRecordingIds is { Count: > 0 } parts)
            {
                var requests = parts.Select(id => stored.GetValueOrDefault(id)?.SavedMicrophoneRequest);
                requested = requests.Any(value => value == true) ? true : requests.All(value => value == false) ? false : null;
            }
            var note = s.SpeechProcessingNote;
            var split = s.HasMicrophoneTrack;
            var speech = facts.GetValueOrDefault(s.Id);
            var applied = speech?.Applied == true;
            if (s.SavedMicrophoneRequest is { } chosen && s.CanToggleMicrophoneFilter) requested = chosen;
            else if (note is not null || speech?.HasMicrophone == true) requested = true;
            string? reason = note?.Replace("本次未应用麦克风过滤。", "").Replace("，使用普通混合转写。", "").Trim();
            if (speech?.CannotVerifySelf == true)
                reason = string.Join("、", new[] { reason, "无法核实本人发言" }.Where(text => text is not null));
            reason = speech?.SafetyReason ?? reason;
            if (applied && reason is null && speech!.MixedOrIncomplete)
                reason = "部分片段为混合转写或尚未完成";
            if (s.State == RecordingState.Completed && requested == true && !applied && reason is null)
                reason = "缺少可核实的本人发言记录";
            var mixedOnly = s.TotalChunks > 0 && !split;
            if (s.CanToggleMicrophoneFilter && s.SavedMicrophoneRequest == false && split)
            { requested = false; reason = null; applied = false; }
            else if (s.CanToggleMicrophoneFilter && mixedOnly && s.SavedMicrophoneRequest == true)
                reason = s.CanRetranscribeByChannel ? "本场是混合转写，需要按声道重新转写后才能过滤" : "本场是混合转写，无法过滤";
            var separated = s.ChannelLayout == CaptureChannelLayout.LeftMicrophoneRightComputer;
            var locked = reviewOnly ? "当前为只读预览"
                : !separated && editable && s.IsImported ? "声道来源未确认，当前按混合录音处理"
                : !separated ? "声道来源未确认，无法只保留本人"
                : editable || s.CanToggleMicrophoneFilter ? null
                : s.SegmentRecordingIds is { Count: > 0 } ? "合并录音沿用各片段设置，开关只读" : "本场正在转写，完成后可以修改";
            filters[s.Id] = new(requested, requested == true,
                applied ? true : requested == false || reason is not null ? false : null, reason,
                s.ChannelLayout == CaptureChannelLayout.LeftMicrophoneRightComputer, locked, speech?.SafetyReason is not null)
            { CanConfirmLayout = !reviewOnly && editable && s.IsImported && !separated };
        }
        if (!reviewOnly)
        {
            var changed = filters.Where(pair => previous.GetValueOrDefault(pair.Key) != pair.Value).ToDictionary();
            if (changed.Count > 0) PersistChanges(paths, changed);
        }
        return Task.FromResult(filters);
    }

    private static void PersistChanges(AppPaths paths, Dictionary<Guid, MicrophoneFilter> changed)
    {
        using var db = SqliteDatabase.Open(paths.DatabasePath);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='microphone_filter'),
                EXISTS(SELECT 1 FROM sqlite_master WHERE type='view' AND name='microphone_filter_counts')
            """;
        bool table, counts;
        using (var schema = cmd.ExecuteReader())
        {
            schema.Read();
            table = schema.GetBoolean(0);
            counts = schema.GetBoolean(1);
        }
        // The first in-memory snapshot is empty on every launch. Compare against the
        // three persisted values before opening a write transaction or firing triggers.
        if (table)
        {
            cmd.CommandText = """
                SELECT m.recording_id,m.requested,m.applied,m.reason FROM json_each($ids) target
                JOIN microphone_filter m ON m.recording_id=target.value
                """;
            cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(changed.Keys));
            using (var rows = cmd.ExecuteReader())
            {
                while (rows.Read())
                {
                    var id = rows.GetGuid(0);
                    var state = changed[id];
                    if (state.Requested == (rows.IsDBNull(1) ? (bool?)null : rows.GetBoolean(1))
                        && state.Applied == (rows.IsDBNull(2) ? (bool?)null : rows.GetBoolean(2))
                        && state.Reason == (rows.IsDBNull(3) ? null : rows.GetString(3)))
                        changed.Remove(id);
                }
            }
            cmd.Parameters.Clear();
            if (changed.Count == 0 && counts) return;
        }

        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        if (!table || !counts)
        {
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS microphone_filter(recording_id TEXT PRIMARY KEY REFERENCES recordings(id) ON DELETE CASCADE, requested INTEGER, applied INTEGER, reason TEXT);
                CREATE VIEW IF NOT EXISTS microphone_filter_counts AS SELECT requested, applied, reason, count(*) AS recordings FROM microphone_filter GROUP BY requested, applied, reason;
                """;
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = """
            INSERT INTO microphone_filter(recording_id,requested,applied,reason)
            SELECT id,$requested,$applied,$reason FROM recordings WHERE id=$id
            ON CONFLICT(recording_id) DO UPDATE SET requested=excluded.requested, applied=excluded.applied, reason=excluded.reason
            WHERE microphone_filter.requested IS NOT excluded.requested OR microphone_filter.applied IS NOT excluded.applied
                OR microphone_filter.reason IS NOT excluded.reason;
            """;
        var key = cmd.Parameters.Add("$id", SqliteType.Text);
        var requested = cmd.Parameters.Add("$requested", SqliteType.Integer);
        var applied = cmd.Parameters.Add("$applied", SqliteType.Integer);
        var reason = cmd.Parameters.Add("$reason", SqliteType.Text);
        foreach (var (id, state) in changed)
        {
            key.Value = id.ToString();
            requested.Value = (object?)state.Requested ?? DBNull.Value;
            applied.Value = (object?)state.Applied ?? DBNull.Value;
            reason.Value = (object?)state.Reason ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
