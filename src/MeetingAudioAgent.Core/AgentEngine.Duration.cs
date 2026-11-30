using System.Collections.Concurrent;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    private readonly ConcurrentDictionary<string, (long? Milliseconds, DateTimeOffset RetryAfterUtc)> durationProbes = new(StringComparer.OrdinalIgnoreCase);

    private async Task<long?> ProbeDurationAsync(string path, string version, CancellationToken ct)
    {
        var key = path + "|" + version;
        if (durationProbes.TryGetValue(key, out var cached) && (cached.Milliseconds.HasValue || cached.RetryAfterUtc > DateTimeOffset.UtcNow))
            return cached.Milliseconds;

        var duration = File.Exists(path)
            ? await Task.Run(() => AudioDurationProbe.ReadAsync(path, paths, settings, ct), ct).ConfigureAwait(false) : null;
        if (durationProbes.Count >= 256) durationProbes.Clear();
        durationProbes[key] = (duration, DateTimeOffset.UtcNow.AddMinutes(1));
        return duration;
    }

    private async Task<long?> ProbeWaitingDurationAsync(SourceVersion source, CancellationToken ct)
    {
        if (source.Length == 0) return null;
        var version = FormattableString.Invariant($"{source.FileIdentity}:{source.Length}:{source.LastWriteUtc.UtcTicks}:{source.Sha256}");
        var measured = await ProbeDurationAsync(source.Path, version, ct).ConfigureAwait(false);
        if (!measured.HasValue) return null;
        try
        {
            // The file may still resume recording. Display metadata only for the version we just read.
            return SourceSnapshot.SameVersion(source, SourceSnapshot.CaptureVersion(source.Path)) ? measured : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private Task<long?> SnapshotDurationAsync(Recording recording, CancellationToken ct) =>
        recording.DurationMs is { } duration ? Task.FromResult<long?>(duration)
        : recording.SnapshotPath is { } path ? ProbeDurationAsync(path, recording.ContentHash ?? path, ct) : Task.FromResult<long?>(null);

    private async Task<bool> ProbeLegacySnapshotsAsync(IEnumerable<Recording> recordings, CancellationToken ct)
    {
        // Previous installations may have retained snapshots outside the current input folders.
        var changed = false;
        foreach (var recording in recordings.Where(r => r.State == RecordingState.Ready && r.DurationMs is null && r.SnapshotPath is not null))
        {
            ct.ThrowIfCancellationRequested();
            if (await SnapshotDurationAsync(recording, ct).ConfigureAwait(false) is { } duration)
            {
                await scanGate.WaitAsync(ct).ConfigureAwait(false);
                try { changed |= store.TrySaveScannedDuration(recording, duration); }
                finally { scanGate.Release(); }
            }
        }
        return changed;
    }
}
