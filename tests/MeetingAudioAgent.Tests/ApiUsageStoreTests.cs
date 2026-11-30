using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.TextProcessing;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Tests;

public sealed class ApiUsageStoreTests : IDisposable
{
    private readonly AppPaths paths = new(Path.Combine(Path.GetTempPath(), "meeting-usage-tests-" + Guid.NewGuid()));

    [Fact]
    public void Historical_speech_usage_includes_actual_reports_and_distinguishes_missing_counts()
    {
        var store = new SqliteRepository(paths);
        store.Initialize();
        var recording = store.SaveRecording(new(Guid.NewGuid(), "example.wav", null, null, "fixture", RecordingState.Completed));
        var chunk = new Chunk(Guid.NewGuid(), recording.Id, 0, "fixture", "example.wav", 0, 1, 16000, "test");
        store.SaveChunk(chunk);
        var now = DateTimeOffset.UtcNow;
        var counted = new Attempt(Guid.NewGuid(), chunk.Id, 1, AttemptState.ResponseSaved, now, HttpStatus: 200,
            UsageJson: """{"input_tokens":33,"output_tokens":7,"total_tokens":40,"duration":9}""");
        store.SaveAttempt(counted);
        store.SaveAttempt(counted with { State = AttemptState.Completed });
        store.SaveAttempt(new(Guid.NewGuid(), chunk.Id, 2, AttemptState.Completed, now, HttpStatus: 200));
        store.SaveAttempt(new(Guid.NewGuid(), chunk.Id, 3, AttemptState.Uncertain, now));

        var report = new ApiUsageStore(paths).GetReport();
        Assert.Equal(new ApiUsageSummary(33, 7, 40, 2, 1), report.Speech);
        Assert.Empty(report.Text);
        var requests = new ApiUsageStore(paths).GetRequestHistory();
        Assert.Equal(3, requests.Count);
        var response = Assert.Single(requests, request => request.TotalTokens == 40);
        Assert.Equal("example.wav", response.Target);
        Assert.Equal(ApiRequestOutcome.Response, response.Outcome);
        Assert.Contains(requests, request => request.Outcome == ApiRequestOutcome.Uncertain && request.TotalTokens is null);
    }

    [Fact]
    public void Old_aggregates_remain_without_inventing_request_details()
    {
        paths.EnsureDirectories();
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(paths.DataRoot, "api-usage.db"), Pooling = false }.ToString()))
        {
            connection.Open();
            using var seed = connection.CreateCommand();
            seed.CommandText = """
                CREATE TABLE text_usage (purpose INTEGER PRIMARY KEY, responses INTEGER, reported INTEGER,
                    input_tokens INTEGER, output_tokens INTEGER, total_tokens INTEGER);
                INSERT INTO text_usage VALUES (1,2,2,300,400,700);
                """;
            seed.ExecuteNonQuery();
        }
        var usage = new ApiUsageStore(paths);
        Assert.Empty(usage.GetRequestHistory());
        Assert.Equal(2, usage.GetReport().SummaryOnlyTextResponses);
        usage.RecordText(TextUsagePurpose.MeetingExtract, null, "fixture", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(2), 200,
            ApiRequestOutcome.Response, """{"usage":{"prompt_tokens":20,"completion_tokens":30,"total_tokens":50}}""");

        var reopened = new ApiUsageStore(paths);
        var report = reopened.GetReport();
        Assert.Equal(new ApiUsageSummary(320, 430, 750, 3, 3), report.Text[TextUsagePurpose.MeetingExtract]);
        Assert.Equal(2, report.SummaryOnlyTextResponses);
        Assert.Equal(50, Assert.Single(reopened.GetRequestHistory()).TotalTokens);
    }

    [Theory]
    [InlineData("""{"usage":{"prompt_tokens":20,"completion_tokens":2,"prompt_cache_hit_tokens":7}}""", 7L)]
    [InlineData("""{"usage":{"prompt_tokens":20,"completion_tokens":2,"prompt_tokens_details":{"cached_tokens":0}}}""", 0L)]
    [InlineData("""{"usage":{"prompt_tokens":20,"completion_tokens":2}}""", null)]
    public void Records_reported_cache_hits_in_request_history(string response, long? expectedHits)
    {
        var usage = new ApiUsageStore(paths);
        usage.RecordText(TextUsagePurpose.MeetingExtract, null, "fixture-model", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1),
            200, ApiRequestOutcome.Response, response);

        var request = Assert.Single(usage.GetRequestHistory());
        Assert.Equal("fixture-model", request.Model);
        Assert.Equal(20, request.InputTokens);
        Assert.Equal(2, request.OutputTokens);
        Assert.Equal(expectedHits, request.CachedTokens);
    }

    public void Dispose()
    {
        if (Directory.Exists(paths.DataRoot)) Directory.Delete(paths.DataRoot, recursive: true);
    }
}
