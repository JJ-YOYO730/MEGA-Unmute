using System.Text;
using System.Threading.Channels;
using MeetingAudioAgent.App.Diagnostics;
namespace MeetingAudioAgent.App;
internal static class AppLog
{
    internal static string? PathName;
    private static readonly object Gate = new();
    private static readonly Channel<(string Path, string Text)> Queue = Channel.CreateBounded<(string, string)>(256);
    private static readonly Lazy<Task> Worker = new(() => Task.Run(async () => {
        await foreach (var entry in Queue.Reader.ReadAllAsync()) Save(entry.Path, entry.Text);
    }));
    internal static void Write(string source, object error)
    {
        if (PathName is not { } path) return;
        Save(path, $"{DateTimeOffset.Now:O} {source}: {error}\n");
        var diagnosticSource = source switch
        {
            "UI" => SupportEventSource.Ui,
            "Domain" => SupportEventSource.Domain,
            "Task" => SupportEventSource.Task,
            "SessionEnding.Prepare" or "SessionEnding.Stop" => SupportEventSource.SessionEnding,
            "SpeakerReview" => SupportEventSource.SpeakerReview,
            "SpeechTest" => SupportEventSource.SpeechTest,
            _ => (SupportEventSource?)null
        };
        if (diagnosticSource.HasValue) SupportEvents.Write(path, diagnosticSource.Value, error as Exception);
    }
    internal static void RecordSupportEvent(SupportEventSource source, Exception? error = null)
    {
        if (PathName is { } path) SupportEvents.Write(path, source, error, enqueue: true);
    }
    internal static void Enqueue(string path, string text) => EnqueueLine(path, $"{DateTimeOffset.Now:O} {text}\n");
    internal static void EnqueueLine(string path, string line)
    {
        _ = Worker.Value;
        Queue.Writer.TryWrite((path, line));
    }
    internal static void Save(string path, string text)
    {
        try
        {
            lock (Gate)
            {
                const int limit = 2 * 1024 * 1024;
                var bytes = Encoding.UTF8.GetBytes(text);
                if (bytes.Length > limit) bytes = bytes[..limit];
                if (File.Exists(path) && new FileInfo(path).Length + bytes.Length > limit) File.Move(path, path + ".1", true);
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(bytes);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
