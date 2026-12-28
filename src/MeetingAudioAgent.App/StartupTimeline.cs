using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace MeetingAudioAgent.App;

/// <summary>Elapsed-time marks since process start; reported by the diagnostic UI tour.</summary>
internal static class StartupTimeline
{
    private static readonly List<(string Name, double Ms)> marks = [];
    internal static void Mark(string name)
    {
        using var process = Process.GetCurrentProcess();
        var elapsed = (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMilliseconds;
        lock (marks) marks.Add((name, Math.Round(elapsed, 1)));
    }
    // Optional one-launch diagnostics. No paths, account information, audio or user content.
    internal static async Task WriteIfEnabledAsync(string cache)
    {
        if (Environment.GetEnvironmentVariable("UNMUTE_CAPTURE_TIMINGS") != "1") return;
        try
        {
            Directory.CreateDirectory(cache);
            using var process = Process.GetCurrentProcess();
            var metrics = new
            {
                version = typeof(App).Assembly.GetName().Version?.ToString(),
                process = process.Id,
                recordedUtc = DateTimeOffset.UtcNow,
                timings = Marks.Select(mark => new { mark.Name, mark.Ms }),
                allocatedBytes = GC.GetTotalAllocatedBytes(),
                managedBytes = GC.GetTotalMemory(false),
                privateBytes = process.PrivateMemorySize64
            };
            await File.WriteAllTextAsync(Path.Combine(cache, "startup-timing.json"), JsonSerializer.Serialize(metrics)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Debug.WriteLine("Startup diagnostic not available: " + error.GetType().Name);
        }
    }

    internal static IReadOnlyList<(string Name, double Ms)> Marks { get { lock (marks) return marks.ToArray(); } }
}
