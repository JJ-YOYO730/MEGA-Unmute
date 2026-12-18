using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.App.Diagnostics;

internal static partial class SupportActivity
{
    private enum SupportMinutesJobKind { Meeting, Day, MeetingSegment }
    private enum SupportCheckpointState { Requesting, ResponseSaved, Failed, Uncertain, Invalid }

    private static object ReadMinutes(SqliteConnection connection, SupportExportIds ids, CancellationToken ct)
    {
        var (jobs, jobsAvailability) = ReadMinutesSection(() => ReadRows(connection, """
            WITH sample AS (
                SELECT id, kind, target, state,
                       CASE WHEN json_valid(payload) THEN CASE WHEN json_type(payload) = 'object' THEN payload END END AS data
                FROM jobs ORDER BY rowid DESC LIMIT $limit
            )
            SELECT id, kind, target, state, data IS NOT NULL,
                   json_extract(data, '$.CreatedAtUtc'), json_extract(data, '$.StageStartedAtUtc'),
                   json_extract(data, '$.RecordingEndedAtUtc'), json_extract(data, '$.Stage'),
                   json_extract(data, '$.AllowPartial'), json_extract(data, '$.ExplicitAdoption'),
                   json_type(data, '$.OwnerProcessId') = 'integer', json_type(data, '$.Error') = 'text',
                   substr(json_extract(data, '$.Error'), 1, 180)
            FROM sample
            """, HistoryLimit, row => new
        {
            jobId = ids.For("job", row.GetValue(0)),
            kind = ReadEnum<SupportMinutesJobKind>(row, 1),
            recordingId = row.GetValue(1) is 0L or 2L ? ids.For("recording", row.GetValue(2)) : null,
            state = ReadEnum<MinutesJobState>(row, 3),
            payloadReadable = ReadMinutesFlag(row, 4),
            createdUtc = ReadUtc(row, 5),
            stageStartedUtc = ReadUtc(row, 6),
            recordingEndedUtc = ReadUtc(row, 7),
            stage = ReadMinutesStage(row.GetValue(8)),
            allowPartial = ReadMinutesFlag(row, 9),
            explicitAdoption = ReadMinutesFlag(row, 10),
            hasOwnerProcess = ReadMinutesFlag(row, 11),
            hasError = ReadMinutesFlag(row, 12),
            failure = ClassifyMinutesFailure(row.GetValue(13))
        }, ct));

        var (steps, stepsAvailability) = ReadMinutesSection(() => ReadRows(connection, """
            WITH sample AS (
                SELECT job_id, step_key,
                       CASE WHEN json_valid(payload) THEN CASE WHEN json_type(payload) = 'object' THEN payload END END AS data
                FROM steps ORDER BY rowid DESC LIMIT $limit
            )
            SELECT job_id, step_key, data IS NOT NULL, json_extract(data, '$.State'),
                   json_type(data, '$.Response') = 'text', substr(json_extract(data, '$.Error'), 1, 180)
            FROM sample
            """, HistoryLimit, row => new
        {
            jobId = ids.For("job", row.GetValue(0)),
            stepId = ReadMinutesStepId(ids, row.GetValue(0), row.GetValue(1)),
            stage = ReadMinutesStepKind(row.GetValue(1)),
            payloadReadable = ReadMinutesFlag(row, 2),
            state = ReadEnum<SupportCheckpointState>(row, 3),
            hasSavedResponse = ReadMinutesFlag(row, 4),
            failure = ClassifyMinutesFailure(row.GetValue(5))
        }, ct));

        var (meetings, meetingAvailability) = ReadMinutesSection(() => ReadIndexedMeetings(connection, ids, true, ct));
        var versionAvailability = meetingAvailability;
        if (meetingAvailability == "Unsupported")
            (meetings, meetingAvailability) = ReadMinutesSection(() => ReadIndexedMeetings(connection, ids, false, ct));

        return new
        {
            jobs, steps, meetings,
            availability = new { jobs = jobsAvailability, steps = stepsAvailability, meetings = meetingAvailability, versions = versionAvailability }
        };
    }

