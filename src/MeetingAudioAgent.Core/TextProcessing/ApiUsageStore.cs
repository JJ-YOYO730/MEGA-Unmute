using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.TextProcessing;

public sealed record ApiUsageSummary(long? InputTokens, long? OutputTokens, long? TotalTokens, int Responses, int ReportedResponses);
public sealed record ApiUsageReport(ApiUsageSummary Speech, IReadOnlyDictionary<TextUsagePurpose, ApiUsageSummary> Text,
    bool TextWriteFailed)
{
    public int SummaryOnlyTextResponses { get; init; }
}

public enum ApiRequestOutcome { Response, Rejected, Uncertain, InProgress }
public sealed record ApiUsageRequest(DateTimeOffset StartedUtc, TimeSpan? Elapsed, TextUsagePurpose? Purpose, string Target,
    string? Model, string? Step, Guid? JobId, int? HttpStatus, ApiRequestOutcome Outcome,
    long? InputTokens, long? OutputTokens, long? TotalTokens, long? CachedTokens, long? ReasoningTokens)
{
    public Guid? RecordingId { get; init; }
}

/// <summary>Keeps token accounting and local request context without saving provider credentials or message content.</summary>
public sealed class ApiUsageStore(AppPaths paths)
{
    private readonly object gate = new();
    private string Database => Path.Combine(paths.DataRoot, "api-usage.db");
    private bool schemaReady;
    private bool textWriteFailed;

