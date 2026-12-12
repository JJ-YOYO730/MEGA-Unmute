using System.Text.Json;
using MeetingAudioAgent.Core.Export;

namespace MeetingAudioAgent.Core.Meetings;

public sealed record MeetingArchiveFiles(string? MinutesFile, string? TranscriptFile, string? Folder, string? Warning);

public sealed partial class MeetingMinutesCoordinator
{
    // Only do disk and checksum work when viewing the meeting or using a locator. A list
    // refresh must not hash every historical file, or recreate a file the user moved.
    public MeetingArchiveFiles InspectArchiveFiles(MeetingSummary meeting)
    {
        EnsureInitialized();
        var warnings = new List<string>();
        void Warn(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message)) warnings.Add(message);
        }
        Warn(meeting.ArchiveError);
        string? html = null, markdown = null, folder = null;
        if (!meeting.HasHiddenMinutes && meeting.ArchiveDirectory is { } directory)
        {
            try
            {
                var result = minutesArchive.Inspect(meeting.Id, directory);
                html = result.FilePath;
                folder = result.DirectoryPath;
                Warn(result.Warning);
            }
            catch (Exception ex) when (IsArchiveReadError(ex)) { Warn("暂时无法核对纪要归档。" + ex.Message); }
        }
        if (meeting.TranscriptOutputRoot is { Length: > 0 } output)
        {
            try
            {
                var archive = new TranscriptExportArchive(paths.DataRoot);
                var result = archive.Inspect(meeting.Id, output);
                if (meeting.HasExcludedSpeakers) Warn(archive.CheckEarlierCopies(meeting.Id, output));
                markdown = result.FilePath;
                folder ??= result.DirectoryPath;
                Warn(result.Warning);
            }
            catch (Exception ex) when (IsArchiveReadError(ex)) { Warn("暂时无法核对转写稿归档。" + ex.Message); }
        }
        return new(html, markdown, folder, warnings.Count == 0 ? null : string.Join("\n", warnings));
    }

    private static bool IsArchiveReadError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or ArgumentException or InvalidDataException or NotSupportedException or System.Security.SecurityException or JsonException;

    /// <summary>Refresh one local archive. No generation, retranscription or automatic queueing.</summary>
    public async Task<MeetingArchiveFiles> RefreshArchiveFilesAsync(Guid id, CancellationToken ct = default)
    {
        EnsureInitialized();
        if (!archiveMinutes) throw new InvalidOperationException("当前窗口未启用自动归档。");
        EnsureMeetingVisible(id);
        MeetingSummary current;
        await operations.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var meeting = repository.GetMeeting(id) ?? throw new InvalidOperationException("未找到会议。");
            await CheckSourceAsync(meeting.Source, ct).ConfigureAwait(false);
            if (!meeting.Source.CanRefreshArchive)
                throw new InvalidOperationException("请等本场转写完成后再刷新归档。");
            ReconcileArchive(meeting, force: true);
            current = Summary(meeting);
        }
        finally { operations.Release(); }
        // Deletion acquires the export gate before the meeting gate. Do not invert the order.
        var issue = await engine.RefreshTranscriptArchiveAsync(id, ct).ConfigureAwait(false);
        var files = InspectArchiveFiles(current);
        RaiseChanged();
        if (issue is not null && files.Warning?.Contains(issue, StringComparison.Ordinal) != true)
            return files with { Warning = string.Join("\n", new[] { files.Warning, issue }.Where(s => s is not null)) };
        return files;
    }

    // Keep the exclusion and the retirement of any previously shared HTML in the same
    // user operation. The monitor also retries busy files, but it may be between commits.
    internal async Task<string?> ReconcileSpeakerScopeAsync(Guid id, CancellationToken ct)
    {
        if (!initialized || disposed || !archiveMinutes) return null;
        await operations.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (repository.GetMeeting(id) is not { } stored) return null;
            if (stored.Source.SpeakerExclusionVersion != await engine.GetSpeakerExclusionVersionAsync(id, ct).ConfigureAwait(false))
                await ImportSourcesAsync(false, ct, allowAutoQueue: false, onlyMeeting: id).ConfigureAwait(false);
            if (repository.GetMeeting(id) is { } current) ReconcileArchive(current, backgroundScan: true);
            var state = archives.GetValueOrDefault(id);
            return state?.Error ?? state?.Warning;
        }
        finally { operations.Release(); Wake(); RaiseChanged(); }
    }
}