    private static List<object> ReadIndexedMeetings(SqliteConnection connection, SupportExportIds ids,
        bool includeVersions, CancellationToken ct)
    {
        var versions = includeVersions
            ? """
              SELECT sample.*, current.id AS current_id,
                     CASE WHEN json_valid(current.payload) THEN
                          CASE WHEN json_type(current.payload) = 'object' THEN current.payload END END AS current_data,
                     candidate.id AS candidate_id
              FROM sample
              LEFT JOIN versions AS current ON current.id = json_extract(sample.data, '$.CurrentVersionId') AND current.meeting_id = sample.id
              LEFT JOIN versions AS candidate ON candidate.id = json_extract(sample.data, '$.CandidateVersionId') AND candidate.meeting_id = sample.id
              """
            : "SELECT sample.*, NULL AS current_id, NULL AS current_data, NULL AS candidate_id FROM sample";

        return ReadRows<object>(connection, $"""
            WITH sample AS (
                SELECT id, CASE WHEN json_valid(payload) THEN
                           CASE WHEN json_type(payload) = 'object' THEN payload END END AS data
                FROM meetings ORDER BY rowid DESC LIMIT $limit
            ), joined AS ({versions})
            SELECT id, data IS NOT NULL, json_extract(data, '$.StartUtc'), json_extract(data, '$.EndUtc'),
                   json_extract(data, '$.StartTimeSource'), json_extract(data, '$.SourceState'),
                   json_extract(data, '$.Source.IsComplete'), json_extract(data, '$.Source.DurationMs'),
                   CASE WHEN json_type(data, '$.Source.Lines') = 'array' THEN json_array_length(data, '$.Source.Lines') END,
                   json_extract(data, '$.Source.NoConversationDetected'), json_extract(data, '$.AutoEligible'),
                   json_extract(data, '$.CurrentVersionId'), json_extract(data, '$.CandidateVersionId'),
                   current_id IS NOT NULL, candidate_id IS NOT NULL, current_data IS NOT NULL,
                   json_extract(current_data, '$.CreatedAtUtc'), json_extract(current_data, '$.IsManualEdit'),
                   json_extract(current_data, '$.IsPartial'), json_extract(current_data, '$.Artifact.IsProvisional'),
                   json_type(current_data, '$.Artifact.DataJson') IS 'text' AND length(json_extract(current_data, '$.Artifact.DataJson')) > 0,
                   json_type(current_data, '$.Artifact.Html') IS 'text' AND length(json_extract(current_data, '$.Artifact.Html')) > 0,
                   json_type(current_data, '$.Artifact.PlainText') IS 'text' AND length(json_extract(current_data, '$.Artifact.PlainText')) > 0,
                   json_extract(data, '$.Source.SpeakerExclusionVersion') IS json_extract(current_data, '$.SourceSpeakerExclusionVersion'),
                   CASE WHEN json_type(current_data, '$.Artifact.DataJson') = 'text' THEN
                       CASE WHEN json_valid(json_extract(current_data, '$.Artifact.DataJson')) THEN
                           json_type(json_extract(current_data, '$.Artifact.DataJson')) = 'object' ELSE 0 END
                   END
            FROM joined
            """, HistoryLimit, row =>
        {
            var payloadReadable = ReadMinutesFlag(row, 1);
            var currentVersionId = ids.For("version", row.GetValue(11));
            var currentVersionStored = includeVersions ? ReadMinutesFlag(row, 13) : null;
            var currentVersionReadable = includeVersions ? ReadMinutesFlag(row, 15) : null;
            var hasStructuredMinutes = ReadMinutesFlag(row, 20);
            var speakerScopeMatches = ReadMinutesFlag(row, 23);
            var structuredMinutesReadable = ReadMinutesFlag(row, 24);
            return new
            {
                recordingId = ids.For("recording", row.GetValue(0)),
                payloadReadable,
                startedUtc = ReadUtc(row, 2),
                endedUtc = ReadUtc(row, 3),
                startTimeSource = ReadEnum<MeetingStartTimeSource>(row, 4),
                sourceState = ReadEnum<RecordingState>(row, 5),
                sourceComplete = ReadMinutesFlag(row, 6),
                sourceDurationMs = ReadMinutesCount(row, 7),
                sourceLineCount = ReadMinutesCount(row, 8),
                noConversationDetected = ReadMinutesFlag(row, 9),
                autoEligible = ReadMinutesFlag(row, 10),
                currentVersionId,
                candidateVersionId = ids.For("version", row.GetValue(12)),
                currentVersionStored,
                candidateVersionStored = includeVersions ? ReadMinutesFlag(row, 14) : null,
                currentVersionReadable,
                currentMinutesAvailability = payloadReadable != true ? "MeetingPayloadUnreadable"
                    : currentVersionId is null ? "NoCurrentVersion"
                    : !includeVersions ? "VersionStoreUnavailable"
                    : currentVersionStored != true ? "VersionMissing"
                    : currentVersionReadable != true ? "VersionUnreadable"
                    : speakerScopeMatches != true ? "SpeakerScopeChanged"
                    : hasStructuredMinutes != true ? "ArtifactMissing"
                    : structuredMinutesReadable != true ? "ArtifactMalformed" : "ArtifactStored",
                currentVersionCreatedUtc = ReadUtc(row, 16),
                currentVersionManuallyEdited = ReadMinutesFlag(row, 17),
                currentVersionPartial = ReadMinutesFlag(row, 18),
                currentVersionProvisional = ReadMinutesFlag(row, 19),
                hasStructuredMinutes,
                structuredMinutesReadable,
                hasMinutesHtml = ReadMinutesFlag(row, 21),
                hasMinutesPlainText = ReadMinutesFlag(row, 22),
                speakerScopeMatches = currentVersionReadable == true ? speakerScopeMatches : null
            };
        }, ct);
    }

