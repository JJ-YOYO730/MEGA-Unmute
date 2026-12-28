using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    // Keep discovery and the file-stability observations ordered independently from library writes.
    private readonly SqliteReadCache<SqliteRepository.IntakeIndex> intakeCache;
    private readonly SemaphoreSlim scanExecutionGate = new(1, 1);
    private readonly CancellationTokenSource scanLifetime = new();
    private readonly object scanSchedulerGate = new();
    private readonly HashSet<Task> runningScans = [];
    private readonly List<FileSystemWatcher> watchers = [];
    private Task? scanner;
    private Task? eventScanner;
    private Task? stopScans;
    private bool eventScanPending;
    private string watcherKey = "";
    private string[] watcherExclusions = [];

    public Task<ScanResult> ScanAsync(CancellationToken ct = default) => RequestScan(null, null, null, ct);

    public Task<ScanResult> ScanAsync(IProgress<ScanProgress> progress, CancellationToken ct = default) =>
        RequestScan(null, null, progress, ct);

    public Task<ScanResult> ScanImportedDirectoryAsync(string directory, CancellationToken ct = default) =>
        RequestScan(directory, null, null, ct);

    public Task<ScanResult> ScanImportedDirectoryAsync(string directory, bool recursive,
        IProgress<ScanProgress>? progress = null, CancellationToken ct = default) =>
        RequestScan(directory, recursive, progress, ct);

    private Task<ScanResult> RequestScan(string? directory, bool? recursive, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        lock (scanSchedulerGate)
        {
            if (stopScans is not null) return Task.FromCanceled<ScanResult>(new CancellationToken(true));
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(scanLifetime.Token, ct);
            var scan = Task.Run(async () =>
            {
                using (cancellation)
                    return await ScanCoreAsync(directory, recursive, progress, cancellation.Token).ConfigureAwait(false);
            });
            runningScans.Add(scan);
            _ = scan.ContinueWith(completed =>
            {
                lock (scanSchedulerGate) runningScans.Remove(completed);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return scan;
        }
    }

    public void StartScanner()
    {
        lock (scanSchedulerGate)
        {
            if (!disposed && runner is not null && stopScans is null && scanner is null)
                scanner = Task.Run(() => ScanLoopAsync(scanLifetime.Token));
        }
    }

    public Task StopScansAsync()
    {
        lock (scanSchedulerGate)
        {
            // The shutdown task owns cancellation and watcher disposal, outside the scheduler lock.
            return stopScans ??= Task.Run(StopScansCoreAsync);
        }
    }

    private async Task StopScansCoreAsync()
    {
        await scanLifetime.CancelAsync().ConfigureAwait(false);
        Task[] jobs;
        lock (scanSchedulerGate) jobs = [.. runningScans, scanner ?? Task.CompletedTask, eventScanner ?? Task.CompletedTask];
        try { await Task.WhenAll(jobs).ConfigureAwait(false); }
        // Manual callers observe their own errors and the background scanner logs its errors.
        catch (OperationCanceledException) { }
        catch (Exception error) { System.Diagnostics.Trace.TraceError("{0}", error); }
        finally
        {
            foreach (var watcher in watchers) watcher.Dispose();
            watchers.Clear();
        }
    }

    private async Task ScanLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RequestPeriodicScanAsync().ConfigureAwait(false);
                await MaintainRecordingRetentionAsync(ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(settings.ScanIntervalSeconds, 2, 3600)), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || stopScans is not null) { break; }
            catch (Exception error)
            {
                ReportScanFailure(error);
                try { await Task.Delay(2000, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }
        }
    }

    private Task RequestPeriodicScanAsync()
    {
        lock (scanSchedulerGate)
        {
            if (stopScans is not null || runningScans.Count != 0 || eventScanner is not null)
                return Task.CompletedTask;
            return RequestScan(null, null, null, CancellationToken.None);
        }
    }

    private async Task ScanFileEventsAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
                Task<ScanResult> scan;
                lock (scanSchedulerGate)
                {
                    if (stopScans is not null) return;
                    if (!eventScanPending)
                    {
                        eventScanner = null;
                        return;
                    }
                    // One follow-up suffices for events during discovery or a selected-folder import.
                    // A later event marks this slot again, including while the follow-up is processing.
                    eventScanPending = false;
                    scan = RequestScan(null, null, null, ct);
                }
                await scan.ConfigureAwait(false);
                lock (scanSchedulerGate)
                {
                    if (eventScanPending) continue;
                    eventScanner = null;
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || stopScans is not null) { return; }
            catch (Exception error) { ReportScanFailure(error); }
        }
    }

    private void UpdateWatchers(IReadOnlyList<RecordingIntake.Scope> scopes, string outputDirectory)
    {
        var dataRoot = PathPolicy.Normalize(paths.DataRoot);
        Volatile.Write(ref watcherExclusions, string.IsNullOrWhiteSpace(outputDirectory)
            ? [dataRoot] : [dataRoot, PathPolicy.Normalize(outputDirectory)]);
        var key = string.Join("|", scopes.Select(scope => $"{scope.Directory}:{scope.Recursive}"));
        if (key == watcherKey) return;
        watcherKey = key;
        foreach (var watcher in watchers) watcher.Dispose();
        watchers.Clear();
        foreach (var scope in scopes)
        {
            try
            {
                var watcher = new FileSystemWatcher(scope.Directory)
                {
                    IncludeSubdirectories = scope.Recursive,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite
                };
                try
                {
                    watcher.Changed += OnFileEvent;
                    watcher.Created += OnFileEvent;
                    watcher.Renamed += OnFileEvent;
                    watcher.EnableRaisingEvents = true;
                    watchers.Add(watcher);
                }
                catch { watcher.Dispose(); throw; }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                watcherKey = "";
            }
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        // A capture in progress writes continuously. Only audio and completion markers can affect intake.
        var excluded = Volatile.Read(ref watcherExclusions);
        if (!Relevant(e.FullPath) && !(e is RenamedEventArgs renamed && Relevant(renamed.OldFullPath))) return;

        bool Relevant(string path) => IsLibraryRelevant(path) && !excluded.Any(root => PathPolicy.IsWithinNormalized(path, root));
        lock (scanSchedulerGate)
        {
            if (stopScans is not null) return;
            eventScanPending = true;
            if (eventScanner is null)
            {
                var ct = scanLifetime.Token;
                eventScanner = Task.Run(() => ScanFileEventsAsync(ct));
            }
        }
    }

    private async Task<ScanResult> ScanCoreAsync(string? importedDirectory, bool? recursive, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        await scanExecutionGate.WaitAsync(ct).ConfigureAwait(false);
        var changed = false;
        try
        {
            var errors = new List<string>();
            var isImported = importedDirectory is not null;
            var inputDirectories = settings.InputDirectories.ToArray();
            var extensions = settings.AudioExtensions.ToArray();
            var output = settings.OutputDirectory;
            var policy = settings.CompletionPolicy;
            var stableSeconds = settings.StableSeconds;
            var markerSuffix = settings.CompletionMarkerSuffix;
            var minimumDuration = settings.RecordingMinimumSeconds;
            var minimumSpeech = settings.RecordingSpeechMinimumSeconds;
            var autoProcess = CanAutoTranscribe;
            var config = CurrentConfiguration();
            var inputScopes = isImported
                ? [RecordingIntake.ScopeFor(settings, importedDirectory!, recursive)]
                : RecordingIntake.GetScopes(settings);
            var scopes = inputScopes.Select(scope =>
            {
                var key = scope.Directory.ToUpperInvariant() + "|recursive=" + scope.Recursive
                    + "|extensions=" + string.Join(",", extensions.Select(extension => extension.ToLowerInvariant()).Order());
                return (Scope: scope, Key: key, WasScanned: store.HasScanBaseline(key));
            }).ToArray();
            // With no usable input folders, legacy snapshots may still need duration probes.
            var includeSources = scopes.Length > 0;
            var index = intakeCache.Read(() => store.ReadIntakeIndex(includeSources),
                snapshot => snapshot.IncludesSources == includeSources);
            // Scan-local changes must never mutate a previously committed snapshot.
            var recordings = new Dictionary<Guid, Recording>(index.Recordings);
            var projections = new Dictionary<Guid, string>(index.ProjectedRevisions);
            var sourcesByPath = index.SourcesByPath;
            var receipts = new CaptureArchiveReceipt(paths.DataRoot, output);
            var pendingManagedPaths = sourcesByPath.Where(group => group.Any(source =>
                    recordings[source.RecordingId].State is RecordingState.WaitingStable or RecordingState.WaitingConfirmation)
                && CaptureArchiveReceipt.HasEvidence(group.Key))
                .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            progress?.Report(new(ScanPhase.Discovering, 0, 0));
            var files = intake.Discover(inputScopes, extensions, output, isImported, errors, pendingManagedPaths, progress, ct);
            progress?.Report(new(ScanPhase.Processing, files.Count, 0));
            var ready = 0; var waiting = 0; var duplicates = 0;
            var excluded = store.GetRecordingExclusions();
            var removedSources = files.Count > 0 && !isImported ? store.RemovedSourceStamps() : null;
            var comparison = importedDirectory is null ? null : new AudioImportComparison(
                recordings.Values.Where(recording => !excluded.ContainsKey(recording.Id)),
                Path.Combine(paths.CacheDirectory, "import-audio-fingerprints-v1"), () => FfmpegLocator.Resolve(paths, settings, AppContext.BaseDirectory));
            var importMatches = new List<AudioImportMatch>();
            var processed = 0;
            var lastReport = System.Diagnostics.Stopwatch.StartNew();
            var deferred = false;
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (!ScopeCurrent()) { deferred = true; break; }
                try
                {
                    if (!PathPolicy.Normalize(file).Equals(file, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("源文件目录已更改，请重新扫描。");
                    var confirmation = store.GetConfirmation(file);
                    var candidate = intake.Inspect(file, store.IsConfirmed, isImported, confirmation, ct);
                    if (!isImported && removedSources?.Contains(SqliteRepository.SourceStamp(candidate.Version)) == true) continue;
                    var related = sourcesByPath[candidate.Version.Path].Select(source =>
                        (Recording: recordings[source.RecordingId], source.Source)).ToArray();
                    if (related.Any(item => excluded.ContainsKey(item.Recording.Id)
                        && SourceSnapshot.SameVersion(item.Source, candidate.Version))) continue;
                    if (candidate.Version.FileIdentity == "unreadable" && related.Any(item => item.Source.Sha256 is not null))
                    { waiting++; continue; }
                    var knownAlias = related.FirstOrDefault(item => item.Source.ImportedContentAlias && SourceSnapshot.SameVersion(item.Source, candidate.Version));
                    if (knownAlias.Recording is { } original)
                    {
                        if (isImported)
                        {
                            duplicates++;
                            importMatches.Add(new AudioImportMatch(file, original.Id, original.Name, AudioImportMatchKind.Identical));
                        }
                        continue;
                    }
                    var revisedAfterSend = related.Where(item => !SourceSnapshot.SameVersion(item.Source, candidate.Version))
                        .Select(item => item.Recording.Id).Distinct().Any(store.HasAsrAttempts);
                    var existing = related.FirstOrDefault(x => x.Recording.ConfigVersion == config.Version && SourceSnapshot.SameVersion(x.Source, candidate.Version));
                    if (existing.Recording is null)
                        existing = related.FirstOrDefault(x => x.Source.Sha256 is not null && SourceSnapshot.SameVersion(x.Source, candidate.Version));
                    if (existing.Recording is null)
                        existing = related.FirstOrDefault(x => !excluded.ContainsKey(x.Recording.Id)
                            && x.Recording.ConfigVersion == config.Version && x.Recording.ContentHash is null
                            && x.Recording.State is RecordingState.Discovered or RecordingState.WaitingStable or RecordingState.WaitingConfirmation);
                    if (existing.Recording is { } old && old.State is not (RecordingState.Discovered or RecordingState.WaitingStable or RecordingState.WaitingConfirmation or RecordingState.Ready))
                    {
                        if (isImported && old.ContentHash is { } hash && old.SnapshotPath is { } path)
                            importMatches.AddRange(await Task.Run(() => comparison!.CompareAsync(file, old.Id,
                                new SnapshotResult(existing.Source!, path, hash), ct), ct));
                        continue;
                    }
                    var previouslyObserved = related.Length > 0;
                    var autoEligible = !isImported && !previouslyObserved && !revisedAfterSend && scopes.Any(scope => scope.WasScanned && Contains(scope.Scope, file));
                    var recording = existing.Recording ?? new Recording(Guid.NewGuid(), Path.GetFileName(file), null, null,
                        config.Version, candidate.State, ProcessingConfigJson: config.Json, RequiresUserConfirmation: revisedAfterSend,
                        AutoEligible: autoEligible) { CreatedAt = libraryClock.GetUtcNow() };
                    if (isImported && recording.AutoEligible) recording = recording with { AutoEligible = false };
                    var version = existing.Source is { } previous ? candidate.Version with { Id = previous.Id } : candidate.Version;
                    var reusableSnapshot = existing.Source is { Sha256: not null } saved && saved.Sha256 == recording.ContentHash
                        && SourceSnapshot.SameVersion(saved, version) && File.Exists(recording.SnapshotPath);
                    var stableSnapshot = reusableSnapshot && policy == CompletionPolicy.Stable;
                    var sameVersionDuration = existing.Source is { } prior && SourceSnapshot.SameVersion(prior, version)
                        ? recording.DurationMs : null;
                    var hasCaptureReceipt = (isImported || pendingManagedPaths.Contains(file)) && version.Length > 0
                        && (CaptureArchiveReceipt.HasEvidence(file) || isImported && CaptureArchiveReceipt.LooksLikeArchive(file));
                    SnapshotResult? sealedSnapshot = null;
                    ImportedCapture? restoredCapture = null;
                    SnapshotResult CreateSnapshot() => SourceSnapshot.Create(version, Path.Combine(paths.CacheDirectory, "snapshots"), ct);
                    if (candidate.State != RecordingState.Ready && !stableSnapshot && hasCaptureReceipt)
                    {
                        sealedSnapshot = CreateSnapshot();
                        restoredCapture = receipts.Read(sealedSnapshot, ct);
                    }
                    if (candidate.State != RecordingState.Ready && !stableSnapshot && restoredCapture is null)
                    {
                        var duration = sameVersionDuration ?? await ProbeWaitingDurationAsync(version, ct);
                        waiting++;
                        await PersistAsync(recording with { State = candidate.State, Error = candidate.Reason, DurationMs = duration }, version);
                        continue;
                    }
                    var snapshot = reusableSnapshot
                        ? new SnapshotResult(version with { Sha256 = recording.ContentHash }, recording.SnapshotPath!, recording.ContentHash!)
                        : sealedSnapshot ?? CreateSnapshot();
                    var matches = isImported
                        ? await Task.Run(() => comparison!.CompareAsync(file, recording.Id, snapshot, ct), ct) : [];
                    if (matches.FirstOrDefault(match => match.Kind == AudioImportMatchKind.Identical) is { } identical)
                    {
                        if (await PersistAsync(recording with { ContentHash = snapshot.Sha256, SnapshotPath = snapshot.SnapshotPath },
                            snapshot.Version with { ImportedContentAlias = true }, identical.ExistingRecordingId) is not null)
                        {
                            importMatches.AddRange(matches);
                            duplicates++;
                        }
                        continue;
                    }
                    // In strict mode a receipt can prove completion even for a previously imported
                    // file. Its portable fields must not replace richer, locally edited metadata.
                    var keepCapture = recording.Capture is not null && existing.Source is { } originalSource
                        && SourceSnapshot.SameVersion(originalSource, snapshot.Version) && recording.ContentHash == snapshot.Sha256;
                    if (hasCaptureReceipt && !keepCapture) restoredCapture ??= receipts.Read(snapshot, ct);
                    if (restoredCapture is not null && existing.Recording is null && !recordings.ContainsKey(restoredCapture.Id)
                        && !store.RemovedMeetingIds().Contains(restoredCapture.Id))
                        recording = recording with { Id = restoredCapture.Id };
                    var needsConfirmation = recording.RequiresUserConfirmation && !store.IsConfirmed(snapshot.Version);
                    var knownDuration = keepCapture ? sameVersionDuration ?? restoredCapture?.DurationMs
                        : restoredCapture?.DurationMs ?? sameVersionDuration;
                    var durationMs = knownDuration ?? await ProbeDurationAsync(snapshot.SnapshotPath, snapshot.Sha256, ct);
                    var autoQueue = !needsConfirmation && autoProcess && !isImported
                        && recording.AutoEligible && existing.Recording?.State != RecordingState.Ready;
                    var nextState = needsConfirmation ? RecordingState.WaitingConfirmation : autoQueue ? RecordingState.Queued : RecordingState.Ready;
                    var candidateRecording = recording with { ContentHash = snapshot.Sha256, SnapshotPath = snapshot.SnapshotPath,
                        DurationMs = durationMs, State = nextState, AutoEligible = recording.AutoEligible && nextState != RecordingState.Ready,
                        Error = needsConfirmation ? "已发送版本的源文件已变更；新版本需要重新确认并入队" : null };
                    if (restoredCapture is not null && !keepCapture) candidateRecording = candidateRecording with
                    { Capture = restoredCapture.Metadata, ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer };
                    if (!reusableSnapshot) candidateRecording = candidateRecording with { RecordingFilterChecked = false };
                    var (screened, filterReason) = needsConfirmation ? (candidateRecording, null)
                        : await ScreenRecordingAsync(candidateRecording, ct).ConfigureAwait(false);
                    var exclusion = filterReason is null ? null : RecordingExclusion.Filtered(screened.Id, libraryClock.GetUtcNow(), filterReason);
                    var updated = await PersistAsync(screened.State == RecordingState.Queued ? SnapshotAsrVocabulary(screened) : screened,
                        snapshot.Version, exclusion: exclusion);
                    if (updated is null) continue;
                    importMatches.AddRange(matches);
                    if (exclusion is not null && updated.Id == screened.Id)
                    {
                        excluded[updated.Id] = exclusion;
                        continue;
                    }
                    if (!excluded.ContainsKey(updated.Id)) comparison?.Remember(updated);
                    ready++; if (updated.Id != recording.Id) duplicates++;

                    async Task<Recording?> PersistAsync(Recording next, SourceVersion source,
                        Guid? duplicate = null, RecordingExclusion? exclusion = null)
                    {
                        if (duplicate is null && next == existing.Recording && source == existing.Source) return next;
                        if (source.FileIdentity != "unreadable"
                            && !SourceSnapshot.SameVersion(source, SourceSnapshot.CaptureVersion(file, ct: ct)))
                            throw new IOException("源文件已修改，请重新扫描。");

                        // Expensive preparation happens before the library gate. A concurrent mutation can invalidate
                        // our planned write, so recheck the source, relevant recording state and removals before committing.
                        await scanGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            ct.ThrowIfCancellationRequested();
                            if (!ScopeCurrent() || !store.TrySaveScannedRecording(next, source, related, projections, excluded,
                                    confirmation, revisedAfterSend, isImported, duplicate,
                                    duplicate is { } duplicateId ? recordings.GetValueOrDefault(duplicateId) : null,
                                    exclusion, out var saved))
                            {
                                deferred = true;
                                return null;
                            }
                            recordings[saved.Id] = saved;
                            projections.Remove(saved.Id); // A later alias in this scan now sees the full row.
                            changed = true;
                            return saved;
                        }
                        finally { scanGate.Release(); }
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                { errors.Add($"{Path.GetFileName(file)}: {error.Message}"); }
                finally
                {
                    processed++;
                    if (progress is not null && (lastReport.ElapsedMilliseconds >= 250 || processed == files.Count))
                    {
                        progress.Report(new(ScanPhase.Processing, files.Count, processed));
                        lastReport.Restart();
                    }
                }
            }
            if (!isImported && !deferred && ScopeCurrent())
                changed |= await ProbeLegacySnapshotsAsync(recordings.Values.Where(recording => !excluded.ContainsKey(recording.Id)), ct);
            ct.ThrowIfCancellationRequested();
            if (!deferred && ScopeCurrent())
            {
                if (errors.Count == 0)
                    foreach (var scope in scopes.Where(scope => !scope.WasScanned)) store.SaveScanBaseline(scope.Key);
                if (!isImported) UpdateWatchers(inputScopes, output);
            }
            else if (isImported)
                errors.Add("扫描期间录音或设置发生变更，请再次扫描确认。");
            return new(files.Count, ready, waiting, duplicates, errors)
            { Files = files, ImportMatches = importMatches, ImportComparisonUnavailable = comparison?.UnavailableCount ?? 0 };

            bool ScopeCurrent() => output == settings.OutputDirectory && policy == settings.CompletionPolicy
                && stableSeconds == settings.StableSeconds && markerSuffix == settings.CompletionMarkerSuffix
                && minimumDuration == settings.RecordingMinimumSeconds && minimumSpeech == settings.RecordingSpeechMinimumSeconds
                && autoProcess == CanAutoTranscribe && config == CurrentConfiguration()
                && extensions.SequenceEqual(settings.AudioExtensions, StringComparer.OrdinalIgnoreCase)
                && (isImported || (inputDirectories.SequenceEqual(settings.InputDirectories, StringComparer.OrdinalIgnoreCase)
                    && inputScopes.All(scope => scope.Recursive == settings.IsRecursiveInputDirectory(scope.Directory))));

            static bool Contains(RecordingIntake.Scope scope, string file) => scope.Recursive
                ? PathPolicy.IsWithinNormalized(file, scope.Directory)
                : StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(file), scope.Directory);
        }
        finally
        {
            scanExecutionGate.Release();
            if (changed) Changed();
        }
    }
}
