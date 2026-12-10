using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace MeetingAudioAgent.App.Diagnostics;

internal enum SupportEventSource { Ui, Domain, Task, SessionEnding, SpeakerReview, SpeechTest, WebRequest, WebSurface }

internal sealed record SupportEvent(DateTimeOffset At, SupportEventSource Source, string? ExceptionType, int? ErrorCode, string[] Frames);

internal static class SupportEvents
{
    private const string FileName = "support-events.log";
    private const int MaximumEvents = 120;

    internal static void Write(string appLogPath, SupportEventSource source, Exception? error, bool enqueue = false)
    {
        var type = error?.GetType().FullName;
        var frames = error is null ? [] : new StackTrace(error, false).GetFrames()
            .Select(frame => FrameName(frame.GetMethod()))
            .OfType<string>().Take(10).ToArray();
        var entry = new SupportEvent(DateTimeOffset.UtcNow, source, SafeType(type) ? type : null, error?.HResult, frames);
        var path = Path.Combine(Path.GetDirectoryName(appLogPath)!, FileName);
        var line = JsonSerializer.Serialize(entry) + "\n";
        if (enqueue) AppLog.EnqueueLine(path, line);
        else AppLog.Save(path, line);
    }

    internal static (IReadOnlyList<SupportEvent> Events, object Coverage) Read(string root, CancellationToken ct)
    {
        var recent = new Queue<SupportEvent>(MaximumEvents);
        var files = new List<object>();
        var omitted = 0;
        var ignored = 0;
        foreach (var name in new[] { FileName + ".1", FileName })
        {
            var window = SupportLogWindow.Read(root, name, ct);
            files.Add(new { name, window.File.State, window.File.Bytes, window.File.LastModifiedUtc, window.TailOnly });
            using var reader = new StringReader(window.Text);
            while (reader.ReadLine() is { } row)
            {
                ct.ThrowIfCancellationRequested();
                SupportEvent? entry = null;
                if (row.Length <= 4096)
                {
                    try { entry = JsonSerializer.Deserialize<SupportEvent>(row); }
                    catch (JsonException) { }
                }
                if (entry is null || entry.At == default || !Enum.IsDefined(entry.Source))
                {
                    ignored++;
                    continue;
                }
                if (recent.Count == MaximumEvents)
                {
                    recent.Dequeue();
                    omitted++;
                }
                recent.Enqueue(entry with
                {
                    At = entry.At.ToUniversalTime(),
                    ExceptionType = SafeType(entry.ExceptionType) ? entry.ExceptionType : null,
                    Frames = (entry.Frames ?? []).Where(frame => frame is not null
                        && frame.StartsWith("MeetingAudioAgent.", StringComparison.Ordinal) && IsSymbol(frame)).Take(10).ToArray()
                });
            }
        }
        return (recent.OrderBy(item => item.At).ToArray(), new { maximumEvents = MaximumEvents, omitted, ignored, files });
    }

    private static string? FrameName(MethodBase? method)
    {
        var type = method?.DeclaringType;
        if (type?.Assembly.GetName().Name?.StartsWith("MeetingAudioAgent.", StringComparison.Ordinal) != true) return null;
        var name = type.FullName + "." + method!.Name;
        return IsSymbol(name) ? name : null;
    }

    private static bool SafeType(string? value) => value is not null && IsSymbol(value) &&
        (value.StartsWith("System.", StringComparison.Ordinal) || value.StartsWith("MeetingAudioAgent.", StringComparison.Ordinal)
            || value == "Microsoft.Data.Sqlite.SqliteException");

    private static bool IsSymbol(string text) => text.Length <= 180
        && text.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '+' or '<' or '>' or '`' or '|');
}
