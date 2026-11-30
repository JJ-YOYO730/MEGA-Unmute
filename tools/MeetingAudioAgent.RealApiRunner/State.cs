using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Export;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.RealApiRunner;

// Read-only projections mirror persisted public fields without accessing internal repository APIs.
internal sealed record MeetingRow(Guid Id, string RecordingName, string? UserTitle, DateTimeOffset? StartUtc,
    DateTimeOffset? EndUtc, string? TimeCandidate, MeetingTranscript Source, RecordingState SourceState,
    bool AutoEligible, Guid? CurrentVersionId, Guid? CandidateVersionId);
internal sealed record JobRow(Guid Id, int Kind, string Target, MinutesJobState State, string InputVersion,
    string ConfigurationVersion, string TemplateVersion, string? Error, string? Stage);
internal sealed record StepRow(Guid JobId, string Key, int State, string? Response, string? Error);

internal sealed class State
{
    public List<Recording> Recordings { get; private init; } = [];
    public List<Chunk> Chunks { get; private init; } = [];
    public List<Attempt> Attempts { get; private init; } = [];
    public List<Utterance> Utterances { get; private init; } = [];
    public List<MeetingRow> Meetings { get; private init; } = [];
    public List<JobRow> Jobs { get; private init; } = [];
    public List<MinutesVersion> Versions { get; private init; } = [];
    public List<MeetingQuestion> Questions { get; private init; } = [];
    public List<StepRow> Steps { get; private init; } = [];
    public List<JsonElement> Days { get; private init; } = [];
    public Dictionary<Guid, string> PersonNames { get; private init; } = [];
    public static State Read(AppPaths paths)
    {
        // SQLite ReadOnly can still create WAL/shm sidecars. Open only stable copies so
        // status/export cannot mutate even directory entries in the source profile.
        using var snapshot = new ReadOnlyDatabaseSnapshot();
        var agent = snapshot.Capture(paths.DatabasePath);
        var meetings = snapshot.Capture(paths.MeetingsDatabasePath);
        var voices = snapshot.Capture(paths.VoicesDatabasePath);
        return new()
        {
            Recordings = ReadRows<Recording>(agent, "recordings"),
            Chunks = ReadRows<Chunk>(agent, "chunks"),
            Attempts = ReadRows<Attempt>(agent, "attempts"),
            Utterances = ReadRows<Utterance>(agent, "utterances"),
            Meetings = ReadRows<MeetingRow>(meetings, "meetings"),
            Jobs = ReadRows<JobRow>(meetings, "jobs"),
            Versions = ReadRows<MinutesVersion>(meetings, "versions"),
            Questions = ReadRows<MeetingQuestion>(meetings, "questions"),
            Steps = ReadRows<StepRow>(meetings, "steps"),
            Days = ReadRows<JsonElement>(meetings, "days"),
            PersonNames = ReadPersons(voices)
        };
    }
    private static SqliteConnection OpenReadOnly(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 15 }.ToString());
        db.Open(); return db;
    }
    private static List<T> ReadRows<T>(string path, string table)
    {
        if (!File.Exists(path)) return [];
        using var db = OpenReadOnly(path); using var cmd = db.CreateCommand();
        // All identifiers come from fixed constants above; no user input is used as SQL.
        cmd.CommandText = "SELECT payload FROM " + table + " ORDER BY rowid";
        using var reader = cmd.ExecuteReader(); var rows = new List<T>();
        while (reader.Read()) rows.Add(JsonSerializer.Deserialize<T>(reader.GetString(0))!);
        return rows;
    }
    private static Dictionary<Guid, string> ReadPersons(string path)
    {
        if (!File.Exists(path)) return [];
        using var db = OpenReadOnly(path); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id,name FROM persons"; using var reader = cmd.ExecuteReader(); var names = new Dictionary<Guid, string>();
        while (reader.Read()) names.Add(Guid.Parse(reader.GetString(0)), reader.GetString(1)); return names;
    }
    private IEnumerable<JobRow> LatestJobs => Jobs.GroupBy(j => (j.Kind, j.Target)).Select(g => g.Last());
    public bool HasFailure(Guid? target = null) =>
        (target is null && (Recordings.Any(r => r.State is RecordingState.Failed or RecordingState.Uncertain or RecordingState.SourceChanged)
            || Chunks.Any(c => c.State is ChunkState.Failed or ChunkState.ConfigurationError or ChunkState.Uncertain or ChunkState.SourceChanged)))
        || LatestJobs.Any(j => (target is null || j.Kind == 1 || j.Target == target.ToString()) && j.State is MinutesJobState.Failed or MinutesJobState.Uncertain);
    private bool HasCurrentMinutes(MeetingRow meeting, AppSettings settings, string templateVersion)
    {
        var version = Versions.SingleOrDefault(v => v.Id == meeting.CurrentVersionId);
        var configVersion = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(TextApiConfiguration.From(settings)))));
        return meeting.Source.IsComplete && version is { IsPartial: false }
            && version.InputVersion == meeting.Source.InputVersion && version.ConfigurationVersion == configVersion && version.TemplateVersion == templateVersion;
    }
    public bool AllComplete(AppSettings settings, string templateVersion) => Recordings.Count == 2
        && Recordings.All(r => r.State == RecordingState.Completed)
        && Meetings.Count == 2 && Meetings.All(m => HasCurrentMinutes(m, settings, templateVersion))
        && !Jobs.Any(j => j.State is MinutesJobState.Queued or MinutesJobState.Generating);
    public bool TargetComplete(Guid target, AppSettings settings, string templateVersion) => Meetings.Any(m => m.Id == target && HasCurrentMinutes(m, settings, templateVersion))
        && !Jobs.Any(j => j.State is MinutesJobState.Queued or MinutesJobState.Generating);
    public object Summary() => new
    {
        recordingCount = Recordings.Count,
        recordings = Recordings.Select(r => new
        {
            r.Id, r.Name, state = r.State.ToString(), r.DurationMs,
            completedChunks = Chunks.Count(c => c.RecordingId == r.Id && c.State == ChunkState.Completed),
            totalChunks = Chunks.Count(c => c.RecordingId == r.Id),
            asrAttempts = Attempts.Count(a => Chunks.Any(c => c.RecordingId == r.Id && c.Id == a.ChunkId)),
            utteranceCount = Utterances.Count(u => u.RecordingId == r.Id),
            transcriptCharacters = Utterances.Where(u => u.RecordingId == r.Id).Sum(u => u.DisplayText.Length), error = SafeText.Error(r.Error)
        }),
        meetings = Meetings.Select(m => new
        {
            m.Id, m.RecordingName, m.StartUtc, timeConfirmed = m.StartUtc.HasValue,
            m.Source.IsComplete, m.CurrentVersionId, m.CandidateVersionId,
            minutesCharacters = Versions.FirstOrDefault(v => v.Id == m.CurrentVersionId)?.Artifact.PlainText.Length ?? 0,
            sourceInputMatchesCurrent = Versions.FirstOrDefault(v => v.Id == m.CurrentVersionId)?.InputVersion == m.Source.InputVersion
        }),
        jobs = Jobs.Select(j => new { j.Id, kind = j.Kind == 0 ? "meeting" : "day", j.Target, state = j.State.ToString(), j.Stage, error = SafeText.Error(j.Error) }),
        savedGenerationSteps = Steps.Count(s => s.State == 1),
        unknownTimeMeetings = Meetings.Count(m => !m.StartUtc.HasValue),
        daySummaryCount = Days.Count,
        allDayJobsTerminal = !Jobs.Any(j => j.Kind == 1 && j.State is MinutesJobState.Queued or MinutesJobState.Generating)
    };

    public void Export(string outputDirectory, AppPaths paths)
    {
        var output = Path.GetFullPath(outputDirectory); Directory.CreateDirectory(output);
        var exports = new List<object>();
        foreach (var recording in Recordings)
        {
            var filename = SafeFilename(Path.GetFileNameWithoutExtension(recording.Name));
            var directory = Path.Combine(output, filename + "_" + recording.Id.ToString("N")[..12]); Directory.CreateDirectory(directory);
            var chunks = Chunks.Where(c => c.RecordingId == recording.Id).OrderBy(c => c.Index).ToArray();
            var utterances = Utterances.Where(u => u.RecordingId == recording.Id).OrderBy(u => Array.FindIndex(chunks, c => c.Id == u.ChunkId)).ThenBy(u => u.Index).ToArray();
            var attempts = Attempts.Where(a => chunks.Any(c => c.Id == a.ChunkId)).Select(a => a with { RawResponsePath = null }).ToArray();
            var summary = new RecordingSummary(recording.Id, recording.Name, recording.State, null, null, recording.DurationMs,
                chunks.Count(c => c.State == ChunkState.Completed), chunks.Length, SafeText.Error(recording.Error), recording.ContentHash);
            var document = new TranscriptDocument(summary, chunks.Select(c => new ChunkSummary(c.Id, c.Index, c.State, c.StartMs, c.DurationMs, "", SafeText.Error(c.Error), attempts.Count(a => a.ChunkId == c.Id))).ToArray(), utterances, PersonNames, attempts);
            var exportWarnings = new List<string>();
            foreach (var (format, suffix) in new[] { (ExportFormat.Txt, "txt"), (ExportFormat.Json, "json"), (ExportFormat.Markdown, "md"), (ExportFormat.Srt, "srt") })
            {
                var result = ExportService.Export(document, format, Path.Combine(directory, filename + "_ASR." + suffix));
                exportWarnings.AddRange(result.Warnings);
            }
            var meeting = Meetings.SingleOrDefault(m => m.Id == recording.Id);
            var version = Versions.SingleOrDefault(v => v.Id == meeting?.CurrentVersionId);
            if (version is not null)
            {
                File.WriteAllText(Path.Combine(directory, filename + "_纪要.html"), version.Artifact.Html, new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(directory, filename + "_纪要.txt"), version.Artifact.PlainText, new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(directory, filename + "_纪要.json"), version.Artifact.DataJson, new UTF8Encoding(false));
                Write(Path.Combine(directory, filename + "_辅助数据.json"), new
                {
                    meetingId = recording.Id, recording.Name, meeting!.StartUtc, meeting.EndUtc,
                    timeState = meeting.StartUtc.HasValue ? "confirmed" : "unknown", filenameTimeCandidate = meeting.TimeCandidate,
                    version.Id, version.CreatedAtUtc, version.InputVersion, version.ConfigurationVersion, version.TemplateVersion,
                    version.IsManualEdit, version.IsPartial, version.Artifact.Auxiliary,
                    source = meeting.Source, questions = Questions.Where(q => q.MeetingId == recording.Id)
                });
            }
            exports.Add(new { recording.Id, recording.Name, directory = Path.GetFileName(directory), hasMinutes = version is not null,
                transcriptLines = utterances.Length, transcriptCharacters = utterances.Sum(u => u.DisplayText.Length),
                reliableTimedLines = utterances.Count(u => u.StartMs >= 0 && u.EndMs > u.StartMs && u.TimingWarning is null),
                srtWarnings = exportWarnings.Distinct().ToArray(), minutesCharacters = version?.Artifact.PlainText.Length ?? 0,
                timeConfirmed = meeting?.StartUtc.HasValue ?? false, currentInputMatches = version is not null && version.InputVersion == meeting?.Source.InputVersion,
                evidenceReferencesValid = version is not null && version.Artifact.Auxiliary.Highlights.Concat(version.Artifact.Auxiliary.Questions)
                    .All(p => p.LineIds.All(id => meeting!.Source.Lines.Any(l => l.Id == id))) });
        }
        Write(Path.Combine(output, "状态与验收报告.json"), new { generatedAtUtc = DateTimeOffset.UtcNow, state = Summary(), recordings = exports,
            generationSteps = Steps.Select(s => new { s.JobId, s.Key, s.State, responseCharacters = s.Response?.Length ?? 0, error = SafeText.Error(s.Error) }),
            note = "Real production Core/Voice pipeline. Failed/uncertain work is retained and never automatically retried. Filename dates are only candidates unless explicitly confirmed." });
        Write(Path.Combine(output, "日摘要.json"), Days);
        foreach (var name in new[] { "real-api-audit.jsonl", "text-probe-result.json", "real-api-run-result.json" })
        {
            var source = Path.Combine(paths.DataRoot, name);
            if (File.Exists(source)) File.Copy(source, Path.Combine(output, name), overwrite: true);
        }
        var report = new StringBuilder("# 真实会议 API 验收\n\n");
        foreach (var recording in Recordings)
        {
            var meeting = Meetings.FirstOrDefault(m => m.Id == recording.Id);
            var version = Versions.FirstOrDefault(v => v.Id == meeting?.CurrentVersionId);
            report.AppendLine($"- {recording.Name}：{recording.State}；ASR {Chunks.Count(c => c.RecordingId == recording.Id && c.State == ChunkState.Completed)}/{Chunks.Count(c => c.RecordingId == recording.Id)} 片；转写 {Utterances.Count(u => u.RecordingId == recording.Id)} 行；纪要 {(version is null ? "尚无" : version.Artifact.PlainText.Length + " 字符")}；会议时间 {(meeting?.StartUtc is { } time ? time.ToString("O") : "未知，未将文件名作为确认日期")}。");
        }
        report.AppendLine().AppendLine("状态、失败原因、引用检查和字幕覆盖详见状态与验收报告.json；每次真实 HTTP 请求的状态、耗时、用量和 request ID 详见 real-api-audit.jsonl。")
            .AppendLine().AppendLine("交付仅包含转写、纪要、辅助数据、请求元数据及报告。");
        File.WriteAllText(Path.Combine(output, "验收报告.md"), report.ToString(), new UTF8Encoding(false));
        Console.WriteLine(JsonSerializer.Serialize(new { exportDirectory = output, exportedRecordings = Recordings.Count, currentMinutes = Meetings.Count(m => m.CurrentVersionId.HasValue) }));
    }
    private static void Write(string path, object value) => File.WriteAllText(path, JsonSerializer.Serialize(value,
        new JsonSerializerOptions(Program.Json) { Converters = { new JsonStringEnumConverter() } }), new UTF8Encoding(false));
    private static string SafeFilename(string name)
    {
        var invalid = Path.GetInvalidFileNameChars(); var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (clean.Length > 65) clean = clean[..65]; return clean.Length == 0 ? "meeting" : clean;
    }
}
