using System.Text.Json;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Domain;
namespace MeetingAudioAgent.Core.Intake;

public sealed record IntakeCandidate(SourceVersion Version, RecordingState State, string? Reason);
public sealed class RecordingIntake(AppPaths paths, AppSettings settings, TimeProvider? timeProvider = null)
{
    private readonly Dictionary<string, (SourceVersion Version, DateTimeOffset Since, bool ObservedChanging)> observed = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    internal readonly record struct Scope(string Directory, bool Recursive);

    internal static Scope[] GetScopes(AppSettings settings) => settings.InputDirectories.ToArray()
        .Where(Directory.Exists).Select(directory => ScopeFor(settings, directory))
        .DistinctBy(scope => scope.Directory, StringComparer.OrdinalIgnoreCase).ToArray();

    internal static Scope ScopeFor(AppSettings settings, string directory, bool? recursive = null)
    {
        var normalized = PathPolicy.Normalize(directory);
        return new(normalized, recursive ?? settings.IsRecursiveInputDirectory(normalized));
    }

    public IReadOnlyList<string> Discover(ICollection<string>? errors = null, string? explicitImportDirectory = null,
        IReadOnlySet<string>? pendingManagedPaths = null, CancellationToken ct = default)
    {
        var scopes = explicitImportDirectory is null ? GetScopes(settings) : [ScopeFor(settings, explicitImportDirectory)];
        return Discover(scopes, settings.AudioExtensions, settings.OutputDirectory, explicitImportDirectory is not null,
            errors, pendingManagedPaths, null, ct);
    }

    internal IReadOnlyList<string> Discover(IReadOnlyList<Scope> scopes, string[] extensions, string outputDirectory,
        bool explicitImport, ICollection<string>? errors, IReadOnlySet<string>? pendingManagedPaths,
        IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var shallow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recursive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dataRoot = PathPolicy.Normalize(paths.DataRoot);
        var output = string.IsNullOrWhiteSpace(outputDirectory) ? null : PathPolicy.Normalize(outputDirectory);
        var permittedExtensions = extensions.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lastReport = System.Diagnostics.Stopwatch.StartNew();
        foreach (var scope in scopes)
        {
            var dirs = new Stack<string>();
            dirs.Push(scope.Directory);
            while (dirs.TryPop(out var directory))
            {
                ct.ThrowIfCancellationRequested();
                // Roots are normalized once. Entries below them are lexical paths because reparse points are skipped.
                if (Excluded(directory) || (scope.Recursive ? !recursive.Add(directory) : recursive.Contains(directory) || !shallow.Add(directory)))
                    continue;
                try
                {
                    foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (progress is not null && lastReport.ElapsedMilliseconds >= 250)
                        {
                            progress.Report(new(ScanPhase.Discovering, found.Count, 0));
                            lastReport.Restart();
                        }
                        var path = entry.FullName;
                        try
                        {
                            var attrs = entry.Attributes;
                            if (attrs.HasFlag(FileAttributes.ReparsePoint) || Excluded(path)) continue;
                            if (attrs.HasFlag(FileAttributes.Directory))
                            {
                                if (scope.Recursive && !Export.UnifiedArchiveLayout.IsIgnoredDirectoryName(entry.Name))
                                    dirs.Push(path);
                                continue;
                            }
                            if (!permittedExtensions.Contains(Path.GetExtension(path)) || Path.GetFileName(path).StartsWith('~')
                                || IsManagedStagingFile(path)) continue;
                            // A previous archive may now be inside a watched folder. Leave unrelated
                            // user files in equally named directories available for normal import.
                            if (Path.GetFileName(directory) == Export.UnifiedArchiveLayout.FilteredDirectoryName
                                && PortableCaptureTag.HasMarker(path)) continue;
                            // Captures with a receipt are registered directly. Explicit import can restore moved archives.
                            if (!explicitImport && pendingManagedPaths?.Contains(path) != true && File.Exists(path + ".capture.json"))
                                continue;
                            found.Add(path);
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            errors?.Add($"{path}: {error.Message}");
                        }
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    errors?.Add($"{directory}: {error.Message}");
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        return found.Order().ToArray();

        bool Excluded(string path) => PathPolicy.IsWithinNormalized(path, dataRoot)
            || (output is not null && PathPolicy.IsWithinNormalized(path, output));
    }
    private static bool IsManagedStagingFile(string path) => Path.GetFileName(path).Contains("_capture_", StringComparison.OrdinalIgnoreCase)
        && (path.EndsWith(".mp3.partial", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".mp3.repaired", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".mp3.repaired.tmp", StringComparison.OrdinalIgnoreCase)
            || path.Contains(".mp3.capture.json", StringComparison.OrdinalIgnoreCase));
    public IntakeCandidate Inspect(string path, Func<SourceVersion, bool>? confirmed = null, bool allowAgedImport = false,
        SourceVersion? savedConfirmation = null, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        SourceVersion version;
        try
        {
            version = SourceSnapshot.CaptureVersion(path, settings.CompletionPolicy == CompletionPolicy.Strict, ct);
            if (version.Sha256 is null && savedConfirmation?.Sha256 is not null && SourceSnapshot.SameVersion(savedConfirmation, version))
                version = SourceSnapshot.CaptureVersion(path, true, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var unreadable = new SourceVersion(Guid.NewGuid(), path, 0, DateTimeOffset.MinValue, "unreadable");
            observed[path] = (unreadable, now, true);
            return new(unreadable, RecordingState.WaitingStable, "文件存在写占用或无法读取");
        }
        var previouslyObserved = observed.TryGetValue(version.Path, out var observation);
        if (!previouslyObserved || !SourceSnapshot.SameVersion(observation.Version, version))
            observed[version.Path] = observation = (version, now, previouslyObserved);
        if (version.Length == 0) return new(version, RecordingState.WaitingStable, "文件为空");
        if (settings.CompletionPolicy == CompletionPolicy.Strict)
        {
            var ready = confirmed?.Invoke(version) == true;
            var marker = path + settings.CompletionMarkerSuffix;
            if (!ready && File.Exists(marker)) { try { var signal = JsonSerializer.Deserialize<SourceVersion>(File.ReadAllText(marker)); ready = signal is not null && signal.Sha256 is not null && SourceSnapshot.SameVersion(signal, version) && signal.Sha256 == version.Sha256; } catch (Exception ex) when (ex is IOException or JsonException) { } }
            return new(version, ready ? RecordingState.Ready : RecordingState.WaitingConfirmation, ready ? null : "等待与当前文件版本绑定的完成确认");
        }
        var stableFor = TimeSpan.FromSeconds(Math.Max(0, settings.StableSeconds));
        var approved = savedConfirmation?.Sha256 is not null && version.Sha256 == savedConfirmation.Sha256
            && SourceSnapshot.SameVersion(savedConfirmation, version);
        // An explicit folder import may rely on the last write for an old file that we have never seen grow.
        // CaptureVersion denied writers and the snapshot will recheck the same version under that lock.
        var agedImport = allowAgedImport && !observation.ObservedChanging && now - version.LastWriteUtc >= stableFor;
        return approved || agedImport || now - observation.Since >= stableFor
            ? new(version, RecordingState.Ready, null)
            : new(version, RecordingState.WaitingStable, "等待文件连续稳定");
    }
}
