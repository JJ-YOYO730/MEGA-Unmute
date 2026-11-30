using System.Diagnostics;
using System.Globalization;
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
    private const int MaximumReadBytes = 256 * 1024;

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

    internal static IReadOnlyList<SupportEvent> Read(string root)
    {
        var path = Path.Combine(root, FileName);
        var recent = new Queue<SupportEvent>(MaximumEvents);
        foreach (var candidate in new[] { path + ".1", path })
        {
            try
            {
                using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var size = stream.Length;
                using var reader = new StreamReader(stream);
                if (size > MaximumReadBytes)
                {
                    stream.Seek(size - MaximumReadBytes, SeekOrigin.Begin);
                    reader.ReadLine();
                }
                while (reader.ReadLine() is { } row)
                {
                    if (row.Length > 4096) continue;
                    SupportEvent? entry;
                    try { entry = JsonSerializer.Deserialize<SupportEvent>(row); }
                    catch (JsonException) { continue; }
                    if (entry is null || entry.At == default || !Enum.IsDefined(entry.Source)) continue;
                    if (recent.Count == MaximumEvents) recent.Dequeue();
                    recent.Enqueue(entry with
                    {
                        ExceptionType = SafeType(entry.ExceptionType) ? entry.ExceptionType : null,
                        Frames = (entry.Frames ?? []).Where(frame => frame is not null
                            && frame.StartsWith("MeetingAudioAgent.", StringComparison.Ordinal) && IsSymbol(frame)).Take(10).ToArray()
                    });
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return recent.ToArray();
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
