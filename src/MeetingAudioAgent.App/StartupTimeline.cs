using System.Diagnostics;

namespace MeetingAudioAgent.App;

/// <summary>Elapsed-time marks since process start; reported by the diagnostic UI tour.</summary>
internal static class StartupTimeline
{
    private static readonly List<(string Name, double Ms)> marks = [];
    internal static void Mark(string name)
    {
        var elapsed = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
        lock (marks) marks.Add((name, Math.Round(elapsed, 1)));
    }
    internal static IReadOnlyList<(string Name, double Ms)> Marks { get { lock (marks) return marks.ToArray(); } }
}
