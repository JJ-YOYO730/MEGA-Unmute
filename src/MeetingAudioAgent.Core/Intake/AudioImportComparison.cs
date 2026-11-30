using System.Text.Json;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core.Intake;

internal sealed class AudioImportComparison(IEnumerable<Recording> library, string cache, Func<string> resolveDecoder)
{
    private readonly List<Recording> library = library.Where(recording => recording.ContentHash is not null).ToList();
    private readonly Dictionary<string, AudioImportFingerprint?> fingerprints = new(StringComparer.Ordinal);
    private readonly HashSet<string> unavailable = new(StringComparer.Ordinal);

    public int UnavailableCount => unavailable.Count;

    public void Remember(Recording recording)
    {
        if (library.All(existing => existing.Id != recording.Id)) library.Add(recording);
    }

    public async Task<IReadOnlyList<AudioImportMatch>> CompareAsync(string file, Guid id, SnapshotResult source, CancellationToken ct)
    {
        var possible = library.Where(existing => existing.Id != id).ToArray();
        var identical = possible.FirstOrDefault(existing => existing.ContentHash == source.Sha256);
        if (identical is not null) return [Match(identical, AudioImportMatchKind.Identical)];
        if (possible.Length == 0) return [];

        var input = await GetFingerprintAsync(source.Sha256, source.SnapshotPath, ct).ConfigureAwait(false);
        if (input is null) return [];
        var suspected = new List<AudioImportMatch>();
        foreach (var existing in possible)
        {
            ct.ThrowIfCancellationRequested();
            var fingerprint = await GetFingerprintAsync(existing.ContentHash!, existing.SnapshotPath, ct).ConfigureAwait(false);
            if (fingerprint is null) continue;
            if (input.ExactHash == fingerprint.ExactHash && File.Exists(existing.SnapshotPath))
                return [Match(existing, AudioImportMatchKind.Identical)];
            if (input.FindOverlap(fingerprint, ct) is { } overlap)
                suspected.Add(Match(existing, AudioImportMatchKind.SuspectedOverlap, overlap));
        }
        return suspected;

        AudioImportMatch Match(Recording existing, AudioImportMatchKind kind, TimeSpan? shared = null) =>
            new(file, existing.Id, existing.Name, kind, shared);
    }

    private async Task<AudioImportFingerprint?> GetFingerprintAsync(string hash, string? snapshot, CancellationToken ct)
    {
        if (fingerprints.TryGetValue(hash, out var cached)) return cached;
        var cacheFile = Path.Combine(cache, hash + ".json");
        try
        {
            if (File.Exists(cacheFile))
            {
                var data = JsonSerializer.Deserialize<AudioImportFingerprint>(await File.ReadAllTextAsync(cacheFile, ct).ConfigureAwait(false));
                if (data is { ExactHash.Length: 64, Frames: not null } && data.Frames.Length % 2 == 0)
                    return fingerprints[hash] = data;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }

        if (!File.Exists(snapshot)) { unavailable.Add(hash); return fingerprints[hash] = null; }
        AudioImportFingerprint? value = null;
        string? temporary = null;
        try
        {
            try { value = AudioImportFingerprint.Read(snapshot, ct); }
            catch (InvalidDataException)
            {
                Directory.CreateDirectory(cache);
                temporary = Path.Combine(cache, Guid.NewGuid().ToString("N") + ".wav");
                await AudioService.DecodeWaveAsync(resolveDecoder(), snapshot, temporary, ct,
                    preserveChannels: true, preserveSampleRate: true).ConfigureAwait(false);
                value = AudioImportFingerprint.Read(temporary, ct);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception or OverflowException)
        {
            unavailable.Add(hash);
        }
        finally
        {
            if (temporary is not null) try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        if (value is not null)
            try { AtomicFile.WriteAllText(cacheFile, JsonSerializer.Serialize(value)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return fingerprints[hash] = value;
    }
}
