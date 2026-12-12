using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Export;
using MeetingAudioAgent.Core.Intake;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    internal sealed record PendingAudioMove(Guid Owner, SourceVersion Source, string Root, string Destination);
    internal string TranscriptOutputRoot(CaptureMetadata? capture) =>
        (useCaptureExportRoot ? capture?.ResultsDirectory : null) ?? settings.OutputDirectory;

    private string MoveDirectory => Path.Combine(paths.DataRoot, "pending-audio-moves");

    private static bool SafeAudioPath(string path, string root) =>
        Path.IsPathFullyQualified(path) && Path.IsPathFullyQualified(root) &&
        StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(path), PathPolicy.Normalize(path)) &&
        PathPolicy.IsWithinNormalized(Path.GetFullPath(path), root) &&
        !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)
            .Contains(UnifiedArchiveLayout.LegacyCleanupDirectoryName, StringComparer.OrdinalIgnoreCase);

    // Replay only a database update for an already completed rename. Never move a file based on
    // the journal alone, including when a crash preceded the actual rename.
    private void ReconcileAudioMoves(CancellationToken ct)
    {
        if (!Directory.Exists(MoveDirectory)) return;
        try
        {
            foreach (var path in Directory.EnumerateFiles(MoveDirectory, "*.json"))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (new FileInfo(path) is not { Length: > 0 and < 65536 } ||
                        JsonSerializer.Deserialize<PendingAudioMove>(File.ReadAllText(path)) is not { Source: { } source } move ||
                        string.IsNullOrWhiteSpace(move.Root) || string.IsNullOrWhiteSpace(source.Path) ||
                        string.IsNullOrWhiteSpace(move.Destination) || source.Sha256 is null ||
                        !Path.GetFileNameWithoutExtension(path).Equals(source.Id.ToString("N"), StringComparison.OrdinalIgnoreCase) ||
                        !SafeAudioPath(source.Path, move.Root) || !SafeAudioPath(move.Destination, move.Root))
                        throw new IOException("原始录音位置记录不完整。");
                    var owner = store.FindRecording(move.Owner);
                    var saved = store.GetSources(move.Owner).SingleOrDefault(item => item.Id == source.Id);
                    if (owner is null || saved is null || saved == (source with { Path = move.Destination }))
                    { File.Delete(path); continue; }
                    if (saved != source || !IsManagedSource(owner, source) || source.Sha256 != owner.ContentHash)
                        throw new IOException("原始录音来源已变化。");
                    if (SourceSnapshot.Verify(source)) { File.Delete(path); continue; }
                    if (!SourceSnapshot.Verify(source with { Path = move.Destination }))
                        throw new IOException("找不到校验一致的原始录音。");
                    store.UpdateSourcePath(move.Owner, source, move.Destination);
                    File.Delete(path);
                    PruneMeetingFolder(source.Path, move.Root);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or JsonException or ArgumentException)
                { Changed(null, "原始录音归档待核对，已保留恢复记录。" + ex.Message); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Changed(null, "暂时无法检查原始录音归档。" + ex.Message); }
    }

    private IEnumerable<(Guid Owner, SourceVersion Source)> ManagedAudioSources(Recording recording, string normalizedRoot)
    {
        var ids = recording.SegmentRecordingIds is { Count: > 0 } parts ? parts : [recording.Id];
        foreach (var id in ids)
        {
            var owner = id == recording.Id ? recording : store.GetRecording(id);
            foreach (var source in store.GetSources(id))
            {
                if (IsManagedSource(owner, source) && source.Sha256 is not null && source.Sha256 == owner.ContentHash &&
                    SafeAudioPath(source.Path, normalizedRoot)) yield return (id, source);
            }
        }
    }

    // A recording keeps its original root. New recordings use the same setting as imports.
    internal string MinutesOutputRoot(CaptureMetadata? capture) => TranscriptOutputRoot(capture);

    internal IEnumerable<string> ManagedArchivePaths(Guid id, string outputRoot)
    {
        if (!useCaptureExportRoot || store.FindRecording(id) is not { } recording) yield break;
        foreach (var item in ManagedAudioSources(recording, PathPolicy.Normalize(outputRoot)))
            yield return item.Source.Path;
    }

    private void RelocateOwnedRawAudio(Recording recording, string outputRoot, string targetFolder,
        DateTimeOffset? localStart, string title, CancellationToken ct)
    {
        if (recording.AudioRetiredAtUtc.HasValue || recording.CombinedRecordingId.HasValue) return;
        ReconcileAudioMoves(ct);
        var root = PathPolicy.Normalize(outputRoot);
        var owned = ManagedAudioSources(recording, root).ToLookup(item => item.Owner, item => item.Source);
        var parts = recording.SegmentRecordingIds is { Count: > 0 } segments ? segments : new[] { recording.Id };
        for (var i = 0; i < parts.Count; i++)
        {
            var owner = parts[i];
            var part = owner == recording.Id ? recording : store.GetRecording(owner);
            if (part.AudioRetiredAtUtc.HasValue) continue;
            int? number = parts.Count > 1 ? i + 1 : null;
            var source = owned[owner].FirstOrDefault();
            if (source is null)
            {
                if (settings.ArchiveImportedAudio && part.Capture is null && part.ContentHash is not null)
                    CopyImportedAudio(part, root, targetFolder, number, ct);
                continue;
            }
            var name = UnifiedArchiveLayout.RawAudioFileName(localStart, title, Path.GetExtension(source.Path), number);
            var destination = Path.Combine(targetFolder, name);
            if (StringComparer.OrdinalIgnoreCase.Equals(source.Path, destination))
            {
                if (!File.Exists(destination))
                    throw new IOException("原始录音文件缺失，请核对保存位置。");
                continue;
            }
            if (!SafeAudioPath(destination, root) || File.Exists(destination) || Directory.Exists(destination))
                throw new IOException("目标已有同名文件或超出归档目录，原始录音已保留原位。");
            var journal = Path.Combine(MoveDirectory, source.Id.ToString("N") + ".json");
            if (File.Exists(journal)) throw new IOException("上次归档尚待核对，请检查录音文件和权限。");
            AtomicFile.WriteAllText(journal, JsonSerializer.Serialize(new PendingAudioMove(owner, source, root, destination)));
            try { SourceSnapshot.RenameVerified(source, destination, ct); }
            catch
            {
                // The atomic rename did not succeed. A later refresh can start a fresh attempt.
                File.Delete(journal);
                throw;
            }
            store.UpdateSourcePath(owner, source, destination);
            File.Delete(journal);
            PruneMeetingFolder(source.Path, root);
        }
    }

    // Register exactly one verified managed copy per original recording in this root.
    // A matching name, title or even matching bytes never make an existing file ours.
    private void CopyImportedAudio(Recording recording, string root, string folder, int? number, CancellationToken ct)
    {
        var originals = store.GetSources(recording.Id).Where(s => !s.ArchivedCopy && !s.CapturedByUnmute &&
            s.Sha256 == recording.ContentHash && File.Exists(s.Path)).ToArray();
        if (originals.Length == 0)
            throw new IOException("未找到可复制的原始音频，请核对导入位置。");
        var source = originals.FirstOrDefault(SourceSnapshot.Verify)
            ?? throw new IOException("导入的原音有变动，未另存副本。");
        var name = UnifiedArchiveLayout.RawAudioFileName((DateOnly?)null, null, Path.GetExtension(source.Path), number);
        var destination = Path.Combine(folder, name);
        if (!SafeAudioPath(destination, root) || File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("归档中有同名文件，未覆盖原音。");
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var input = File.OpenRead(source.Path))
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[128 * 1024];
                int read;
                while ((read = input.Read(buffer)) != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                }
                output.Flush(true);
            }
            var copy = SourceSnapshot.CaptureVersion(temporary, includeHash: true, ct) with { ArchivedCopy = true };
            if (copy.Sha256 != recording.ContentHash || !SafeAudioPath(destination, root))
                throw new IOException("原音副本校验失败。");
            File.Move(temporary, destination);
            var saved = copy with { Path = destination };
            try { store.RegisterArchiveCopy(recording.Id, source, saved); }
            catch
            {
                if (SafeAudioPath(destination, root) && SourceSnapshot.Verify(saved)) File.Delete(destination);
                throw;
            }
        }
        finally { if (File.Exists(temporary) && SafeAudioPath(temporary, root)) File.Delete(temporary); }
    }

    private static void PruneMeetingFolder(string file, string root)
    {
        if (Path.GetDirectoryName(file) is not { } folder || Path.GetDirectoryName(folder) is not { } parent) return;
        var bucket = Path.GetRelativePath(root, parent);
        if (!UnifiedArchiveLayout.IsDayBucket(bucket) && bucket != UnifiedArchiveLayout.UnknownDate &&
            !(bucket.Length == 21 && bucket[10] == '至' && !bucket.Contains(Path.DirectorySeparatorChar))) return;
        UnifiedArchiveLayout.DeleteIfEmpty(folder);
        UnifiedArchiveLayout.DeleteEmptyBucket(root, bucket);
    }
}
