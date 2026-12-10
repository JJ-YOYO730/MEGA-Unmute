using System.Globalization;
using System.IO;
using System.Text.Json;

namespace MeetingAudioAgent.App.Diagnostics;

internal sealed record SupportTimelineEntry(DateTimeOffset AtUtc, string Module, string Event,
    string? State = null, string? Failure = null, int? HttpStatus = null, int? ErrorCode = null,
    string? CaptureId = null, string? RecordingId = null, string? ChunkId = null, string? AttemptId = null,
    string? JobId = null, string? StepId = null, string? RequestId = null);

internal static class SupportReport
{
    private const int TimelineLimit = 600;
    private static readonly JsonSerializerOptions TimelineJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    internal static void Write(TextWriter summary, TextWriter timeline, DateTimeOffset capturedAtUtc,
        JsonElement activity, IReadOnlyList<SupportEvent> errors, IReadOnlyList<SupportLogObservation> observations,
        CancellationToken ct)
    {
        var recent = GatherTimeline(activity, errors, observations).OrderBy(item => item.AtUtc).ToArray();
        var written = recent.TakeLast(TimelineLimit).ToArray();
        foreach (var item in written)
        {
            ct.ThrowIfCancellationRequested();
            timeline.WriteLine(JsonSerializer.Serialize(item, TimelineJson));
        }

        summary.WriteLine("# Unmute 问题日志");
        summary.WriteLine();
        summary.WriteLine($"导出开始时间 {capturedAtUtc:yyyy-MM-dd HH:mm:ss} UTC。时间线收录 {written.Length} 条有明确时间的最近记录，另有 {recent.Length - written.Length} 条超出上限。");
        summary.WriteLine("匿名编号只在本 ZIP 内有效。各数据源在导出时分别读取，期间可能仍有任务运行。");
        summary.WriteLine();
        summary.WriteLine("## 本次数据来源");
        summary.WriteLine();
        WriteCoverage("录音日志", "capture", "journal");
        WriteCoverage("音频保存回执", "capture", "receipts");
        WriteCoverage("转写任务", "transcription");
        WriteCoverage("纪要与会议数据", "minutes");
        WriteCoverage("文字 API 请求", "textRequests");
        WriteCoverage("归档索引", "archives");
        WriteCoverage("最近保存的语音连接测试", "connectionChecks", "speech");
        WriteCoverage("最近保存的文字连接测试", "connectionChecks", "text");

        summary.WriteLine();
        summary.WriteLine("## 最近失败记录");
        summary.WriteLine();
        var failures = recent.Where(IsFailure).TakeLast(12).Reverse().ToArray();
        foreach (var item in failures)
        {
            var fields = new[] { item.Module, item.Event, item.State, item.Failure, item.CaptureId, item.RecordingId,
                item.ChunkId, item.AttemptId, item.JobId, item.StepId, item.RequestId };
            var detail = string.Join(" · ", fields.Where(field => !string.IsNullOrEmpty(field)));
            if (item.HttpStatus is { } status) detail += $" · HTTP {status}";
            else if (item.Event is "AsrAttemptEnded" or "TextRequestStarted" or "SpeechConnectionTestFailure" or "TextConnectionTestFailure")
                detail += " · HTTP 状态未记录";
            summary.WriteLine($"- {item.AtUtc:yyyy-MM-dd HH:mm:ss} UTC · {detail}");
        }
        if (failures.Length == 0) summary.WriteLine("本次读取的记录中没有可列出的带时间失败。");

        summary.WriteLine();
        summary.WriteLine("## 导出时的待排查状态");
        summary.WriteLine();
        var jobs = Rows(activity, "minutes", "data", "jobs").Where(IsProblemRow).Take(8).ToArray();
        foreach (var row in jobs)
            summary.WriteLine($"- 纪要任务 · {Text(row, "jobId")} · {Text(row, "state")} · {Text(row, "stage")} · {Text(row, "failure")}");
        var steps = Rows(activity, "minutes", "data", "steps").Where(IsProblemRow).Take(8).ToArray();
        foreach (var row in steps)
            summary.WriteLine($"- 纪要步骤 · {Text(row, "stepId")} · {Text(row, "jobId")} · {Text(row, "state")} · {Text(row, "failure")}");
        var meetings = Rows(activity, "minutes", "data", "meetings").Where(row =>
            Text(row, "currentMinutesAvailability") is "MeetingPayloadUnreadable" or "VersionMissing"
                or "VersionUnreadable" or "ArtifactMissing" or "ArtifactMalformed" or "SpeakerScopeChanged").Take(12).ToArray();
        foreach (var row in meetings)
            summary.WriteLine($"- 会议内容 · {Text(row, "recordingId") ?? "无关联编号"} · {Text(row, "currentMinutesAvailability")}");
        var chunks = Rows(activity, "transcription", "data", "issues").Take(8).ToArray();
        foreach (var row in chunks)
            summary.WriteLine($"- 转写分片 · {Text(row, "chunkId")} · {Text(row, "recordingId")} · {Text(row, "state")} · {Text(row, "failure")}");
        if (jobs.Length + steps.Length + meetings.Length + chunks.Length == 0)
            summary.WriteLine("本次样本没有可列出的任务或内容状态。完整采样见 activity.json。");

        void WriteCoverage(string label, params string[] path)
        {
            var section = At(activity, path);
            summary.WriteLine($"- {label} · {Text(section, "availability") ?? "未知"}");
        }
    }