    private static object ReadTextRequests(SqliteConnection connection, SupportExportIds ids, CancellationToken ct)
    {
        List<object> ReadRequests(bool includeDetails) => ReadRows<object>(connection, includeDetails ? """
            SELECT id, purpose, started_utc, elapsed_ms, http_status, outcome, job_id, target, step,
                   input_tokens, output_tokens, total_tokens, cached_tokens, reasoning_tokens, counted,
                   length(model) > 0
            FROM text_requests ORDER BY id DESC LIMIT $limit
            """ : """
            SELECT id, purpose, started_utc, elapsed_ms, http_status, outcome, NULL, NULL, NULL,
                   NULL, NULL, NULL, NULL, NULL, NULL, NULL
            FROM text_requests ORDER BY id DESC LIMIT $limit
            """, HistoryLimit, row => new
        {
            requestId = ids.For("text-request", row.GetValue(0)),
            purpose = ReadEnum<TextUsagePurpose>(row, 1),
            startedUtc = ReadUtc(row, 2),
            elapsedMs = ReadMinutesCount(row, 3),
            httpStatus = ReadHttpStatus(row, 4),
            httpStatusEvidence = ReadHttpStatus(row, 4).HasValue ? "Recorded" : "NotRecorded",
            outcome = ReadEnum<ApiRequestOutcome>(row, 5),
            jobId = ids.For("job", row.GetValue(6)),
            recordingId = ids.For("recording", row.GetValue(7) is string target && Guid.TryParse(target, out var meeting) ? meeting : null),
            stepId = ReadMinutesStepId(ids, row.GetValue(6), row.GetValue(8)),
            stage = ReadMinutesStepKind(row.GetValue(8)),
            inputTokens = ReadMinutesCount(row, 9),
            outputTokens = ReadMinutesCount(row, 10),
            totalTokens = ReadMinutesCount(row, 11),
            cachedTokens = ReadMinutesCount(row, 12),
            reasoningTokens = ReadMinutesCount(row, 13),
            counted = ReadMinutesFlag(row, 14),
            modelRecorded = ReadMinutesFlag(row, 15)
        }, ct);

        try { return ReadRequests(true); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1) { return ReadRequests(false); }
    }

    private static object ReadMinutesArchiveIndex(AppPaths paths, SupportExportIds ids, CancellationToken ct)
    {
        const int maximumIndexBytes = 2 * 1024 * 1024;
        var path = Path.Combine(paths.DataRoot, "minutes-archive-index.json");
        var evidence = SupportFileProbe.Read(path, paths.DataRoot);
        var entries = new List<object>();
        if (evidence.State != "Present")
            return new { availability = evidence.State, file = evidence, entries };

        try
        {
            ct.ThrowIfCancellationRequested();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            if (length > maximumIndexBytes)
                return new { availability = "TooLarge", file = evidence, entries };

            var buffer = new byte[(int)length];
            stream.ReadExactly(buffer);
            using var document = JsonDocument.Parse(buffer);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return new { availability = "Invalid", file = evidence, entries };

            var entryCount = document.RootElement.GetArrayLength();
            for (var index = Math.Max(0, entryCount - HistoryLimit); index < entryCount; index++)
            {
                ct.ThrowIfCancellationRequested();
                var entry = document.RootElement[index];
                var meetingId = ArchiveProperty(entry, "MeetingId");
                var current = ArchiveProperty(entry, "Current");
                var location = ArchiveProperty(current, "Location");
                var retired = ArchiveProperty(entry, "Retired");
                var htmlDigest = ArchiveProperty(ArchiveProperty(current, "Digests"), "Html");
                entries.Add(new
                {
                    recordingId = ids.For("recording", meetingId.ValueKind == JsonValueKind.String ? meetingId.GetString() : null),
                    currentTargetRecorded = location.ValueKind == JsonValueKind.Object,
                    currentHtmlDigestRecorded = htmlDigest.ValueKind == JsonValueKind.String && htmlDigest.GetString()?.Length == 64,
                    retiredTargetCount = retired.ValueKind == JsonValueKind.Array ? (int?)retired.GetArrayLength() : null
                });
            }
            return new { availability = "Available", file = evidence, entryCount, entries };
        }
        catch (JsonException) { return new { availability = "Invalid", file = evidence, entries }; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new { availability = "Unavailable", file = evidence, entries }; }
    }

