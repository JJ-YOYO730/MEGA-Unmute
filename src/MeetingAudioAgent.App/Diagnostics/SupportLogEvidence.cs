using System.Globalization;
using System.IO;

namespace MeetingAudioAgent.App.Diagnostics;

internal sealed record SupportLogObservation(DateTimeOffset AtUtc, string Log, string Activity, string? ExceptionKind, int? HttpStatus);

internal static class SupportLogEvidence
{
    private const int ObservationLimit = 100;

    internal static (IReadOnlyList<SupportLogObservation> Observations, object Coverage) Read(
        string dataRoot, string cacheRoot, CancellationToken ct)
    {
        var logs = new[]
        {
            (dataRoot, "app-errors.log"),
            (dataRoot, "scan-errors.log"),
            (dataRoot, "minutes-recovery.log"),
            (cacheRoot, "web-ui.log")
        };
        var records = new List<SupportLogObservation>();
        var coverage = new List<object>();
        foreach (var (root, name) in logs)
        {
            foreach (var file in new[] { name + ".1", name })
            {
                var window = SupportLogWindow.Read(root, file, ct);
                var before = records.Count;
                using var reader = new StringReader(window.Text);
                while (reader.ReadLine() is { } line)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Parse(name, line) is { } observation) records.Add(observation);
                }
                coverage.Add(new { name = file, window.File.State, window.File.Bytes, window.File.LastModifiedUtc, window.TailOnly,
                    recognized = records.Count - before });
            }
        }

        return (records.OrderByDescending(record => record.AtUtc).Take(ObservationLimit).Reverse().ToArray(),
            new { maximumObservations = ObservationLimit, omitted = Math.Max(0, records.Count - ObservationLimit), files = coverage });
    }

    private static SupportLogObservation? Parse(string log, string line)
    {
        var split = line.IndexOf(' ');
        if (split is < 20 or > 40 || !DateTimeOffset.TryParseExact(line.AsSpan(0, split), "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var at)) return null;

        var message = line[(split + 1)..];
        string? activity;
        switch (log)
        {
            case "app-errors.log":
                var colon = message.IndexOf(": ", StringComparison.Ordinal);
                if (colon is < 1 or > 32) return null;
                activity = message[..colon] switch
                {
                    "UI" => "UiFailure",
                    "Domain" => "UnhandledException",
                    "Task" => "TaskFailure",
                    "SessionEnding.Prepare" => "SessionEndingPrepare",
                    "SessionEnding.Stop" => "SessionEndingStop",
                    "SpeakerReview" => "SpeakerReviewFailure",
                    "SpeechTest" => "SpeechConnectionTestFailure",
                    "TextTest" => "TextConnectionTestFailure",
                    _ => null
                };
                message = message[(colon + 2)..];
                break;
            case "scan-errors.log":
                activity = "ScanFailure";
                break;
            case "minutes-recovery.log":
                activity = "MinutesRecoveryFailure";
                break;
            default:
                if (message.StartsWith("surface failed: ", StringComparison.Ordinal))
                    activity = "WebSurfaceFailure";
                else if (message.StartsWith("call failed: ", StringComparison.Ordinal))
                    activity = "WebRequestFailure";
                else return null;
                message = message[(message.IndexOf(':') + 2)..];
                break;
        }
        if (activity is null) return null;

        var status = activity is "SpeechConnectionTestFailure" or "TextConnectionTestFailure"
            ? ParseStatus(message) : null;
        return new(at.ToUniversalTime(), log, activity, ParseException(message), status);
    }

    private static int? ParseStatus(string message)
    {
        if (message.StartsWith("服务返回 HTTP ", StringComparison.Ordinal))
            message = message["服务返回 ".Length..];
        if (message.Length < 8 || !message.StartsWith("HTTP ", StringComparison.Ordinal)
            || message.Length > 8 && char.IsAsciiDigit(message[8])) return null;
        return int.TryParse(message.AsSpan(5, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var code)
            && code is >= 100 and <= 599 ? code : null;
    }

    private static string? ParseException(string message)
    {
        var end = message.AsSpan().IndexOfAny(' ', ':', '\r');
        var type = end >= 0 ? message[..end] : message;
        return type[(type.LastIndexOf('.') + 1)..] switch
        {
            "HttpRequestException" => "HttpRequestException",
            "OperationCanceledException" => "OperationCanceledException",
            "TaskCanceledException" => "TaskCanceledException",
            "TimeoutException" => "TimeoutException",
            "SocketException" => "SocketException",
            "IOException" => "IOException",
            "FileNotFoundException" => "FileNotFoundException",
            "DirectoryNotFoundException" => "DirectoryNotFoundException",
            "UnauthorizedAccessException" => "UnauthorizedAccessException",
            "InvalidOperationException" => "InvalidOperationException",
            "ArgumentException" => "ArgumentException",
            "InvalidDataException" => "InvalidDataException",
            "JsonException" => "JsonException",
            "SqliteException" => "SqliteException",
            "COMException" => "COMException",
            _ => null
        };
    }
}