    private static bool IsFailure(SupportTimelineEntry entry) =>
        entry.HttpStatus >= 400 || entry.Failure is not null || IsProblemState(entry.State) ||
        entry.Event.EndsWith("Failure", StringComparison.Ordinal) || entry.Event == "UnhandledException";

    private static bool IsProblemRow(JsonElement row) => IsProblemState(Text(row, "state")) || Text(row, "failure") is not null;

    private static bool IsProblemState(string? state) => state is "Failed" or "Uncertain" or "Rejected" or "Invalid"
        or "NeedsReview" or "Interrupted" or "ConfigurationError" or "SourceChanged";

    private static IEnumerable<SupportTimelineEntry> GatherTimeline(JsonElement activity,
        IReadOnlyList<SupportEvent> errors, IReadOnlyList<SupportLogObservation> observations)
    {
        foreach (var row in Rows(activity, "capture", "journal", "entries"))
        {
            var id = Text(row, "captureId");
            if (Time(row, "startedUtc") is { } started) yield return new(started, "Capture", "RecordingStarted", CaptureId: id);
            if (Time(row, "endedUtc") is { } ended) yield return new(ended, "Capture", "RecordingEnded", CaptureId: id);
            if (Text(row, "state") is "NeedsReview" && Time(row, "metadataLastModifiedUtc") is { } modified)
                yield return new(modified, "Capture", "JournalFileModified", "NeedsReview", Text(row, "reasonCode"), CaptureId: id);
        }
        foreach (var row in Rows(activity, "capture", "receipts", "entries"))
        {
            if (Time(row, "metadataLastModifiedUtc") is { } modified)
                yield return new(modified, "Capture", "ReceiptFileModified", Text(row, "state"), CaptureId: Text(row, "captureId"));
        }
        foreach (var row in Rows(activity, "transcription", "data", "recordings"))
        {
            var id = Text(row, "recordingId");
            if (Time(row, "createdUtc") is { } created)
                yield return new(created, "Transcription", "RecordingRegistered", RecordingId: id, CaptureId: Text(row, "captureId"));
            if (Time(row, "preparationStartedUtc") is { } started) yield return new(started, "Transcription", "PreparationStarted", RecordingId: id);
        }
        foreach (var row in Rows(activity, "transcription", "data", "attempts"))
        {
            var item = new SupportTimelineEntry(default, "Transcription", "AsrAttemptStarted",
                RecordingId: Text(row, "recordingId"), ChunkId: Text(row, "chunkId"), AttemptId: Text(row, "attemptId"));
            if (Time(row, "startedUtc") is { } started) yield return item with { AtUtc = started };
            if (Time(row, "endedUtc") is { } ended) yield return item with
            {
                AtUtc = ended, Event = "AsrAttemptEnded", State = Text(row, "state"), Failure = Text(row, "failure"),
                HttpStatus = Number(row, "httpStatus")
            };
        }
        foreach (var row in Rows(activity, "minutes", "data", "jobs"))
        {
            var item = new SupportTimelineEntry(default, "Minutes", "JobCreated",
                RecordingId: Text(row, "recordingId"), JobId: Text(row, "jobId"));
            if (Time(row, "createdUtc") is { } created) yield return item with { AtUtc = created };
            if (Time(row, "stageStartedUtc") is { } started)
                yield return item with { AtUtc = started, Event = "JobStageStarted", State = Text(row, "stage") };
        }
        foreach (var row in Rows(activity, "textRequests", "data"))
        {
            if (Time(row, "startedUtc") is { } started)
                yield return new(started, "TextApi", "TextRequestStarted", Text(row, "outcome"), HttpStatus: Number(row, "httpStatus"),
                    RecordingId: Text(row, "recordingId"), JobId: Text(row, "jobId"), StepId: Text(row, "stepId"),
                    RequestId: Text(row, "requestId"));
        }
        foreach (var item in errors)
            yield return new(item.At, "Application", item.Source.ToString(), Failure: item.ExceptionType, ErrorCode: item.ErrorCode);
        foreach (var item in observations)
            yield return new(item.AtUtc, "HistoricalLog", item.Activity, Failure: item.ExceptionKind, HttpStatus: item.HttpStatus);
    }

    private static JsonElement At(JsonElement value, params string[] path)
    {
        foreach (var segment in path)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segment, out value)) return default;
        }
        return value;
    }

    private static IEnumerable<JsonElement> Rows(JsonElement value, params string[] path)
    {
        var array = At(value, path);
        return array.ValueKind == JsonValueKind.Array ? array.EnumerateArray().ToArray() : [];
    }

    private static string? Text(JsonElement value, string key) =>
        At(value, key) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;

    private static int? Number(JsonElement value, string key) =>
        At(value, key) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt32(out var count) ? count : null;

    private static DateTimeOffset? Time(JsonElement value, string key) =>
        DateTimeOffset.TryParse(Text(value, key), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)
            ? time.ToUniversalTime() : null;
}
