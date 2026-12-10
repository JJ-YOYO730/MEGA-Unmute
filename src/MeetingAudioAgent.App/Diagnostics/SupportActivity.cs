using System.Globalization;
using System.IO;
using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.App.Diagnostics;

internal static partial class SupportActivity
{
    private const int StatusLimit = 5_000;
    private const int HistoryLimit = 100;

    internal static object Capture(AppPaths paths, SupportExportIds ids, DateTimeOffset capturedAtUtc, CancellationToken ct) => new
    {
        capturedAtUtc,
        statusSampleLimit = StatusLimit,
        historyLimit = HistoryLimit,
        transcription = ReadDatabase(paths.DatabasePath, paths.DataRoot, connection => ReadTranscription(connection, paths, ids, ct), ct),
        minutes = ReadDatabase(paths.MeetingsDatabasePath, paths.DataRoot, connection => ReadMinutes(connection, ids, ct), ct),
        textRequests = ReadDatabase(Path.Combine(paths.DataRoot, "api-usage.db"), paths.DataRoot,
            connection => ReadTextRequests(connection, ids, ct), ct),
        capture = SupportCapture.Read(paths, ids, ct),
        archives = ReadMinutesArchiveIndex(paths, ids, ct),
        connectionChecks = new
        {
            speech = ReadConnectionCheck(paths.DataRoot, "speech-connection.json", ct),
            text = ReadConnectionCheck(paths.DataRoot, "text-connection.json", ct)
        },
        stores = new
        {
            transcription = SupportFileProbe.Read(paths.DatabasePath, paths.DataRoot),
            meetings = SupportFileProbe.Read(paths.MeetingsDatabasePath, paths.DataRoot),
            speechProfiles = SupportFileProbe.Read(paths.VoicesDatabasePath, paths.DataRoot)
        }
    };

    private static object ReadConnectionCheck(string root, string name, CancellationToken ct)
    {
        const int maximumBytes = 4_096;
        ct.ThrowIfCancellationRequested();
        var path = Path.Combine(root, name);
        var file = SupportFileProbe.Read(path, root);
        if (file.State != "Present") return new { availability = file.State };
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            if (length > maximumBytes) return new { availability = "TooLarge" };
            var data = new byte[(int)length];
            stream.ReadExactly(data);
            using var json = JsonDocument.Parse(data);
            var record = json.RootElement;
            if (record.ValueKind != JsonValueKind.Object || !record.TryGetProperty("Connected", out var connected)
                || connected.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return new { availability = "Invalid" };
            var lastSuccess = record.TryGetProperty("LastSuccess", out var success) && success.ValueKind == JsonValueKind.String
                && success.TryGetDateTimeOffset(out var timestamp) ? (DateTimeOffset?)timestamp.ToUniversalTime() : null;
            return new
            {
                availability = "Available",
                lastSavedResult = connected.GetBoolean() ? "Connected" : "Failed",
                lastSuccessUtc = lastSuccess,
                fileModifiedUtc = file.LastModifiedUtc
            };
        }
        catch (JsonException) { return new { availability = "Invalid" }; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return new { availability = "Unavailable" }; }
    }

    private static object ReadDatabase<T>(string path, string allowedRoot, Func<SqliteConnection, T> read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var evidence = SupportFileProbe.Read(path, allowedRoot);
        if (evidence.State != "Present") return new { availability = evidence.State };
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            var state = SupportFileProbe.Read(path + suffix, allowedRoot).State;
            if (state is not ("Present" or "Missing")) return new { availability = state, sidecar = suffix[1..] };
        }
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
            return new { availability = error.SqliteErrorCode is 5 or 6 ? "Busy" : "Unavailable", sqliteCode = error.SqliteErrorCode,
                sqliteExtendedCode = error.SqliteExtendedErrorCode };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new { availability = "Unavailable" };
        }
    }

    // Table names are fixed at the call sites above.
    private static object ReadStates<T>(SqliteConnection connection, string table, CancellationToken ct = default) where T : struct, Enum
    {
        var states = ReadRows(connection, $"""
            SELECT json_extract(payload, '$.State')
            FROM (SELECT payload FROM {table} ORDER BY rowid DESC LIMIT $limit)
            WHERE json_valid(payload)
            """, StatusLimit, row => ReadEnum<T>(row, 0), ct);
        return states.GroupBy(state => state).ToDictionary(group => group.Key, group => group.Count());
    }

    private static List<T> ReadRows<T>(SqliteConnection connection, string sql, int limit, Func<SqliteDataReader, T> project, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        var result = new List<T>();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            result.Add(project(reader));
        }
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
