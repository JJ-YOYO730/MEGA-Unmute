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
        Assert.Equal(recording.Id, response.RecordingId);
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

    [Fact]
    public void Per_meeting_joins_recording_ids_not_titles_and_excludes_unassociated_requests()
    {
        var storage = new SqliteRepository(paths);
        storage.Initialize();
        var at = new DateTimeOffset(2026, 12, 1, 16, 1, 0, TimeSpan.Zero);
        var usage = new ApiUsageStore(paths);
        Guid AddRecording(int tokens)
        {
            var recording = storage.SaveRecording(new(Guid.NewGuid(), "same.wav", null, null, "fixture", RecordingState.Completed));
            var chunk = new Chunk(Guid.NewGuid(), recording.Id, 0, "fixture", "same.wav", 0, 1, 16000, "test");
            storage.SaveChunk(chunk);
            storage.SaveAttempt(new(Guid.NewGuid(), chunk.Id, 1, AttemptState.Completed, at, HttpStatus: 200,
                UsageJson: $$"""{"total_tokens":{{tokens}}}"""));
            return recording.Id;
        }
        var first = AddRecording(9);
        var second = AddRecording(14);
        var context = new TextUsageContext(Guid.NewGuid(), first.ToString());
        usage.RecordText(TextUsagePurpose.MeetingWhole, context, "model-A", at.AddDays(1), TimeSpan.Zero,
            200, ApiRequestOutcome.Response, """{"usage":{"prompt_tokens":1,"completion_tokens":2}}""");
        usage.RecordText(TextUsagePurpose.MeetingMerge, context, "model-B", at, TimeSpan.Zero,
            429, ApiRequestOutcome.Rejected, null);
        usage.RecordText(TextUsagePurpose.ConnectionTest, null, "probe", at, TimeSpan.Zero,
            200, ApiRequestOutcome.Response, """{"usage":{"total_tokens":5}}""");
        var (report, rows) = usage.GetSnapshot();
        Assert.Equal(usage.GetReport().Speech, report.Speech);
        Assert.Equal(new ApiUsageSummary(null, null, 23, 2, 2), report.Speech);
        Assert.Equal(3, report.Text[TextUsagePurpose.MeetingWhole].TotalTokens);
        Assert.Equal(usage.GetRequestHistory(), rows);
        Assert.Equal(5, rows.Count);
        var meetings = ApiUsageGroup.ByRecording(rows);
        Assert.Equal(2, meetings.Count);
        var meeting = meetings[0];
        Assert.Equal(first, meeting.RecordingId);
        Assert.Equal(second, meetings[1].RecordingId);
        Assert.Equal(meeting.RecordingName, meetings[1].RecordingName);
        Assert.Equal(9, meeting.SpeechTokens);
        Assert.Equal(3, meeting.TextTokens);
        Assert.Equal(12, meeting.TotalTokens);
        Assert.Equal(1, meeting.Rejected);
        Assert.Equal(2, meeting.ReportedTotals);
        Assert.Equal(3, meeting.Requests);
        Assert.Equal(3, rows.Count(row => meeting.Includes(row, TimeZoneInfo.Utc)));
        Assert.Equal(14, meetings[1].TotalTokens);
        Assert.Null(meetings[1].TextTokens);
        Assert.Equal(5, ApiUsageGroup.ByDay(rows, TimeZoneInfo.Utc).Sum(day => day.Requests));
    }

    [Fact]
    public void Per_day_uses_request_local_date_and_reports_partial_unknown_and_zero_totals_separately()
    {
        var usage = new ApiUsageStore(paths);
        var zone = TimeZoneInfo.CreateCustomTimeZone("test+8", TimeSpan.FromHours(8), "test+8", "test+8");
        var before = new DateTimeOffset(2026, 12, 1, 15, 59, 59, TimeSpan.Zero);
        var after = before.AddSeconds(1);
        void Record(DateTimeOffset time, ApiRequestOutcome outcome, string? response) =>
            usage.RecordText(TextUsagePurpose.DayDigest, new(Guid.NewGuid(), "Asia/Shanghai|2026-11-01"),
                "model", time, TimeSpan.Zero, 200, outcome, response);
        Record(before, ApiRequestOutcome.Response, """{"usage":{"prompt_tokens":32}}""");
        Record(before, ApiRequestOutcome.Response, """{"usage":{"completion_tokens":5}}""");
        Record(after, ApiRequestOutcome.Uncertain, """{"usage":{"total_tokens":0}}""");
        Record(after, ApiRequestOutcome.InProgress, null);
        var rows = usage.GetRequestHistory();
        Assert.Empty(ApiUsageGroup.ByRecording(rows));
        var days = ApiUsageGroup.ByDay(rows, zone);
        Assert.Equal(2, days.Count);
        Assert.Equal(new DateOnly(2026, 12, 2), days[0].RequestDay);
        Assert.Equal(0, days[0].TotalTokens);
        Assert.Equal(1, days[0].ReportedTotals);
        Assert.Equal(1, days[0].Uncertain);
        Assert.Equal(1, days[0].InProgress);
        Assert.Equal(2, rows.Count(row => days[0].Includes(row, zone)));
        Assert.Null(days[1].TotalTokens);
        Assert.Equal(0, days[1].ReportedTotals);
        Assert.Equal(4, Assert.Single(ApiUsageGroup.ByDay(rows, TimeZoneInfo.Utc)).Requests);
    }

    public void Dispose()
    {
        if (Directory.Exists(paths.DataRoot)) Directory.Delete(paths.DataRoot, recursive: true);
    }
}
