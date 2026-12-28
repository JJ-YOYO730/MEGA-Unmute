namespace MeetingAudioAgent.Core.TextProcessing;

/// <summary>Aggregates request rows only. Missing totals and earlier aggregate-only records are never imputed.</summary>
public sealed record ApiUsageGroup(Guid? RecordingId, string? RecordingName, DateOnly? RequestDay,
    DateTimeOffset LastRequestUtc, long? SpeechTokens, long? TextTokens, long? TotalTokens,
    int ReportedTotals, int Requests, int Rejected, int Uncertain, int InProgress)
{
    public bool Includes(ApiUsageRequest request, TimeZoneInfo zone) => RecordingId is { } id
        ? request.RecordingId == id
        : RequestDay == LocalDay(request, zone);

    public static IReadOnlyList<ApiUsageGroup> ByRecording(IEnumerable<ApiUsageRequest> history) =>
        history.Where(request => request.RecordingId is not null).GroupBy(request => request.RecordingId)
            .Select(group => Summarize(group, group.Key, group.First().Target, null))
            .OrderByDescending(group => group.LastRequestUtc).ToArray();

    public static IReadOnlyList<ApiUsageGroup> ByDay(IEnumerable<ApiUsageRequest> history, TimeZoneInfo zone) =>
        history.GroupBy(request => LocalDay(request, zone)).Select(group => Summarize(group, null, null, group.Key))
            .OrderByDescending(group => group.RequestDay).ToArray();

    private static DateOnly LocalDay(ApiUsageRequest request, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(request.StartedUtc, zone).DateTime);

    private static ApiUsageGroup Summarize(IEnumerable<ApiUsageRequest> rows, Guid? id, string? name, DateOnly? day)
    {
        var latest = DateTimeOffset.MinValue;
        long? speech = null, text = null, total = null;
        int reported = 0, requests = 0, rejected = 0, uncertain = 0, pending = 0;
        foreach (var row in rows)
        {
            ++requests;
            if (row.StartedUtc > latest) latest = row.StartedUtc;
            switch (row.Outcome)
            {
                case ApiRequestOutcome.Rejected: ++rejected; break;
                case ApiRequestOutcome.Uncertain: ++uncertain; break;
                case ApiRequestOutcome.InProgress: ++pending; break;
            }
            // Rejections with reported usage still count. Only sum full per-request totals,
            // never pair an input-only row with an unrelated output-only row.
            if (row.TotalTokens is not { } count) continue;
            ++reported;
            total = (total ?? 0) + count;
            if (row.Purpose is null) speech = (speech ?? 0) + count;
            else text = (text ?? 0) + count;
        }
        return new(id, name, day, latest, speech, text, total, reported, requests, rejected, uncertain, pending);
    }
}
