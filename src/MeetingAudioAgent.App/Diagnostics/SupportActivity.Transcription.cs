using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.App.Diagnostics;

internal static partial class SupportActivity
{
    private static object ReadTranscription(SqliteConnection connection, AppPaths paths, SupportExportIds ids, CancellationToken ct)
    {
        var recordingColumns = TranscriptionColumns(connection, "recordings", ct);
        var chunkColumns = TranscriptionColumns(connection, "chunks", ct);
        var attemptColumns = TranscriptionColumns(connection, "attempts", ct);
        var sourceColumns = TranscriptionColumns(connection, "sources", ct);
        return new
        {
            recordingStates = recordingColumns.Contains("payload")
                ? ReadStates<RecordingState>(connection, "recordings", ct) : new Dictionary<string, int>(),
            chunkStates = chunkColumns.Contains("payload")
                ? ReadStates<ChunkState>(connection, "chunks", ct) : new Dictionary<string, int>(),
            recordings = ReadDiagnosticRecordings(connection, recordingColumns, paths, ids, ct),
            chunks = ReadDiagnosticChunks(connection, chunkColumns, paths, ids, ct),
            attempts = ReadDiagnosticAttempts(connection, attemptColumns, chunkColumns, paths, ids, ct),
            issues = ReadDiagnosticChunks(connection, chunkColumns, paths, ids, ct, issuesOnly: true),
            sources = ReadDiagnosticSources(connection, sourceColumns, ids, ct),
            coverage = new
            {
                recordings = TranscriptionCoverage(connection, "recordings", recordingColumns, ct, includesStatuses: true),
                chunks = TranscriptionCoverage(connection, "chunks", chunkColumns, ct, includesStatuses: true),
                attempts = TranscriptionCoverage(connection, "attempts", attemptColumns, ct),
                sources = TranscriptionCoverage(connection, "sources", sourceColumns, ct)
            }
        };
    }

    private static IReadOnlyList<object> ReadDiagnosticRecordings(SqliteConnection connection, HashSet<string> columns,
        AppPaths paths, SupportExportIds ids, CancellationToken ct)
    {
        if (!columns.Contains("payload")) return [];
        return ReadRows<object>(connection, $"""
            SELECT COALESCE(entity_id, json_extract(payload, '$.Id')),
                   json_extract(payload, '$.State'), json_extract(payload, '$.CreatedAt'),
                   json_extract(payload, '$.DurationMs'), json_extract(payload, '$.AudioRetiredAtUtc'),
                   json_extract(payload, '$.Capture.StartedAt'), json_extract(payload, '$.Capture.EndedAt'),
                   json_extract(payload, '$.Capture.Interrupted'), json_extract(payload, '$.PreparationStartedAtUtc'),
                   json_extract(payload, '$.RequiresUserConfirmation'), json_extract(payload, '$.AutoEligible'),
                   json_extract(payload, '$.ChannelLayout'), json_extract(payload, '$.CombinedRecordingId'),
                   json_array_length(payload, '$.SegmentRecordingIds'),
                   json_extract(payload, '$.SnapshotPath'), json_extract(payload, '$.Error')
            FROM (
                SELECT {TranscriptionColumn(columns, "id")} AS entity_id, payload
                FROM recordings ORDER BY rowid DESC LIMIT $limit
            )
            WHERE json_valid(payload)
            """, HistoryLimit, row =>
            {
                var captureStartedUtc = ReadUtc(row, 5);
                var captureEndedUtc = ReadUtc(row, 6);
                var captureRecorded = captureStartedUtc.HasValue || captureEndedUtc.HasValue;
                return new
                {
                    recordingId = ids.For("recording", row.GetValue(0)),
                    captureId = captureRecorded ? ids.For("capture", row.GetValue(0)) : null,
                    state = ReadEnum<RecordingState>(row, 1),
                    createdUtc = ReadUtc(row, 2),
                    durationMs = ReadTranscriptionNumber(row, 3),
                    audioRetiredUtc = ReadUtc(row, 4),
                    sourceKind = captureRecorded ? "Captured" : "Unspecified",
                    captureStartedUtc,
                    captureEndedUtc,
                    captureInterrupted = ReadTranscriptionFlag(row, 7),
                    preparationStartedUtc = ReadUtc(row, 8),
                    requiresUserConfirmation = ReadTranscriptionFlag(row, 9),
                    autoEligible = ReadTranscriptionFlag(row, 10),
                    channelLayout = ReadEnum<CaptureChannelLayout>(row, 11),
                    combinedRecordingId = ids.For("recording", row.GetValue(12)),
                    segmentCount = ReadTranscriptionNumber(row, 13),
                    snapshot = SupportFileProbe.Read(row.GetValue(14) as string, paths.CacheDirectory),
                    failure = ClassifyTranscriptionFailure(row.GetValue(15))
                };
            }, ct);
    }

