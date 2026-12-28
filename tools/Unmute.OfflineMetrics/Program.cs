using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MeetingAudioAgent.App;
using MeetingAudioAgent.Core.Settings;
using Microsoft.Data.Sqlite;

// Run only against a stable, uncredentialed, offline snapshot. Report counts and timings, never meeting content.
var replay = args.Length == 3 && args[2] == "--export-replay";
if (args.Length != 2 && !replay || !Directory.Exists(args[0]) || File.Exists(args[1]))
    throw new ArgumentException("Usage: Unmute.OfflineMetrics <offline snapshot folder> <new JSON report> [--export-replay]");
var snapshot = Path.GetFullPath(args[0]);
if (!File.Exists(Path.Combine(snapshot, ".unmute-test-copy"))
    || Directory.EnumerateFiles(snapshot, "*.dpapi").Any()
    || Directory.EnumerateFiles(snapshot, "*.db-wal").Any(f => new FileInfo(f).Length > 0))
    throw new InvalidOperationException("A marked offline database snapshot without credentials or pending WAL files is required.");
// Review mode deliberately does not start capture or read its preferences.
// Reproduce only the stored page-attribution switch. No device, key or learning.
const string labelMarker = ".unmute-page-labels-enabled";
var enablePageLabels = File.Exists(Path.Combine(snapshot, labelMarker));
void ApplyLabels(AppServices app)
{
    app.Engine.SetDingTalkSpeakerLabelsEnabled(enablePageLabels);
    app.Engine.SetMeetingPageSpeakerLabelsEnabled(enablePageLabels);
}
var temp = Path.Combine(Path.GetTempPath(), "UnmuteMetrics", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);
try
{
    foreach (var name in new[] { "agent.db", "meetings.db", "voices.db", "assistant.db", "settings.json" })
        if (File.Exists(Path.Combine(snapshot, name))) File.Copy(Path.Combine(snapshot, name), Path.Combine(temp, name));

    var paths = new AppPaths(temp);
    using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.MeetingsDatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
    {
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM jobs WHERE state IN (1,2)";
        if ((long)cmd.ExecuteScalar()! != 0) throw new InvalidOperationException("Active jobs in snapshot");
    }
    var settings = new SettingsService(paths).Load();
    settings.OutputDirectory = Path.Combine(temp, "exports");
    using var process = Process.GetCurrentProcess();
    var results = new List<object>();
    var counts = new Dictionary<string, int>();
    async Task Measure(string name, Func<Task> action)
    {
        var allocated = GC.GetTotalAllocatedBytes();
        var cpu = process.TotalProcessorTime;
        var read = IO.Read(process);
        var begin = Stopwatch.GetTimestamp();
        await action();
        var duration = Stopwatch.GetElapsedTime(begin);
        results.Add(new { name, ms = Math.Round(duration.TotalMilliseconds, 2), cpuMs = Math.Round((process.TotalProcessorTime - cpu).TotalMilliseconds, 2),
            readBytes = IO.Read(process) - read, allocatedBytes = GC.GetTotalAllocatedBytes() - allocated });
    }

    var hashes = new Dictionary<string,string>();
    await using (var services = new AppServices(paths, settings, reviewOnly: true, calendarOffline: true))
    {
        ApplyLabels(services);
        await Measure("initialize", () => services.Meetings.InitializeAsync());
        // Allow the startup source monitor to drain before measuring steady-state reads.
        await Task.Delay(3500);
        var all = await services.Meetings.GetMeetingSummariesAsync();
        var last = all.Where(m => m.StartUtc.HasValue && m.HasMinutes).MaxBy(m => m.StartUtc)?.StartUtc ?? DateTimeOffset.UtcNow;
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(last, TimeZoneInfo.FindSystemTimeZoneById(settings.MeetingsTimeZoneId)).DateTime);
        var emptyDay = day.AddDays(20);
        string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

        for (var i = 0; i < 5; ++i)
        {
            await Measure("empty-day", async () => counts["empty"] = (await services.Meetings.GetDayAsync(emptyDay)).Meetings.Count);
            await Measure("recent-day", async () => counts["recent"] = (await services.Meetings.GetDayAsync(day)).Meetings.Count);
            await Measure("recordings", async () => counts["recordings"] = (await services.Engine.GetRecordingsAsync()).Count);
            await Measure("summaries", async () => counts["summaries"] = (await services.Meetings.GetMeetingSummariesAsync()).Count);
            await Measure("follow-up", async () => counts["tasks"] = (await services.FollowUps.GetCenterAsync()).Tasks.Count);
        }
        hashes["summaries"] = Hash((await services.Meetings.GetMeetingSummariesAsync()).Select(x => new {x.Id, x.StartUtc, x.Title, x.CurrentVersionId, x.Status, x.HasMinutes}));
        hashes["day"] = Hash((await services.Meetings.GetDayAsync(day)).Meetings.Select(x=>new { x.Id,x.Title,x.Status,x.CurrentVersionId }));
        for (var i=0; i<4; i++)
            await Measure(i == 0 ? "lookup-first" : "lookup-repeat", async () =>
            {
                var reply = await services.FollowUps.AskAsync("安全");
                counts["hits"] = reply.Findings.Count;
                hashes["hits"] = Hash(reply.Findings.SelectMany(f => f.Evidence).Select(e => new {e.MeetingId, e.UtteranceId, e.OriginalText}));
            });
        foreach (var (label, term) in new[] { ("lookup-rare", "FTTI"), ("lookup-miss", "无匹配u398owcdefmcq"), ("timeline", "PAB结论变化") })
            for (var i = 0; i < 3; ++i)
                await Measure(i == 0 ? label : label + "-repeat", async () =>
                {
                    var reply = await services.FollowUps.AskAsync(term);
                    counts[label] = reply.Findings.Count;
                    hashes[label] = Hash(reply.Findings.SelectMany(f => f.Evidence).Select(e => new {e.MeetingId, e.UtteranceId, e.OriginalText}));
                });
    }
    await using (var reopened = new AppServices(paths, settings, reviewOnly: true, calendarOffline: true))
    {
        ApplyLabels(reopened);
        await Measure("reopen", () => reopened.Meetings.InitializeAsync());
        if ((await reopened.Meetings.GetMeetingSummariesAsync()).Count != counts["summaries"])
            throw new InvalidDataException("Meeting count changed after reopening the snapshot");
    }

    // Only with explicit opt-in: retain a clean database snapshot adjacent to the
    // local report to test reopening with another build. It contains private records.
    if (replay)
    {
        var destination = Path.GetFullPath(args[1]) + ".replay";
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("Refusing to overwrite an existing replay.");
        Directory.CreateDirectory(destination);
        SqliteConnection.ClearAllPools();
        foreach (var name in new[] { "agent.db", "meetings.db", "voices.db", "assistant.db", "settings.json" })
        {
            var file = Path.Combine(temp, name);
            if (!File.Exists(file)) continue;
            if (File.Exists(file + "-wal") && new FileInfo(file + "-wal").Length > 0)
                throw new InvalidDataException("Uncommitted SQLite pages remain. No replay marker was created.");
            File.Copy(file, Path.Combine(destination, name));
        }
        if (enablePageLabels) File.WriteAllText(Path.Combine(destination, labelMarker), "");
        File.WriteAllText(Path.Combine(destination, ".unmute-test-copy"), "Private offline replay. Do not share.");
    }

    var output = new { enablePageLabels, version = typeof(AppServices).Assembly.GetName().Version?.ToString(), counts, hashes, results };
    await using var report = new FileStream(args[1], FileMode.CreateNew, FileAccess.Write, FileShare.None);
    await JsonSerializer.SerializeAsync(report, output, new JsonSerializerOptions { WriteIndented = true });
    Console.WriteLine(JsonSerializer.Serialize(counts));
}
finally { Directory.Delete(temp, recursive: true); }

internal static class IO
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Counters { internal ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes; }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr handle, out Counters counters);
    internal static ulong Read(Process process) => GetProcessIoCounters(process.Handle, out var result)
        ? result.ReadBytes : throw new System.ComponentModel.Win32Exception();
}