    internal void RecordText(TextUsagePurpose purpose, TextUsageContext? context, string? model, DateTimeOffset startedUtc,
        TimeSpan elapsed, int? httpStatus, ApiRequestOutcome outcome, string? response)
    {
        var tokens = ReadTokens(response, textResponse: true);
        var counted = tokens.HasData || (outcome == ApiRequestOutcome.Response && httpStatus is >= 200 and < 300);
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(paths.DataRoot);
                using var connection = Open(Database, SqliteOpenMode.ReadWriteCreate);
                using var write = connection.CreateCommand();
                if (!schemaReady)
                {
                    write.CommandText = """
                        CREATE TABLE IF NOT EXISTS text_usage (
                            purpose INTEGER PRIMARY KEY, responses INTEGER NOT NULL, reported INTEGER NOT NULL,
                            input_tokens INTEGER, output_tokens INTEGER, total_tokens INTEGER
                        );
                        CREATE TABLE IF NOT EXISTS text_requests (
                            id INTEGER PRIMARY KEY, purpose INTEGER NOT NULL, job_id TEXT, target TEXT, step TEXT, model TEXT,
                            started_utc TEXT NOT NULL, elapsed_ms INTEGER NOT NULL, http_status INTEGER, outcome INTEGER NOT NULL,
                            input_tokens INTEGER, output_tokens INTEGER, total_tokens INTEGER, cached_tokens INTEGER, reasoning_tokens INTEGER,
                            counted INTEGER NOT NULL
                        );
                        """;
                    write.ExecuteNonQuery();
                    schemaReady = true;
                }
                using var transaction = connection.BeginTransaction();
                write.Transaction = transaction;
                write.CommandText = """
                    INSERT INTO text_requests (purpose,job_id,target,step,model,started_utc,elapsed_ms,http_status,outcome,
                        input_tokens,output_tokens,total_tokens,cached_tokens,reasoning_tokens,counted)
                    VALUES ($purpose,$job,$target,$step,$model,$at,$elapsed,$status,$outcome,$input,$output,$total,$cached,$reasoning,$counted);
                    """;
                void AddParameter(string name, object? value) => write.Parameters.AddWithValue(name, value ?? DBNull.Value);
                AddParameter("$purpose", (int)purpose); AddParameter("$job", context?.JobId.ToString());
                AddParameter("$target", context?.Target); AddParameter("$step", context?.StepKey); AddParameter("$model", model);
                AddParameter("$at", startedUtc.ToUniversalTime().ToString("O")); AddParameter("$elapsed", (long)elapsed.TotalMilliseconds);
                AddParameter("$status", httpStatus); AddParameter("$outcome", (int)outcome); AddParameter("$counted", counted ? 1 : 0);
                AddParameter("$input", tokens.Input); AddParameter("$output", tokens.Output); AddParameter("$total", tokens.Total);
                AddParameter("$cached", tokens.Cached); AddParameter("$reasoning", tokens.Reasoning);
                write.ExecuteNonQuery();
                if (counted)
                {
                    write.Parameters.Clear();
                    write.CommandText = """
                        INSERT INTO text_usage VALUES ($purpose, 1, $reported, $input, $output, $total)
                        ON CONFLICT(purpose) DO UPDATE SET
                            responses = text_usage.responses + 1, reported = text_usage.reported + excluded.reported,
                            input_tokens = COALESCE(text_usage.input_tokens + excluded.input_tokens, text_usage.input_tokens, excluded.input_tokens),
                            output_tokens = COALESCE(text_usage.output_tokens + excluded.output_tokens, text_usage.output_tokens, excluded.output_tokens),
                            total_tokens = COALESCE(text_usage.total_tokens + excluded.total_tokens, text_usage.total_tokens, excluded.total_tokens);
                        """;
                    AddParameter("$purpose", (int)purpose); AddParameter("$reported", tokens.HasData ? 1 : 0);
                    AddParameter("$input", tokens.Input); AddParameter("$output", tokens.Output); AddParameter("$total", tokens.Total);
                    write.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                textWriteFailed = true;
            }
        }
    }

    public ApiUsageReport GetReport()
    {
        var speech = new ApiUsageSummary(null, null, null, 0, 0);
        if (File.Exists(paths.DatabasePath))
        {
            foreach (var attempt in new SqliteRepository(paths).GetAttempts())
            {
                var tokens = ReadTokens(attempt.UsageJson, textResponse: false);
                speech = CountSpeech(speech, attempt.HttpStatus, tokens);
            }
        }
        return ReadReport(speech);
    }

    private static ApiUsageSummary CountSpeech(ApiUsageSummary speech, int? status, TokenCounts tokens) =>
        status is not (>= 200 and < 300) && !tokens.HasData ? speech : new(
            Add(speech.InputTokens, tokens.Input), Add(speech.OutputTokens, tokens.Output), Add(speech.TotalTokens, tokens.Total),
            speech.Responses + 1, speech.ReportedResponses + (tokens.HasData ? 1 : 0));

    private ApiUsageReport ReadReport(ApiUsageSummary speech)
    {
        var textUsage = new Dictionary<TextUsagePurpose, ApiUsageSummary>();
        var documentedTextResponses = 0;
        lock (gate)
        {
            if (File.Exists(Database))
            {
                using var connection = Open(Database, SqliteOpenMode.ReadOnly);
                using var read = connection.CreateCommand();
                if (HasTable(connection, "text_usage"))
                {
                    read.CommandText = "SELECT purpose, responses, reported, input_tokens, output_tokens, total_tokens FROM text_usage";
                    using var reader = read.ExecuteReader();
                    while (reader.Read())
                    {
                        long? TokenSum(int column) => reader.IsDBNull(column) ? null : reader.GetInt64(column);
                        textUsage.Add((TextUsagePurpose)reader.GetInt32(0),
                            new(TokenSum(3), TokenSum(4), TokenSum(5), reader.GetInt32(1), reader.GetInt32(2)));
                    }
                }
                if (HasTable(connection, "text_requests"))
                {
                    read.CommandText = "SELECT count(*) FROM text_requests WHERE counted=1";
                    documentedTextResponses = Convert.ToInt32(read.ExecuteScalar());
                }
            }
            return new(speech, textUsage, textWriteFailed)
                { SummaryOnlyTextResponses = Math.Max(0, textUsage.Values.Sum(usage => usage.Responses) - documentedTextResponses) };
        }
    }

    // The usage window needs both views. Decode speech payloads once and keep both views on the same request set.
    public (ApiUsageReport Summary, IReadOnlyList<ApiUsageRequest> History) GetSnapshot()
    {
        var requests = ReadHistory(includeReport: true, out var summary);
        return (summary!, requests);
    }

    public IReadOnlyList<ApiUsageRequest> GetRequestHistory() => ReadHistory(includeReport: false, out _);

    private IReadOnlyList<ApiUsageRequest> ReadHistory(bool includeReport, out ApiUsageReport? summary)
    {
        var speech = new ApiUsageSummary(null, null, null, 0, 0);
        var result = new List<ApiUsageRequest>();
        var recordings = new Dictionary<Guid, Recording>();
        if (File.Exists(paths.DatabasePath))
        {
            recordings = new SqliteRepository(paths).GetRecordings().ToDictionary(recording => recording.Id);
            using var connection = Open(paths.DatabasePath, SqliteOpenMode.ReadOnly);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT a.payload,c.recording_id,c.ordinal FROM attempts a JOIN chunks c ON c.id=a.chunk_id";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var attempt = JsonSerializer.Deserialize<Attempt>(reader.GetString(0))!;
                var recordingId = Guid.Parse(reader.GetString(1));
                var recording = recordings.GetValueOrDefault(recordingId);
                var tokens = ReadTokens(attempt.UsageJson, textResponse: false);
                if (includeReport) speech = CountSpeech(speech, attempt.HttpStatus, tokens);
                var outcome = attempt.State switch
                {
                    AttemptState.ResponseSaved or AttemptState.Completed => ApiRequestOutcome.Response,
                    AttemptState.Failed => ApiRequestOutcome.Rejected,
                    AttemptState.Uncertain => ApiRequestOutcome.Uncertain,
                    _ => ApiRequestOutcome.InProgress
                };
                var elapsed = attempt.EndedAt is { } end && end >= attempt.StartedAt ? end - attempt.StartedAt : (TimeSpan?)null;
                result.Add(new(attempt.StartedAt, elapsed, null, recording?.Name ?? "录音", ConfiguredAsrModel(recording),
                    $"第 {reader.GetInt32(2) + 1} 片 · 第 {attempt.Number} 次", null, attempt.HttpStatus, outcome,
                    tokens.Input, tokens.Output, tokens.Total, tokens.Cached, tokens.Reasoning) { RecordingId = recordingId });
            }
        }

        lock (gate)
        {
            if (File.Exists(Database))
            {
                using var connection = Open(Database, SqliteOpenMode.ReadOnly);
                if (HasTable(connection, "text_requests"))
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = """
                        SELECT started_utc,elapsed_ms,purpose,target,model,step,job_id,http_status,outcome,
                            input_tokens,output_tokens,total_tokens,cached_tokens,reasoning_tokens
                        FROM text_requests ORDER BY id DESC
                        """;
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        string? String(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
                        long? Number(int column) => reader.IsDBNull(column) ? null : reader.GetInt64(column);
                        var purpose = (TextUsagePurpose)reader.GetInt32(2);
                        var target = String(3);
                        Guid? recordingId = null;
                        if (Guid.TryParse(target, out var id))
                        {
                            target = recordings.GetValueOrDefault(id)?.Name;
                            if (id != Guid.Empty && purpose is (TextUsagePurpose.MeetingWhole or TextUsagePurpose.MeetingExtract
                                or TextUsagePurpose.MeetingMerge or TextUsagePurpose.MeetingBody))
                                recordingId = id;
                        }
                        if (purpose == TextUsagePurpose.DayDigest && target is not null) target = target[(target.LastIndexOf('|') + 1)..];
                        result.Add(new(reader.GetDateTimeOffset(0), TimeSpan.FromMilliseconds(reader.GetInt64(1)), purpose, target ?? "—",
                            String(4), String(5), Guid.TryParse(String(6), out var job) ? job : null,
                            reader.IsDBNull(7) ? null : reader.GetInt32(7), (ApiRequestOutcome)reader.GetInt32(8),
                            Number(9), Number(10), Number(11), Number(12), Number(13)) { RecordingId = recordingId });
                    }
                }
            }
            summary = includeReport ? ReadReport(speech) : null;
        }
        return result.OrderByDescending(request => request.StartedUtc).ToArray();
    }

    private static string? ConfiguredAsrModel(Recording? recording)
    {
        if (recording?.ProcessingConfigJson is not { } configuration) return null;
        try { return JsonSerializer.Deserialize<ProcessingConfig>(configuration)?.Model; }
        catch (JsonException) { return null; }
    }

    private static bool HasTable(SqliteConnection connection, string name)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name)";
        command.Parameters.AddWithValue("$name", name);
        return Convert.ToInt32(command.ExecuteScalar()) != 0;
    }

    private static SqliteConnection Open(string database, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = database, Mode = mode, Pooling = false, DefaultTimeout = 5 }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    private static long? Add(long? left, long? right) => left.HasValue && right.HasValue ? left + right : left ?? right;

    private readonly record struct TokenCounts(long? Input, long? Output, long? Total, long? Cached, long? Reasoning)
    {
        public bool HasData => Input.HasValue || Output.HasValue || Total.HasValue || Cached.HasValue || Reasoning.HasValue;
    }

    private static TokenCounts ReadTokens(string? json, bool textResponse)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try
        {
            using var document = JsonDocument.Parse(json);
            var value = document.RootElement;
            if (value.ValueKind != JsonValueKind.Object) return default;
            if (!textResponse) return Counts(value);
            if (value.TryGetProperty("usage", out var direct) && Counts(direct) is { HasData: true } reported)
                return reported;
            return value.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("usage", out var rejected) ? Counts(rejected) : default;
        }
        catch (JsonException) { return default; }

        static TokenCounts Counts(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object) return default;
            static long? Read(JsonElement source, string name) => source.TryGetProperty(name, out var token) && token.ValueKind == JsonValueKind.Number
                && token.TryGetInt32(out var count) && count >= 0 ? count : null;
            long? Detail(string group, string name) => value.TryGetProperty(group, out var detail) && detail.ValueKind == JsonValueKind.Object
                ? Read(detail, name) : null;
            var input = Read(value, "prompt_tokens") ?? Read(value, "input_tokens");
            var output = Read(value, "completion_tokens") ?? Read(value, "output_tokens");
            var total = Read(value, "total_tokens") ?? (input.HasValue && output.HasValue ? input + output : null);
            return new(input, output, total, Detail("prompt_tokens_details", "cached_tokens") ?? Detail("input_tokens_details", "cached_tokens")
                ?? Read(value, "prompt_cache_hit_tokens"),
                Detail("completion_tokens_details", "reasoning_tokens") ?? Detail("output_tokens_details", "reasoning_tokens"));
        }
    }
}