    private sealed record ChunkEvidence(string? recordingId, string? chunkId, long? ordinal, string state, long? startMs,
        long? durationMs, string channel, string? sourceRecordingId, DateTimeOffset? nextAttemptUtc, long? automaticRetryCount,
        bool manualRetryRequested, bool uncertainResultKept, long? userRetryRevision, string? failure, SupportFileEvidence cachedAudio);

    private static IReadOnlyList<ChunkEvidence> ReadDiagnosticChunks(SqliteConnection connection, HashSet<string> columns,
        AppPaths paths, SupportExportIds ids, CancellationToken ct, bool issuesOnly = false)
    {
        if (!columns.Contains("payload")) return [];
        var scanLimit = issuesOnly ? StatusLimit : HistoryLimit;
        var filter = issuesOnly ? $"""
            CASE WHEN json_valid(payload) THEN
                json_extract(payload, '$.State') IN ({(int)ChunkState.Failed}, {(int)ChunkState.ConfigurationError},
                    {(int)ChunkState.Uncertain}, {(int)ChunkState.SourceChanged})
                OR (json_extract(payload, '$.State') = {(int)ChunkState.Pending} AND
                    (json_extract(payload, '$.NextAttemptAtUtc') IS NOT NULL OR json_extract(payload, '$.ManualRetryRequested') = 1))
                ELSE 0 END
            """ : "json_valid(payload)";
        return ReadRows(connection, $"""
            SELECT COALESCE(entity_id, json_extract(payload, '$.Id')),
                   COALESCE(owner, json_extract(payload, '$.RecordingId')),
                   COALESCE(ordinal, json_extract(payload, '$.Index')),
                   json_extract(payload, '$.State'), json_extract(payload, '$.StartSample'),
                   json_extract(payload, '$.SampleCount'), json_extract(payload, '$.SampleRate'),
                   json_extract(payload, '$.Channel'), json_extract(payload, '$.SourceRecordingId'),
                   json_extract(payload, '$.NextAttemptAtUtc'), json_extract(payload, '$.AutomaticRetryCount'),
                   json_extract(payload, '$.ManualRetryRequested'), json_extract(payload, '$.UncertainResultKept'),
                   json_extract(payload, '$.UserRetryRevision'), json_extract(payload, '$.Error'),
                   json_extract(payload, '$.WavPath')
            FROM (
                SELECT {TranscriptionColumn(columns, "id")} AS entity_id, {TranscriptionColumn(columns, "recording_id")} AS owner,
                       {TranscriptionColumn(columns, "ordinal")} AS ordinal, payload
                FROM chunks ORDER BY rowid DESC LIMIT {scanLimit}
            )
            WHERE {filter}
            LIMIT $limit
            """, HistoryLimit, row => new ChunkEvidence(
                ids.For("recording", row.GetValue(1)), ids.For("chunk", row.GetValue(0)), ReadTranscriptionNumber(row, 2),
                ReadEnum<ChunkState>(row, 3), ReadSampleTime(row, 4, 6), ReadSampleTime(row, 5, 6),
                row.IsDBNull(7) ? nameof(AudioChannel.Mixed) : ReadEnum<AudioChannel>(row, 7),
                ids.For("recording", row.GetValue(8)), ReadUtc(row, 9),
                ReadTranscriptionNumber(row, 10) ?? 0, ReadTranscriptionFlag(row, 11) ?? false, ReadTranscriptionFlag(row, 12) ?? false,
                ReadTranscriptionNumber(row, 13) ?? 0, ClassifyTranscriptionFailure(row.GetValue(14)),
                SupportFileProbe.Read(row.GetValue(15) as string, paths.CacheDirectory)), ct);
    }

