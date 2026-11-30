using System.IO.Compression;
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
                Assert.Equal(new[] { "README.txt", "activity.json", "environment.json", "errors.json" },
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
}
