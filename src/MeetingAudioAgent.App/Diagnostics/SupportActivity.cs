using System.Globalization;
using System.IO;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.App.Diagnostics;

internal static class SupportActivity
{
    private const int StatusLimit = 5_000;
    private const int HistoryLimit = 100;

    internal static object Capture(AppPaths paths) => new
    {
        statusSampleLimit = StatusLimit,
        historyLimit = HistoryLimit,
        transcription = ReadDatabase(paths.DatabasePath, connection => new
        {
            recordingStates = ReadStates<RecordingState>(connection, "recordings"),
            chunkStates = ReadStates<ChunkState>(connection, "chunks"),
            attempts = ReadRows(connection, """
                SELECT json_extract(payload, '$.StartedAt'), json_extract(payload, '$.EndedAt'),
                       json_extract(payload, '$.State'), json_extract(payload, '$.HttpStatus'),
                       json_extract(payload, '$.Error')
                FROM (SELECT payload FROM attempts ORDER BY rowid DESC LIMIT $limit)
                WHERE json_valid(payload)
                """, HistoryLimit, row => new
                {
                    startedUtc = ReadUtc(row, 0),
                    endedUtc = ReadUtc(row, 1),
                    state = ReadEnum<AttemptState>(row, 2),
                    httpStatus = ReadHttpStatus(row, 3),
                    failure = ClassifySpeechFailure(row.GetValue(4))
                }),
            issues = ReadRows(connection, """
                SELECT json_extract(payload, '$.State'), json_extract(payload, '$.Error')
                FROM (SELECT payload FROM chunks ORDER BY rowid DESC LIMIT $limit)
                WHERE CASE WHEN json_valid(payload)
                    THEN json_extract(payload, '$.State') IN (4, 5, 6, 7)
                    ELSE 0 END
                """, HistoryLimit, row => new
                {
                    state = ReadEnum<ChunkState>(row, 0),
                    failure = ClassifySpeechFailure(row.GetValue(1))
                })
        }),
        minutes = ReadDatabase(paths.MeetingsDatabasePath, connection =>
            ReadRows(connection, """
                SELECT kind, state, json_extract(payload, '$.CreatedAtUtc'), json_extract(payload, '$.StageStartedAtUtc')
                FROM (SELECT kind, state, payload FROM jobs ORDER BY rowid DESC LIMIT $limit)
                WHERE json_valid(payload)
                """, HistoryLimit, row => new
                {
                    kind = row.GetValue(0) switch { 0L => "Meeting", 1L => "Day", 2L => "MeetingSegment", _ => "Unknown" },
                    state = ReadEnum<MinutesJobState>(row, 1),
                    createdUtc = ReadUtc(row, 2),
                    stageStartedUtc = ReadUtc(row, 3)
                })),
        textRequests = ReadDatabase(Path.Combine(paths.DataRoot, "api-usage.db"), connection =>
            ReadRows(connection, """
                SELECT purpose, started_utc, elapsed_ms, http_status, outcome
                FROM text_requests ORDER BY id DESC LIMIT $limit
                """, HistoryLimit, row => new
                {
                    purpose = ReadEnum<TextUsagePurpose>(row, 0),
                    startedUtc = ReadUtc(row, 1),
                    elapsedMs = row.GetValue(2) is long elapsed and >= 0 ? (long?)elapsed : null,
                    httpStatus = ReadHttpStatus(row, 3),
                    outcome = ReadEnum<ApiRequestOutcome>(row, 4)
                }))
    };

    private static object ReadDatabase<T>(string path, Func<SqliteConnection, T> read)
    {
        if (!File.Exists(path)) return new { availability = "Missing" };
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            connection.Open();
            return new { availability = "Available", data = read(connection) };
        }
        catch (SqliteException error)
        {
            return new { availability = error.SqliteErrorCode is 5 or 6 ? "Busy" : "Unavailable", sqliteCode = error.SqliteErrorCode };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new { availability = "Unavailable" };
        }
    }

    // Table names are fixed at the call sites above.
    private static object ReadStates<T>(SqliteConnection connection, string table) where T : struct, Enum
    {
        var states = ReadRows(connection, $"""
            SELECT json_extract(payload, '$.State')
            FROM (SELECT payload FROM {table} ORDER BY rowid DESC LIMIT $limit)
            WHERE json_valid(payload)
            """, StatusLimit, row => ReadEnum<T>(row, 0));
        return states.GroupBy(state => state).ToDictionary(group => group.Key, group => group.Count());
    }

    private static List<T> ReadRows<T>(SqliteConnection connection, string sql, int limit, Func<SqliteDataReader, T> project)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        var result = new List<T>();
        while (reader.Read()) result.Add(project(reader));
        return result;
    }

    private static string ReadEnum<T>(SqliteDataReader row, int index) where T : struct, Enum =>
        row.GetValue(index) is long number and >= int.MinValue and <= int.MaxValue
            ? Enum.GetName(typeof(T), (int)number) ?? "Unknown"
            : "Unknown";

    private static DateTimeOffset? ReadUtc(SqliteDataReader row, int index) =>
        row.GetValue(index) is string { Length: >= 20 and <= 40 } value &&
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time.ToUniversalTime()
            : null;

    private static int? ReadHttpStatus(SqliteDataReader row, int index) =>
        row.GetValue(index) is long status and >= 100 and <= 599 ? (int)status : null;

    private static string? ClassifySpeechFailure(object value) => value is not string { Length: > 0 } message ? null : message switch
    {
        "请配置有效的 HTTPS ASR 终端" => "InvalidEndpoint",
        "尚未设置个人 API key" => "MissingCredential",
        "网络不可用，等待重试" => "NetworkRetry",
        "源文件版本已变更；已有请求及结果保留" => "SourceChanged",
        _ when message.StartsWith("解析失败，原始响应已保留：", StringComparison.Ordinal) => "ParseFailure",
        _ when message.StartsWith("未取得已保存响应：", StringComparison.Ordinal) => "ResponseNotSaved",
        _ => "Other"
    };
}