    private static IReadOnlyList<object> ReadDiagnosticAttempts(SqliteConnection connection, HashSet<string> columns,
        HashSet<string> chunkColumns, AppPaths paths, SupportExportIds ids, CancellationToken ct)
    {
        if (!columns.Contains("payload")) return [];
        var canJoinChunk = chunkColumns.Contains("id") && chunkColumns.Contains("payload");
        var recordingId = canJoinChunk
            ? ChunkOwnerExpression(chunkColumns, "recording_id", "RecordingId") : "NULL";
        var ordinal = canJoinChunk ? ChunkOwnerExpression(chunkColumns, "ordinal", "Index") : "NULL";
        var chunkJoin = canJoinChunk ? "LEFT JOIN chunks c ON c.id = a.resolved_chunk_id" : "";
        return ReadRows<object>(connection, $"""
            WITH recent AS (
                SELECT {TranscriptionColumn(columns, "id")} AS entity_id,
                       {TranscriptionColumn(columns, "chunk_id")} AS owner,
                       {TranscriptionColumn(columns, "number")} AS attempt_number, payload
                FROM attempts ORDER BY rowid DESC LIMIT $limit
            ), valid AS (
                SELECT *, CASE WHEN json_valid(payload) THEN COALESCE(owner, json_extract(payload, '$.ChunkId')) END AS resolved_chunk_id
                FROM recent WHERE json_valid(payload)
            )
            SELECT COALESCE(a.entity_id, json_extract(a.payload, '$.Id')), a.resolved_chunk_id,
                   COALESCE(a.attempt_number, json_extract(a.payload, '$.Number')), {recordingId}, {ordinal},
                   json_extract(a.payload, '$.StartedAt'), json_extract(a.payload, '$.EndedAt'),
                   json_extract(a.payload, '$.State'), json_extract(a.payload, '$.HttpStatus'),
                   json_extract(a.payload, '$.RequestId'), json_extract(a.payload, '$.RawResponsePath'),
                   json_extract(a.payload, '$.RawResponseHash'), json_extract(a.payload, '$.ParserVersion'),
                   json_extract(a.payload, '$.ResponseRedacted'), json_extract(a.payload, '$.Error')
            FROM valid a {chunkJoin}
            """, HistoryLimit, row =>
            {
                var startedUtc = ReadUtc(row, 5);
                var endedUtc = ReadUtc(row, 6);
                var httpStatus = ReadHttpStatus(row, 8);
                var rawResponsePath = row.GetValue(10) as string;
                return new
                {
                    attemptId = ids.For("attempt", row.GetValue(0)),
                    chunkId = ids.For("chunk", row.GetValue(1)),
                    attemptNumber = ReadTranscriptionNumber(row, 2),
                    recordingId = ids.For("recording", row.GetValue(3)),
                    ordinal = ReadTranscriptionNumber(row, 4),
                    startedUtc,
                    endedUtc,
                    elapsedMs = startedUtc is { } started && endedUtc is { } ended && ended >= started
                        ? (long?)(ended - started).TotalMilliseconds : null,
                    state = ReadEnum<AttemptState>(row, 7),
                    httpStatus,
                    httpStatusEvidence = httpStatus.HasValue ? "Recorded" : "NotRecorded",
                    requestIdRecorded = row.GetValue(9) is string { Length: > 0 },
                    responseBody = SupportFileProbe.Read(rawResponsePath, paths.ResponsesDirectory),
                    responseMetadata = SupportFileProbe.Read(string.IsNullOrWhiteSpace(rawResponsePath) ? null
                        : rawResponsePath + ".meta.json", paths.ResponsesDirectory),
                    responseHashRecorded = row.GetValue(11) is string { Length: > 0 },
                    parserVersionRecorded = row.GetValue(12) is string { Length: > 0 },
                    responseRedacted = ReadTranscriptionFlag(row, 13),
                    failure = ClassifyTranscriptionFailure(row.GetValue(14))
                };
            }, ct);
    }

    private static IReadOnlyList<object> ReadDiagnosticSources(SqliteConnection connection, HashSet<string> columns,
        SupportExportIds ids, CancellationToken ct)
    {
        if (!columns.Contains("payload")) return [];
        return ReadRows<object>(connection, $"""
            SELECT COALESCE(entity_id, json_extract(payload, '$.Id')), owner, json_extract(payload, '$.Length'),
                   json_extract(payload, '$.LastWriteUtc'), json_extract(payload, '$.CapturedByUnmute'),
                   json_extract(payload, '$.ImportedContentAlias'), json_extract(payload, '$.FileIdentity'),
                   json_extract(payload, '$.Sha256')
            FROM (
                SELECT {TranscriptionColumn(columns, "id")} AS entity_id, {TranscriptionColumn(columns, "recording_id")} AS owner, payload
                FROM sources ORDER BY rowid DESC LIMIT $limit
            )
            WHERE json_valid(payload)
            """, HistoryLimit, row =>
            {
                var fileIdentity = row.GetValue(6) as string;
                var captured = ReadTranscriptionFlag(row, 4) == true;
                return new
                {
                    sourceId = ids.For("source", row.GetValue(0)),
                    captureId = captured ? ids.For("capture", row.GetValue(0)) : null,
                    recordingId = ids.For("recording", row.GetValue(1)),
                    sourceKind = captured ? "Captured" : "ExternalAudio",
                    importedContentAlias = ReadTranscriptionFlag(row, 5) == true,
                    indexedBytes = ReadTranscriptionNumber(row, 2),
                    indexedLastModifiedUtc = ReadUtc(row, 3),
                    indexedFileState = fileIdentity switch
                    {
                        "unreadable" => "Unreadable",
                        { Length: > 0 } => "Indexed",
                        _ => "NotRecorded"
                    },
                    checksumRecorded = row.GetValue(7) is string { Length: > 0 }
                };
            }, ct);
    }

