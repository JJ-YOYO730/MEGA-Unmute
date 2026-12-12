using System.Security.Cryptography;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    private static readonly TimeSpan FilteredAudioRetention = TimeSpan.FromDays(7);
    private static readonly TimeSpan DeletedRecordingRetention = TimeSpan.FromDays(30);
    private readonly TimeProvider libraryClock;
    private readonly bool maintainRecordingRetention;
    private readonly Action<string> recycleAudio;
    private DateTimeOffset nextLibraryMaintenanceUtc;
    private MeetingMinutesCoordinator? meetingsForLibrary;

    internal void ConnectMeetingLibrary(MeetingMinutesCoordinator coordinator) => meetingsForLibrary = coordinator;
    internal void DisconnectMeetingLibrary(MeetingMinutesCoordinator coordinator)
    {
        if (meetingsForLibrary == coordinator) meetingsForLibrary = null;
    }

    internal bool IsCombinedPart(Guid id) => store.FindRecording(id)?.CombinedRecordingId.HasValue == true;
    internal IReadOnlySet<Guid> ExcludedMeetingIds() => store.GetRecordingExclusions().Keys.ToHashSet();
    internal IReadOnlySet<Guid> RecordedMeetingIds() => store.GetRecordingIds();
    internal IReadOnlySet<Guid> DeletedMeetingIds() => store.RemovedMeetingIds();

    public RecordingVisibility GetRecordingVisibility(Guid recordingId) => store.GetRecordingExclusion(recordingId)?.Visibility
        ?? (store.RemovedMeetingIds().Contains(recordingId) ? RecordingVisibility.RecentlyDeleted : RecordingVisibility.Library);

    private void EnsureRecordingVisible(Guid id)
    {
        if (store.GetRecordingExclusion(id) is not null) throw new KeyNotFoundException("这条录音当前不在录音库");
    }

    public Task<IReadOnlyList<RecordingSummary>> GetExcludedRecordingsAsync(RecordingVisibility visibility, CancellationToken ct = default)
    {
        if (visibility == RecordingVisibility.Library) return GetRecordingsAsync(ct);
        ct.ThrowIfCancellationRequested();
        var now = libraryClock.GetUtcNow();
        var results = store.GetRecordingExclusions().Values
            .Where(entry => entry.Visibility == visibility && !entry.Purging
                && (visibility != RecordingVisibility.RecentlyDeleted || entry.RestoreRequested || entry.SinceUtc + DeletedRecordingRetention > now)
                && (entry.DeletionGroup is null || entry.DeletionGroup == entry.RecordingId))
            .OrderByDescending(entry => entry.SinceUtc)
            .Select(entry => (Entry: entry, Recording: store.FindRecording(entry.RecordingId)))
            .Where(item => item.Recording is not null)
            .Select(item => Summary(item.Recording!, exclusion: item.Entry)).ToArray();
        return Task.FromResult<IReadOnlyList<RecordingSummary>>(results);
    }

    public string? GetRecordingDeletionBlockReason(Guid recordingId)
    {
        var recording = store.FindRecording(recordingId);
        return recording is null ? "录音不存在" : DeletionBlockReason(recording, store.GetChunks(recordingId),
            meetingsForLibrary?.ProcessingMeetingIds());
    }

    private static string? DeletionBlockReason(Recording recording, IReadOnlyList<Chunk> chunks,
        IReadOnlySet<Guid>? minutesPending, bool checkCombined = true)
    {
        if (checkCombined && recording.CombinedRecordingId.HasValue) return "请从合并后的会议删除这段录音";
        if (recording.State == RecordingState.WaitingStable) return "录音文件可能仍在写入，等录音结束后再删除";
        if (recording.State is RecordingState.Queued or RecordingState.Preprocessing or RecordingState.Transcribing or RecordingState.Matching
            || chunks.Any(chunk => chunk.State is ChunkState.Requesting or ChunkState.ResponseSaved))
            return "转写正在排队或处理，结束后可以删除";
        if (minutesPending?.Contains(recording.Id) == true
            || recording.SegmentRecordingIds?.Any(id => minutesPending?.Contains(id) == true) == true)
            return "会议纪要正在排队或整理，结束后可以删除";
        return null;
    }

    public async Task DeleteRecordingsAsync(IEnumerable<Guid> recordingIds, bool recycleImportedAudio, CancellationToken ct = default)
    {
        var ids = recordingIds.Distinct().ToArray();
        if (ids.Length == 0) return;
        await scanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var exclusions = store.GetRecordingExclusions();
            var entries = new List<RecordingExclusion>();
            var now = libraryClock.GetUtcNow();
            void Commit(IReadOnlySet<Guid>? minutesPending)
            {
                var roots = ids.Select(id => store.FindRecording(id) ?? throw new KeyNotFoundException("录音不存在")).ToArray();
                var otherParents = roots.Any(root => root.SegmentRecordingIds is not null)
                    ? store.GetRecordings().SelectMany(parent => (parent.SegmentRecordingIds ?? []).Select(part => (Part: part, Parent: parent.Id)))
                        .ToLookup(link => link.Part, link => link.Parent) : null;
                var remainingOwners = new Dictionary<Guid, Guid>();
                foreach (var root in roots)
                {
                    var id = root.Id;
                    var members = GroupMembers(root).ToArray();
                    foreach (var item in members)
                    {
                        if (item.Id != id && otherParents![item.Id].Any(parent => parent != id))
                        {
                            // A different parent (possibly still restorable) needs the same original.
                            // Prefer a surviving live parent for the single legacy queue-owner field.
                            remainingOwners[item.Id] = otherParents[item.Id]
                                .OrderBy(parent => ids.Contains(parent) || exclusions.ContainsKey(parent)).ThenBy(parent => parent).First();
                            continue;
                        }
                        var prior = exclusions.GetValueOrDefault(item.Id);
                        if (prior?.Visibility == RecordingVisibility.RecentlyDeleted)
                            throw new InvalidOperationException("录音已在最近删除里");
                        if (DeletionBlockReason(item, store.GetChunks(item.Id), minutesPending, item.Id == id) is { } reason)
                            throw new InvalidOperationException(reason);
                        entries.Add(new(item.Id, RecordingVisibility.RecentlyDeleted, now)
                        {
                            FilteredAtUtc = prior?.FilteredAtUtc, FilterReason = prior?.FilterReason,
                            DeletionGroup = id, Audio = prior?.Audio ?? [],
                            RecycleSourceVersions = store.GetSources(item.Id)
                                .Where(source => recycleImportedAudio || IsManagedSource(item, source))
                                .ToDictionary(source => source.Id, SqliteRepository.SourceStamp)
                        });
                    }
                }
                store.SaveRecordingExclusions(entries.DistinctBy(entry => entry.RecordingId).ToArray(), remainingOwners);
            }

            await exportGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (meetingsForLibrary is { } meetings)
                    await meetings.ChangeRecordingVisibilityAsync(Commit, ct).ConfigureAwait(false);
                else Commit(null);
            }
            finally { exportGate.Release(); }
            NotifyVoiceAdvisoriesChanged(null);

            var protectedSources = ProtectedSources();
            foreach (var entry in entries.DistinctBy(entry => entry.RecordingId))
                await Task.Run(() => RecycleRecordingSources(entry, protectedSources), CancellationToken.None).ConfigureAwait(false);
        }
        finally { scanGate.Release(); }
        Changed();
    }

    private IEnumerable<Recording> GroupMembers(Recording root)
    {
        yield return root;
        foreach (var id in root.SegmentRecordingIds ?? [])
            if (store.FindRecording(id) is { } part) yield return part;
    }

    public Task RestoreRecordingAsync(Guid recordingId, CancellationToken ct = default) =>
        RestoreRecordingsAsync(new[] { recordingId }, ct);

    public async Task RestoreRecordingsAsync(IEnumerable<Guid> recordingIds, CancellationToken ct = default)
    {
        await scanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var exclusions = store.GetRecordingExclusions();
            var entries = recordingIds.Distinct().SelectMany(id => ExclusionGroup(exclusions, id)).DistinctBy(item => item.RecordingId).ToArray();
            var now = libraryClock.GetUtcNow();
            if (entries.Any(entry => entry.Purging || entry.Visibility == RecordingVisibility.RecentlyDeleted
                && !entry.RestoreRequested && entry.SinceUtc + DeletedRecordingRetention <= now))
                throw new InvalidOperationException("恢复期限已过");
            if (entries.Length > 0) await RestoreEntriesAsync(entries, ct).ConfigureAwait(false);
        }
        finally { scanGate.Release(); }
        Changed();
    }

    private async Task RestoreEntriesAsync(IReadOnlyList<RecordingExclusion> entries, CancellationToken ct)
    {
        // Validate every destination before placing any audio. The intent makes the remaining steps retryable after a shutdown.
        var recovery = await Task.Run(() => entries.SelectMany(PlanAudioRestore).ToArray(), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        store.SaveRecordingExclusions(entries.Select(entry => entry with { RestoreRequested = true }).ToArray());
        var restorations = new List<(Recording Recording, RecordingExclusion? Exclusion)>();
        var sources = await Task.Run(() => recovery.Select(item => RestoreAudioFile(item.Source, item.Entry)).ToArray()).ConfigureAwait(false);
        foreach (var entry in entries)
        {
            var recording = store.GetRecording(entry.RecordingId);
            if (entry.Visibility == RecordingVisibility.RecentlyDeleted && entry.FilteredAtUtc is { } filtered)
            {
                restorations.Add((recording, entry with
                {
                    Visibility = RecordingVisibility.Filtered, SinceUtc = filtered, DeletionGroup = null,
                    RecycleSourceVersions = null, RecycleCompleted = false, RestoreRequested = false, Audio = []
                }));
                continue;
            }
            if (entry.Visibility == RecordingVisibility.Filtered)
            {
                // Restore is a local operation. Only a separate, explicit submission may send this audio.
                recording = recording with { RecordingFilterChecked = true, Error = null,
                    AutoEligible = false, State = RecordingState.Ready };
            }
            restorations.Add((recording, null));
        }
        if (meetingsForLibrary is { } meetings)
            await meetings.ChangeRecordingVisibilityAsync(_ => store.RestoreRecordings(restorations, sources), CancellationToken.None)
                .ConfigureAwait(false);
        else store.RestoreRecordings(restorations, sources);
        NotifyVoiceAdvisoriesChanged(null);
    }

    public async Task PermanentlyDeleteRecordingAsync(Guid recordingId, CancellationToken ct = default)
    {
        await scanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var entries = ExclusionGroup(store.GetRecordingExclusions(), recordingId).ToArray();
            if (entries.Any(entry => entry.Visibility != RecordingVisibility.RecentlyDeleted))
                throw new InvalidOperationException("只能彻底删除最近删除中的录音");
            await PurgeAsync(entries, ct).ConfigureAwait(false);
        }
        finally { scanGate.Release(); }
        NotifyVoiceAdvisoriesChanged(recordingId);
        Changed();
    }

    private static IEnumerable<RecordingExclusion> ExclusionGroup(
        IReadOnlyDictionary<Guid, RecordingExclusion> exclusions, Guid id)
    {
        if (!exclusions.TryGetValue(id, out var item)) throw new KeyNotFoundException("这个录音已不在当前筛选中");
        return item.DeletionGroup is { } group ? exclusions.Values.Where(entry => entry.DeletionGroup == group) : [item];
    }

    internal async Task MaintainRecordingRetentionAsync(CancellationToken ct = default)
    {
        if (!maintainRecordingRetention || libraryClock.GetUtcNow() < nextLibraryMaintenanceUtc) return;
        await scanGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = libraryClock.GetUtcNow();
            if (now < nextLibraryMaintenanceUtc) return;
            var exclusions = store.GetRecordingExclusions().Values.ToArray();
            foreach (var group in exclusions.Where(entry => entry.RestoreRequested && !entry.Purging)
                .GroupBy(entry => entry.DeletionGroup ?? entry.RecordingId))
            {
                try { await RestoreEntriesAsync(group.ToArray(), ct).ConfigureAwait(false); Changed(); }
                catch (Exception error) when (IsAudioFileError(error))
                { Changed(message: "录音恢复暂未完成。" + error.Message); }
            }
            if (exclusions.Any(entry => entry.RestoreRequested))
                exclusions = store.GetRecordingExclusions().Values.ToArray();
            if (exclusions.Length != 0)
            {
                var recyclable = exclusions.Where(entry => !entry.Purging && !entry.RestoreRequested && !entry.RecycleCompleted &&
                    (entry.Visibility == RecordingVisibility.RecentlyDeleted || entry.SinceUtc + FilteredAudioRetention < now)).ToArray();
                if (recyclable.Length > 0)
                {
                    var protectedSources = ProtectedSources();
                    foreach (var entry in recyclable)
                        await Task.Run(() => RecycleRecordingSources(entry, protectedSources), ct).ConfigureAwait(false);
                }
                var expired = exclusions.Where(entry => entry.Visibility == RecordingVisibility.RecentlyDeleted
                    && (entry.Purging || !entry.RestoreRequested && entry.SinceUtc + DeletedRecordingRetention <= now)).ToArray();
                if (expired.Length > 0) await PurgeAsync(expired, ct).ConfigureAwait(false);
                if (recyclable.Length > 0 || expired.Length > 0) Changed();
            }
            nextLibraryMaintenanceUtc = now.AddHours(1);
        }
        finally { scanGate.Release(); }
    }

    private HashSet<string> ProtectedSources()
    {
        var excluded = store.GetRecordingExclusions();
        return store.ReadIntakeIndex().SourcesByPath.SelectMany(group => group).Where(item => !excluded.ContainsKey(item.RecordingId))
            .Select(item => item.Source.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsManagedSource(Recording recording, SourceVersion source) =>
        !source.ImportedContentAlias && (source.ArchivedCopy || source.CapturedByUnmute || recording.Capture is not null && source.Id == recording.Id);

    private void RecycleRecordingSources(RecordingExclusion entry, IReadOnlySet<string> protectedSources)
    {
        if (store.FindRecording(entry.RecordingId) is not { } recording || entry.RecycleCompleted) return;
        var targets = entry.Audio.ToList();
        var completed = true;
        foreach (var source in store.GetSources(recording.Id).Where(source =>
            entry.RecycleSourceVersions is { } versions
                ? versions.GetValueOrDefault(source.Id) == SqliteRepository.SourceStamp(source)
                : IsManagedSource(recording, source)))
        {
            if (protectedSources.Contains(source.Path)) continue;
            var target = targets.FirstOrDefault(item => item.SourceId == source.Id);
            if (target is { Moved: true }) continue;
            try
            {
                if (target is null)
                {
                    if (!File.Exists(source.Path)) continue;
                    VerifySourcePath(source.Path);
                    var version = SourceSnapshot.CaptureVersion(source.Path, includeHash: true);
                    if (!SourceSnapshot.SameVersion(source, version)) throw new IOException("原始音频已变更");
                    var backup = recording.SnapshotPath is { } snapshot && recording.ContentHash == version.Sha256
                        && File.Exists(snapshot) ? snapshot
                        : SourceSnapshot.Create(version, Path.Combine(paths.CacheDirectory, "snapshots")).SnapshotPath;
                    target = new(source.Id, backup);
                    targets.Add(target);
                    // Persist the recovery copy before changing the source file.
                    store.SaveRecordingExclusions([entry with { Audio = targets.ToArray() }]);
                }
                if (File.Exists(source.Path))
                {
                    VerifySourcePath(source.Path);
                    var version = SourceSnapshot.CaptureVersion(source.Path, includeHash: true);
                    if (!SourceSnapshot.SameVersion(source, version))
                        throw new IOException("原始音频已变更");
                    using (var backup = File.OpenRead(target.BackupPath))
                        if (Convert.ToHexString(SHA256.HashData(backup)) != version.Sha256)
                            throw new IOException("音频恢复副本校验失败");
                    recycleAudio(source.Path);
                    if (File.Exists(source.Path)) throw new IOException("原始音频仍在原位置");
                }
                targets[targets.IndexOf(target)] = target with { Moved = true };
                store.SaveRecordingExclusions([entry with { Audio = targets.ToArray() }]);
            }
            catch (Exception error) when (IsAudioFileError(error))
            {
                completed = false;
                Changed(message: "录音记录已保留，音频暂未移到回收站。" + error.Message);
            }
        }
        store.SaveRecordingExclusions([entry with { Audio = targets.ToArray(), RecycleCompleted = completed }]);
    }

    private IEnumerable<(SourceVersion Source, AudioRecycleEntry Entry)> PlanAudioRestore(RecordingExclusion entry)
    {
        var targets = entry.Audio.ToDictionary(item => item.SourceId);
        foreach (var source in store.GetSources(entry.RecordingId))
        {
            if (!targets.TryGetValue(source.Id, out var target)) continue;
            VerifySourcePath(source.Path, mustExist: false);
            if (File.Exists(source.Path)) CheckRestoredSource(source);
            else
            {
                using var backup = OpenRecoveryCopy(source, target);
            }
            yield return (source, target);
        }
    }

    private static SourceVersion RestoreAudioFile(SourceVersion source, AudioRecycleEntry target)
    {
        VerifySourcePath(source.Path, mustExist: false);
        if (!File.Exists(source.Path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(source.Path)!);
            var temporary = source.Path + "." + Guid.NewGuid().ToString("N") + ".restore";
            try
            {
                using (var backup = OpenRecoveryCopy(source, target))
                using (var output = new FileStream(temporary, FileMode.CreateNew))
                {
                    backup.CopyTo(output);
                    output.Flush(true);
                }
                File.SetLastWriteTimeUtc(temporary, source.LastWriteUtc.UtcDateTime);
                File.Move(temporary, source.Path);
            }
            finally { File.Delete(temporary); }
        }
        var current = CheckRestoredSource(source);
        return current with { Id = source.Id, ImportedContentAlias = source.ImportedContentAlias,
            CapturedByUnmute = source.CapturedByUnmute, ArchivedCopy = source.ArchivedCopy };
    }

    private static SourceVersion CheckRestoredSource(SourceVersion source)
    {
        var current = SourceSnapshot.CaptureVersion(source.Path, includeHash: true);
        if (current.Length != source.Length || source.Sha256 is { } expected && current.Sha256 != expected
            || source.Sha256 is null && current.LastWriteUtc != source.LastWriteUtc)
            throw new IOException("原位置已有不同的音频，请先移开该文件再恢复");
        return current;
    }

    private static FileStream OpenRecoveryCopy(SourceVersion source, AudioRecycleEntry target)
    {
        var backup = File.OpenRead(target.BackupPath);
        try
        {
            if (backup.Length != source.Length || source.Sha256 is { } sha && Convert.ToHexString(SHA256.HashData(backup)) != sha)
                throw new IOException("恢复副本校验失败");
            backup.Position = 0;
            return backup;
        }
        catch { backup.Dispose(); throw; }
    }

    private static void VerifySourcePath(string path, bool mustExist = true)
    {
        if (!string.Equals(Path.GetFullPath(path), PathPolicy.Normalize(path), StringComparison.OrdinalIgnoreCase))
            throw new IOException("原始音频的文件路径已变更");
        if (Directory.Exists(path)) throw new IOException("原始音频位置已被目录占用");
        if (mustExist && (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("只处理普通音频文件");
    }

    private static bool IsAudioFileError(Exception error) => error is IOException or UnauthorizedAccessException
        or System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException or NotSupportedException;

    private async Task PurgeAsync(IReadOnlyList<RecordingExclusion> entries, CancellationToken ct)
    {
        store.SaveRecordingExclusions(entries.Select(entry => entry with { Purging = true }).ToArray());
        var ids = entries.Select(entry => entry.RecordingId).ToHashSet();
        // Purging is durable. Drain any enrollment already using the old evidence before
        // deleting its source. Replaying an interrupted purge safely repeats this step.
        if (voice is IMeetingPageVoiceEnrollment learning)
        {
            await personAssignmentGate.WaitAsync(ct).ConfigureAwait(false);
            var changed = false;
            try
            {
                foreach (var id in ids)
                    changed |= await learning.PurgeMeetingPageSamplesAsync(id, ct).ConfigureAwait(false) > 0;
            }
            finally
            {
                personAssignmentGate.Release();
                if (changed) QueueHistoricalVoiceWork();
            }
        }
        var retained = store.GetRecordings().Where(recording => !ids.Contains(recording.Id)).ToArray();
        var shared = retained.Select(recording => recording.SnapshotPath).OfType<string>()
            .Concat(store.GetRecordingExclusions().Values.Where(entry => !ids.Contains(entry.RecordingId))
                .SelectMany(entry => entry.Audio.Select(item => item.BackupPath)))
            .Concat(store.GetChunks().Where(chunk => !ids.Contains(chunk.RecordingId)).Select(chunk => chunk.WavPath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var coordinator = meetingsForLibrary;
        async Task PurgeRows(IReadOnlySet<Guid>? _)
        {
            var archive = new MinutesArchive(paths.DataRoot);
            var minutes = File.Exists(paths.MeetingsDatabasePath) ? new MeetingMinutesRepository(paths) : null;
            foreach (var id in ids)
            {
                archive.Retire(id);
                if (minutes is null) continue;
                var versions = minutes.GetVersions(id);
                if (coordinator is not null) await coordinator.RetirePreviewsAsync(id, versions, ct).ConfigureAwait(false);
                else foreach (var version in versions) archive.RetirePreview(version);
            }
            minutes?.PurgeLibraryMeetings(ids);
            FollowUpService.PurgeMeetingSuggestions(paths, ids);
            foreach (var entry in entries)
            {
                var id = entry.RecordingId;
                var recording = store.GetRecording(id);
                var chunks = store.GetChunks(id);
                var responses = chunks.SelectMany(chunk => store.GetAttempts(chunk.Id)).Select(attempt => attempt.RawResponsePath).OfType<string>();
                foreach (var response in responses)
                {
                    DeleteOwnedCacheFile(response, paths.ResponsesDirectory, shared);
                    DeleteOwnedCacheFile(response + ".meta.json", paths.ResponsesDirectory, shared);
                }
                foreach (var path in chunks.Select(chunk => chunk.WavPath).Concat(entry.Audio.Select(item => item.BackupPath))
                    .Append(recording.SnapshotPath).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
                    DeleteOwnedCacheFile(path, paths.CacheDirectory, shared);
                DeleteOwnedCacheFile(Path.Combine(paths.CacheDirectory, id.ToString("N"), recording.ConfigVersion, "processed.wav"),
                    paths.CacheDirectory, shared);
                var sources = store.GetSources(id);
                var versions = entry.RestoreRequested ? sources.Concat(RestoredSourceVersions(entry, sources)).ToArray() : sources;
                store.PurgeRecordingRows(id, versions, recording.SegmentRecordingIds);
            }
        }
        await exportGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var id in ids) await PurgeTranscriptExportsAsync(id, ct).ConfigureAwait(false);
            if (coordinator is not null)
                await coordinator.ChangeRecordingVisibilityAsync(PurgeRows, ct).ConfigureAwait(false);
            else await PurgeRows(null).ConfigureAwait(false);
        }
        finally { exportGate.Release(); }
    }

    private static IEnumerable<SourceVersion> RestoredSourceVersions(RecordingExclusion entry, IReadOnlyList<SourceVersion> sources)
    {
        foreach (var source in sources.Where(source => entry.Audio.Any(item => item.SourceId == source.Id)))
        {
            SourceVersion current;
            try
            {
                VerifySourcePath(source.Path);
                current = CheckRestoredSource(source);
            }
            catch (Exception error) when (IsAudioFileError(error)) { continue; }
            yield return current;
        }
    }

    private static void DeleteOwnedCacheFile(string file, string directory, IReadOnlySet<string> shared)
    {
        if (shared.Contains(file) || !File.Exists(file)) return;
        if (PathPolicy.IsWithin(file, directory) && Path.GetFullPath(file).Equals(PathPolicy.Normalize(file), StringComparison.OrdinalIgnoreCase))
            File.Delete(file);
    }
}
