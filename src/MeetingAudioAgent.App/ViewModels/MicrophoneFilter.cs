using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;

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
    public string? Action => Reason switch
    {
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

    internal static async Task<Dictionary<Guid, MicrophoneFilter>> ReadAsync(AgentEngine engine, AppPaths paths,
        IReadOnlyList<RecordingSummary> summaries, bool reviewOnly, Dictionary<Guid, MicrophoneFilter> previous)
    {
        var store = new SqliteRepository(paths);
        var stored = store.GetRecordings().ToDictionary(r => r.Id);
        var filters = new Dictionary<Guid, MicrophoneFilter>();
        foreach (var s in summaries)
        {
            if (!stored.TryGetValue(s.Id, out var r)) continue;
            var requested = r.MicrophoneSelfOnlyRequested;
            var editable = s.CanConfigureMicrophoneFilter && r.PreparationStartedAtUtc is null;
            if (editable || s.State is RecordingState.Queued or RecordingState.Preprocessing)
                requested ??= s.MicrophoneSelfOnlyRequested;
            if (r.SegmentRecordingIds is { Count: > 0 } parts)
            {
                var requests = parts.Select(id => stored.GetValueOrDefault(id)?.MicrophoneSelfOnlyRequested);
                requested = requests.Any(value => value == true) ? true : requests.All(value => value == false) ? false : null;
            }
            var note = r.SpeechProcessingNote;
            var split = r.MicrophoneSelfPersonId.HasValue || r.SegmentRecordingIds is { Count: > 0 }
                && store.GetChunks(r.Id).Any(c => c.Channel == AudioChannel.Microphone);
            var doc = split && s.TotalChunks > 0 ? await engine.GetTranscriptAsync(s.Id) : null;
            var applied = doc?.MicrophoneFilterApplied == true;
            if (r.MicrophoneSelfOnlyRequested is { } chosen && s.CanToggleMicrophoneFilter) requested = chosen;
            else if (note is not null || doc?.Chunks.Any(c => c.Channel == AudioChannel.Microphone) == true) requested = true;
            string? reason = note?.Replace("本次未应用麦克风过滤。", "").Replace("，使用普通混合转写。", "").Trim();
            if (doc?.SpeechProcessingNote?.Contains("无法核实本人发言") == true)
                reason = string.Join("、", new[] { reason, "无法核实本人发言" }.Where(text => text is not null));
            reason = doc?.MicrophoneFilterSafetyReason ?? reason;
            if (applied && reason is null && doc!.Chunks.Any(c => c.Channel == AudioChannel.Mixed || c.State != ChunkState.Completed))
                reason = "部分片段为混合转写或尚未完成";
            if (s.State == RecordingState.Completed && requested == true && !applied && reason is null)
                reason = "缺少可核实的本人发言记录";
            var mixedOnly = s.TotalChunks > 0 && !split;
            if (s.CanToggleMicrophoneFilter && r.MicrophoneSelfOnlyRequested == false && split)
            { requested = false; reason = null; applied = false; }
            else if (s.CanToggleMicrophoneFilter && mixedOnly && r.MicrophoneSelfOnlyRequested == true)
                reason = s.CanRetranscribeByChannel ? "本场是混合转写，需要按声道重新转写后才能过滤" : "本场是混合转写，无法过滤";
            var separated = s.ChannelLayout == CaptureChannelLayout.LeftMicrophoneRightComputer;
            var locked = reviewOnly ? "当前为只读预览"
                : !separated ? "这场录音的麦克风和电脑声音没有分开，无法只保留本人"
                : editable || s.CanToggleMicrophoneFilter ? null
                : r.SegmentRecordingIds is { Count: > 0 } ? "合并录音沿用各片段设置，开关只读" : "本场正在转写，完成后可以修改";
            filters[s.Id] = new(requested, requested == true,
                applied ? true : requested == false || reason is not null ? false : null, reason,
                s.ChannelLayout == CaptureChannelLayout.LeftMicrophoneRightComputer, locked, doc?.MicrophoneFilterSafetyReason is not null);
        }
        var changed = filters.Where(pair => previous.GetValueOrDefault(pair.Key) != pair.Value).ToArray();
        if (!reviewOnly && changed.Length > 0)
        {
            using var db = SqliteDatabase.Open(paths.DatabasePath);
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS microphone_filter(recording_id TEXT PRIMARY KEY REFERENCES recordings(id) ON DELETE CASCADE, requested INTEGER, applied INTEGER, reason TEXT);
                CREATE VIEW IF NOT EXISTS microphone_filter_counts AS SELECT requested, applied, reason, count(*) AS recordings FROM microphone_filter GROUP BY requested, applied, reason;
                """;
            cmd.ExecuteNonQuery();
            cmd.CommandText = """
                INSERT INTO microphone_filter SELECT id,$requested,$applied,$reason FROM recordings WHERE id=$id
                ON CONFLICT(recording_id) DO UPDATE SET requested=excluded.requested, applied=excluded.applied, reason=excluded.reason;
                """;
            foreach (var (id, state) in changed)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$id", id.ToString());
                cmd.Parameters.AddWithValue("$requested", (object?)state.Requested ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$applied", (object?)state.Applied ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$reason", (object?)state.Reason ?? DBNull.Value);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        return filters;
    }
}