    private static string ChunkOwnerExpression(HashSet<string> columns, string column, string jsonProperty) =>
        $"COALESCE({TranscriptionColumn(columns, column, "c.")}, CASE WHEN json_valid(c.payload) THEN json_extract(c.payload, '$.{jsonProperty}') END)";

    // Every table and column name comes from fixed strings at the call sites.
    private static HashSet<string> TranscriptionColumns(SqliteConnection connection, string table, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table})";
        using var reader = command.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) columns.Add(reader.GetString(1));
        return columns;
    }

    private static string TranscriptionColumn(HashSet<string> columns, string column, string prefix = "") =>
        columns.Contains(column) ? prefix + column : "NULL";

    private static object TranscriptionCoverage(SqliteConnection connection, string table, HashSet<string> columns,
        CancellationToken ct, bool includesStatuses = false)
    {
        if (!columns.Contains("payload")) return new { availability = columns.Count == 0 ? "Missing" : "Unsupported" };
        var statusCoverage = includesStatuses
            ? $"EXISTS(SELECT 1 FROM {table} ORDER BY rowid DESC LIMIT 1 OFFSET {StatusLimit})" : "NULL";
        var coverage = ReadRows(connection, $"""
            SELECT EXISTS(SELECT 1 FROM {table} ORDER BY rowid DESC LIMIT 1 OFFSET $limit),
                   (SELECT COUNT(*) FROM (SELECT payload FROM {table} ORDER BY rowid DESC LIMIT $limit)
                    WHERE COALESCE(json_valid(payload), 0) = 0), {statusCoverage}
            """, HistoryLimit, row => new
            {
                availability = "Available",
                historyTruncated = row.GetInt64(0) != 0,
                invalidPayloadsInHistory = row.GetInt64(1),
                statusSampleTruncated = row.IsDBNull(2) ? (bool?)null : row.GetInt64(2) != 0
            }, ct);
        return coverage.Single();
    }

    private static long? ReadTranscriptionNumber(SqliteDataReader row, int index) =>
        row.GetValue(index) is long number and >= 0 ? number : null;

    private static bool? ReadTranscriptionFlag(SqliteDataReader row, int index) => row.GetValue(index) switch
    {
        0L => false,
        1L => true,
        _ => null
    };

    private static long? ReadSampleTime(SqliteDataReader row, int samplesIndex, int sampleRateIndex) =>
        ReadTranscriptionNumber(row, samplesIndex) is long samples && samples <= long.MaxValue / 1000 &&
        ReadTranscriptionNumber(row, sampleRateIndex) is long rate && rate > 0 && rate <= int.MaxValue
            ? samples * 1000 / rate
            : null;

    private static string? ClassifyTranscriptionFailure(object value) => value switch
    {
        "文件存在写占用或无法读取" => "SourceUnreadable",
        "文件为空" => "SourceEmpty",
        "等待与当前文件版本绑定的完成确认" => "WaitingForSourceConfirmation",
        "等待文件连续稳定" => "WaitingForSourceStability",
        "源文件版本已变更或为空" => "SourceChangedOrEmpty",
        "复制期间源文件发生变化" or "已发送版本的源文件已变更；新版本需要重新确认并入队" => "SourceChanged",
        "尚未建立源文件快照" => "SnapshotUnavailable",
        "音频无有效样本" or "无有效 PCM 样本" or "PCM 样本无效或为空" => "NoAudioSamples",
        "原始录音无法分离为麦克风和电脑双声道。" => "InvalidChannelLayout",
        "自定义 FFmpeg 路径无效。请修正此路径，或清除自定义路径以使用内置音频组件。" => "InvalidFfmpegPath",
        "内置音频组件 FFmpeg 缺失。请重新完整解压便携包或重新安装 Unmute。" => "FfmpegMissing",
        "无法启动音频组件。" or "FFmpeg 未能启动" => "FfmpegStartFailure",
        "响应未完整保存，结果不确定；可能已产生费用" or "重启时无完整响应；可能已产生费用，需人工决定是否重发"
            => "ResponseIncomplete",
        "结果不确定：可能已产生费用" => "UncertainResult",
        string message when message.StartsWith("FFmpeg 转换失败：", StringComparison.Ordinal) => "FfmpegConversionFailure",
        string message when message.StartsWith("服务并发限流", StringComparison.Ordinal) => "ProviderConcurrencyLimit",
        string message when message.StartsWith("服务频率限流", StringComparison.Ordinal) => "ProviderRateLimit",
        string message when message.StartsWith("服务暂不可用", StringComparison.Ordinal) => "ProviderUnavailable",
        string message when message.StartsWith("HTTP ", StringComparison.Ordinal) => "HttpError",
        _ => ClassifySpeechFailure(value)
    };
}