    private static JsonElement ArchiveProperty(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) ? value : default;

    private static (List<T> Rows, string Availability) ReadMinutesSection<T>(Func<List<T>> read)
    {
        try { return (read(), "Available"); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1) { return ([], "Unsupported"); }
    }

    private static bool? ReadMinutesFlag(SqliteDataReader row, int index) => row.GetValue(index) switch
    {
        0L => false,
        1L => true,
        _ => null
    };

    private static long? ReadMinutesCount(SqliteDataReader row, int index) =>
        row.GetValue(index) is long count and >= 0 ? count : null;

    private static string? ReadMinutesStepId(SupportExportIds ids, object jobId, object step)
    {
        if (jobId is not string job || !Guid.TryParse(job, out var guid) || guid == Guid.Empty
            || step is not string { Length: > 0 and <= 256 } key)
            return null;

        // The identifier is derived from the full key for exact joins. Only the ZIP-scoped alias leaves the app.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(guid.ToString("N") + "/" + key));
        return ids.For("step", new Guid(hash.AsSpan(0, 16)));
    }

    private static string? ReadMinutesStepKind(object step) => step switch
    {
        not string { Length: > 0 } => null,
        "extract-0001" => "MeetingExtract",
        MinutesGenerator.TaskRetryStep => "MeetingTaskRetry",
        string key when key.StartsWith("day-extract-", StringComparison.Ordinal) => "DayExtract",
        string key when key.StartsWith("day-merge-", StringComparison.Ordinal) => "DayMerge",
        _ => "Other"
    };

    private static string? ReadMinutesStage(object value) => value switch
    {
        not string { Length: > 0 } => null,
        "整场整理" => "MeetingExtract",
        MinutesGenerator.TaskRetryStage => "MeetingTaskRetry",
        "本地排版" => "LocalLayout",
        "整理今天的重点" => "DayExtract",
        string stage when stage.StartsWith("合并今日重点第 ", StringComparison.Ordinal) => "DayMerge",
        _ => "Other"
    };

    private static string? ClassifyMinutesFailure(object value) => value is not string { Length: > 0 } error ? null : error switch
    {
        "没有可整理的转写原句。" => "NoTranscript",
        "转写原句缺少唯一定位编号。" => "InvalidTranscriptReferences",
        "纪要引用了不存在的原文位置" or "今日重点引用了未知会议" => "InvalidEvidenceReferences",
        "文字整理服务地址已改变，请重新排队后再试" => "ConfigurationChanged",
        "尚未设置文字整理 API Key" => "MissingCredential",
        "无法读取当前文字服务的密钥，请在设置中重新保存 API Key" => "CredentialUnavailable",
        "会议发言排除已修改，请按当前原文重新整理。" => "SourceChanged",
        _ when error.StartsWith("文字服务失败（HTTP ", StringComparison.Ordinal) => "HttpFailure",
        _ when error.StartsWith("文字服务限流（HTTP 429）", StringComparison.Ordinal) => "RateLimited",
        _ when error.StartsWith("文字服务连接中断或超时", StringComparison.Ordinal) => "ConnectionInterruptedOrTimedOut",
        _ when error.StartsWith("文字服务发生重定向", StringComparison.Ordinal)
            || error.StartsWith("文字服务返回重定向", StringComparison.Ordinal) => "RedirectRejected",
        _ when error.StartsWith("文字服务响应未完整接收", StringComparison.Ordinal) => "IncompleteResponse",
        _ when error.StartsWith("已自动重试一次，仍未通过校验", StringComparison.Ordinal) => "RetryValidationFailed",
        _ when error.StartsWith("模型结果未通过结构或证据校验", StringComparison.Ordinal) => "InvalidStructureOrEvidence",
        _ when error.StartsWith("文字服务返回无效结果：输出达到长度上限", StringComparison.Ordinal) => "OutputLimitExceeded",
        _ when error.StartsWith("文字服务返回无效结果", StringComparison.Ordinal) => "InvalidResponse",
        _ when error.Contains("输入容量", StringComparison.Ordinal) || error.Contains("输入/输出容量", StringComparison.Ordinal) => "InputCapacity",
        _ when error.StartsWith("旧版整理", StringComparison.Ordinal) => "LegacyJob",
        _ when error.StartsWith("请求已中断", StringComparison.Ordinal)
            || error.StartsWith("请求结果不确定", StringComparison.Ordinal)
            || error.StartsWith("程序退出前未保存完整响应", StringComparison.Ordinal)
            || error.StartsWith("该步骤结果不确定", StringComparison.Ordinal) => "OutcomeUncertain",
        _ => "Other"
    };
}
