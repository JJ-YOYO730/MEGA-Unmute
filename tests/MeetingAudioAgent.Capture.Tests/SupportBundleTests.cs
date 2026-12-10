using System.IO.Compression;
using System.Text.Json;
using MeetingAudioAgent.App;
using MeetingAudioAgent.App.Diagnostics;
using MeetingAudioAgent.Core.Settings;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class SupportBundleTests
{
    [Fact]
    public async Task Export_includes_debug_metadata_without_raw_errors_or_user_content()
    {
        var root = Path.Combine(Path.GetTempPath(), "Unmute-support-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        const string privateText = "PRIVATE-FIXTURE-never-in-a-support-bundle";
        try
        {
            var paths = new AppPaths(root);
            await using var services = new AppServices(paths, new AppSettings { ApiBaseUrl = "https://fixture.invalid/" + privateText });
            var rawLog = Path.Combine(root, "app-errors.log");
            File.WriteAllText(rawLog, privateText);
            File.WriteAllText(paths.CredentialPath, privateText);
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath, Pooling = false }.ToString()))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    CREATE TABLE recordings(payload TEXT);
                    CREATE TABLE chunks(payload TEXT);
                    CREATE TABLE attempts(payload TEXT);
                    INSERT INTO attempts VALUES (json_object('State',3,'HttpStatus',429,'Error',$message,'RawResponsePath',$message));
                    INSERT INTO chunks VALUES (json_object('State',5,'Error','请配置有效的 HTTPS ASR 终端','Name',$message));
                    """;
                command.Parameters.AddWithValue("$message", privateText);
                command.ExecuteNonQuery();
            }
            try { throw new InvalidOperationException(privateText); }
            catch (Exception error) { SupportEvents.Write(rawLog, SupportEventSource.Ui, error); }

            var destination = Path.Combine(root, "issue.zip");
            await SupportBundle.ExportAsync(services, destination);
            using (var bundle = ZipFile.OpenRead(destination))
            {
                Assert.Equal(new[] { "README.txt", "activity.json", "environment.json", "errors.json", "summary.md", "timeline.jsonl" },
                    bundle.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
                var contents = bundle.Entries.ToDictionary(entry => entry.FullName, entry =>
                {
                    using var reader = new StreamReader(entry.Open());
                    return reader.ReadToEnd();
                });
                Assert.Contains("429", contents["activity.json"]);
                Assert.Contains("InvalidEndpoint", contents["activity.json"]);
                Assert.Contains("InvalidOperationException", contents["errors.json"]);
                Assert.Contains(nameof(SupportBundleTests), contents["errors.json"]);
                Assert.Contains("credentialPresent", contents["environment.json"]);
                Assert.All(contents.Values, text =>
                {
                    Assert.DoesNotContain(privateText, text);
                    Assert.DoesNotContain("fixture.invalid", text);
                    Assert.DoesNotContain("Unmute-support-test-", text);
                });
            }
            var original = File.ReadAllBytes(destination);
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await SupportBundle.ExportAsync(services, destination, new CancellationToken(canceled: true)));
            Assert.Equal(original, File.ReadAllBytes(destination));
            Assert.Empty(Directory.EnumerateFiles(root, "*.tmp"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Export_joins_local_evidence_and_leaves_active_writes_unmodified()
    {
        var root = Path.Combine(Path.GetTempPath(), "Unmute-support-test-" + Guid.NewGuid().ToString("N"));
        const string privateText = "PRIVATE-support-payload-keep-local";
        const string started = "2026-12-10T12:01:00.0000000+00:00";
        const string ended = "2026-12-10T12:02:00.0000000+00:00";
        var recording = Guid.NewGuid().ToString();
        var chunk = Guid.NewGuid().ToString();
        var job = Guid.NewGuid().ToString();
        var version = Guid.NewGuid().ToString();
        try
        {
            var paths = new AppPaths(root);
            await using var services = new AppServices(paths, new AppSettings(), reviewOnly: true);
            var response = Path.Combine(paths.ResponsesDirectory, privateText + ".json");
            File.WriteAllText(response, privateText);
            Directory.CreateDirectory(Path.Combine(root, "capture", "capture-journal"));
            Directory.CreateDirectory(Path.Combine(root, "capture", "capture-metadata"));
            var capture = Guid.NewGuid();
            File.WriteAllText(Path.Combine(root, "capture", "capture-journal", $"{capture:N}.json"),
                JsonSerializer.Serialize(new { id = capture, startedAt = started, state = 1, reason = privateText }));
            File.WriteAllText(Path.Combine(root, "capture", "capture-metadata", $"{capture:N}.capture.json"),
                JsonSerializer.Serialize(new { id = capture, startedAt = started, endedAt = ended, schemaVersion = 2 }));
            File.WriteAllText(Path.Combine(root, "app-errors.log"),
                $"{started} TextTest: HTTP 401 {privateText}\n{ended} SpeechTest: HTTP 403 {privateText}\n");
            File.WriteAllText(Path.Combine(root, "speech-connection.json"),
                JsonSerializer.Serialize(new { Connected = false, LastSuccess = (string?)null, Stamp = privateText }));
            File.WriteAllText(Path.Combine(root, "minutes-archive-index.json"), JsonSerializer.Serialize(new[]
            {
                new { Root = root, MeetingId = recording, Current = new { Location = new { Stem = privateText } }, Retired = Array.Empty<object>() }
            }));

            using var asr = Open(paths.DatabasePath);
            Run(asr, "PRAGMA journal_mode=WAL;");
            Run(asr, """
                CREATE TABLE recordings(id TEXT PRIMARY KEY, payload TEXT);
                CREATE TABLE chunks(id TEXT PRIMARY KEY, recording_id TEXT, ordinal INTEGER, payload TEXT);
                CREATE TABLE attempts(id TEXT PRIMARY KEY, chunk_id TEXT, number INTEGER, payload TEXT);
                CREATE TABLE sources(id TEXT PRIMARY KEY, recording_id TEXT, payload TEXT);
                INSERT INTO recordings VALUES($recording, json_object('CreatedAt',$start,'Name',$private,
                    'Capture',json_object('StartedAt',$start,'EndedAt',$end)));
                INSERT INTO sources VALUES($capture,$recording,json_object('CapturedByUnmute',1,'ImportedContentAlias',1));
                INSERT INTO chunks VALUES($chunk,$recording,0,json_object('State',6));
                INSERT INTO attempts VALUES($attempt1,$chunk,1,json_object('StartedAt',$start,'EndedAt',$end,'State',3,
                    'HttpStatus',403,'RequestId',$private,'RawResponsePath',$response));
                INSERT INTO attempts VALUES($attempt2,$chunk,2,json_object('StartedAt',$start,'EndedAt',$end,'State',4,
                    'Error','未取得已保存响应：' || $private));
                """, ("$recording", recording), ("$capture", capture), ("$chunk", chunk),
                ("$attempt1", Guid.NewGuid()), ("$attempt2", Guid.NewGuid()),
                ("$start", started), ("$end", ended), ("$private", privateText), ("$response", response));

            using (var db = Open(paths.MeetingsDatabasePath))
                Run(db, """
                    CREATE TABLE jobs(id TEXT PRIMARY KEY, kind INTEGER, target TEXT, state INTEGER, payload TEXT);
                    CREATE TABLE steps(job_id TEXT, step_key TEXT, payload TEXT);
                    CREATE TABLE meetings(id TEXT PRIMARY KEY, payload TEXT);
                    CREATE TABLE versions(id TEXT PRIMARY KEY, meeting_id TEXT, payload TEXT);
                    INSERT INTO jobs VALUES($job,0,$recording,4,json_object('CreatedAtUtc',$start,'Error',$private));
                    INSERT INTO steps VALUES($job,'extract-0001',json_object('State',3,'Response',$private));
                    INSERT INTO meetings VALUES($recording,json_object('CurrentVersionId',$version,'Title',$private));
                    INSERT INTO meetings VALUES($second,json_object('CurrentVersionId',$secondVersion,'Title',$private));
                    INSERT INTO versions VALUES($secondVersion,$second,json_object('Artifact',json_object('DataJson',$private)));
                    """, ("$recording", recording), ("$job", job), ("$version", version), ("$start", started),
                    ("$private", privateText), ("$second", Guid.NewGuid()), ("$secondVersion", Guid.NewGuid()));

            using (var db = Open(Path.Combine(root, "api-usage.db")))
                Run(db, """
                    CREATE TABLE text_requests(id INTEGER PRIMARY KEY, purpose INTEGER, started_utc TEXT, elapsed_ms INTEGER,
                        http_status INTEGER, outcome INTEGER, job_id TEXT, target TEXT, step TEXT, input_tokens INTEGER,
                        output_tokens INTEGER, total_tokens INTEGER, cached_tokens INTEGER, reasoning_tokens INTEGER, counted INTEGER, model TEXT);
                    INSERT INTO text_requests VALUES(1,0,$start,350,403,1,$job,$recording,'extract-0001',NULL,NULL,NULL,NULL,NULL,0,$private);
                    """, ("$recording", recording), ("$job", job), ("$start", started), ("$private", privateText));

            var destination = Path.Combine(root, "issue.zip");
            using (var writer = asr.BeginTransaction())
            {
                using var update = asr.CreateCommand();
                update.Transaction = writer;
                update.CommandText = "UPDATE attempts SET payload=json_object('HttpStatus',599);";
                Assert.Equal(2, update.ExecuteNonQuery());
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await SupportBundle.ExportAsync(services, destination, timeout.Token);
                update.CommandText = "SELECT count(*) FROM attempts WHERE json_extract(payload, '$.HttpStatus')=599;";
                Assert.Equal(2L, update.ExecuteScalar());
                writer.Rollback();
            }

            string recordingAlias;
            using (var bundle = ZipFile.OpenRead(destination))
            {
                using var activity = JsonDocument.Parse(Read(bundle, "activity.json"));
                var rootElement = activity.RootElement;
                var transcription = rootElement.GetProperty("transcription").GetProperty("data");
                recordingAlias = transcription.GetProperty("recordings")[0].GetProperty("recordingId").GetString()!;
                var attempts = transcription.GetProperty("attempts").EnumerateArray().ToArray();
                Assert.Equal(2, attempts.Length);
                Assert.All(attempts, attempt => Assert.Equal(recordingAlias, attempt.GetProperty("recordingId").GetString()));
                var recorded = Assert.Single(attempts, attempt => attempt.GetProperty("httpStatusEvidence").GetString() == "Recorded");
                Assert.Equal(403, recorded.GetProperty("httpStatus").GetInt32());
                Assert.Equal("Present", recorded.GetProperty("responseBody").GetProperty("state").GetString());
                var unknown = Assert.Single(attempts, attempt => attempt.GetProperty("httpStatusEvidence").GetString() == "NotRecorded");
                Assert.Equal(JsonValueKind.Null, unknown.GetProperty("httpStatus").ValueKind);
                Assert.Equal("ResponseNotSaved", unknown.GetProperty("failure").GetString());

                var minutes = rootElement.GetProperty("minutes").GetProperty("data");
                var request = rootElement.GetProperty("textRequests").GetProperty("data")[0];
                Assert.Equal(recordingAlias, request.GetProperty("recordingId").GetString());
                Assert.Equal(minutes.GetProperty("jobs")[0].GetProperty("jobId").GetString(), request.GetProperty("jobId").GetString());
                Assert.Equal(minutes.GetProperty("steps")[0].GetProperty("stepId").GetString(), request.GetProperty("stepId").GetString());
                var meetingStates = minutes.GetProperty("meetings").EnumerateArray()
                    .Select(meeting => meeting.GetProperty("currentMinutesAvailability").GetString()).ToArray();
                Assert.Contains("VersionMissing", meetingStates);
                Assert.Contains("ArtifactMalformed", meetingStates);
                Assert.Equal(recordingAlias, rootElement.GetProperty("archives").GetProperty("entries")[0]
                    .GetProperty("recordingId").GetString());
                var captureData = rootElement.GetProperty("capture");
                var captureAlias = captureData.GetProperty("journal").GetProperty("entries")[0].GetProperty("captureId").GetString();
                Assert.Equal(captureAlias,
                    captureData.GetProperty("receipts").GetProperty("entries")[0].GetProperty("captureId").GetString());
                Assert.Equal(captureAlias, transcription.GetProperty("sources")[0].GetProperty("captureId").GetString());
                Assert.Equal("Failed",
                    rootElement.GetProperty("connectionChecks").GetProperty("speech").GetProperty("lastSavedResult").GetString());
                Assert.Contains("HTTP 状态未记录", Read(bundle, "summary.md"));
                Assert.Contains("VersionMissing", Read(bundle, "summary.md"));
                var rows = Read(bundle, "timeline.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries);
                var times = rows.Select(row =>
                {
                    using var doc = JsonDocument.Parse(row);
                    return doc.RootElement.GetProperty("atUtc").GetDateTimeOffset();
                }).ToArray();
                Assert.Equal(times.Order(), times);
                Assert.Contains("SpeechConnectionTestFailure", Read(bundle, "errors.json"));
                foreach (var entry in bundle.Entries)
                {
                    var contents = Read(bundle, entry.FullName);
                    Assert.DoesNotContain(privateText, contents);
                    Assert.DoesNotContain(recording, contents);
                    Assert.DoesNotContain(capture.ToString("N"), contents);
                }
            }
            await SupportBundle.ExportAsync(services, destination);
            using var exportedAgain = ZipFile.OpenRead(destination);
            Assert.DoesNotContain(recordingAlias, Read(exportedAgain, "activity.json"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void Run(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private static string Read(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }
}
