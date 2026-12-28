using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.TextProcessing;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Meetings;

public sealed partial class MeetingMinutesCoordinator
{
    // Local source refresh must continue while a model request is in flight.
    private async Task ScanSourcesLoopAsync()
    {
        var database = new SqliteRepository(paths);
        SqliteConnection? changeReader = null;
        SourceMonitorSnapshot? previous = null;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                try
                {
                    using (var interval = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
                    {
                        interval.CancelAfter(TimeSpan.FromSeconds(30));
                        try { await wake.Reader.ReadAsync(interval.Token); }
                        catch (OperationCanceledException) when (!lifetime.IsCancellationRequested) { }
                    }

                    changeReader ??= database.OpenChangeMonitor();
                    using var version = changeReader.CreateCommand();
                    version.CommandText = "PRAGMA data_version";
                    var sourceVersion = Convert.ToInt64(version.ExecuteScalar());
                    var people = await engine.GetMeetingPersonNamesAsync(lifetime.Token);

                    await operations.WaitAsync(lifetime.Token);
                    bool scanned;
                    bool changed;
                    try
                    {
                        var settingsChanged = Interlocked.Exchange(ref settingsChangePending, 0) != 0;
                        var current = new SourceMonitorSnapshot(sourceVersion, people, Zone, Configuration,
                            settings.AutoGenerateMinutes, credentials.HasTextApiKey, settings.OutputDirectory,
                            engine.DingTalkSpeakerLabelsEnabled, engine.MeetingPageSpeakerLabelsEnabled);
                        scanned = settingsChanged || backgroundError is not null || !current.Matches(previous);
                        changed = settingsChanged || backgroundError is not null;
                        if (scanned)
                        {
                            changed |= await ImportSourcesAsync(false, lifetime.Token, people);
                            if (enableAutomaticDayDigest)
                            {
                                var localNow = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), MeetingTime.GetTimeZone(current.Zone));
                                MarkDayDigestChanged(DateOnly.FromDateTime(localNow.DateTime));
                            }
                            backgroundError = null;
                        }
                        changed |= ProcessPendingDayDigests(lifetime.Token);
                        if (archiveMinutes)
                        {
                            // Check archive metadata first. Loading every unrelated transcript here
                            // would cancel out the benefit of a one-recording source update.
                            var retry = archives.Where(entry => entry.Value.Error is not null).Select(entry => entry.Key).ToArray();
                            if (scanned)
                                retry = VisibleMeetingHeaders().Where(meeting => meeting.CurrentVersionId.HasValue
                                    && (!archives.TryGetValue(meeting.Id, out var state) || state.Error is not null
                                        || state.Key != ArchiveKeyFor(meeting))).Select(meeting => meeting.Id).ToArray();
                            else if (retry.Length > 0)
                                retry = retry.Except(engine.ExcludedMeetingIds()).ToArray();
                            if (retry.Length > 0)
                            {
                                // Keep the repository's ORDER BY id across batches. A startup pass
                                // must not retain every archived transcript at the same time.
                                var scan = minutesArchive.OpenScan();
                                foreach (var batch in retry.Order().Chunk(8))
                                {
                                    lifetime.Token.ThrowIfCancellationRequested();
                                    foreach (var meeting in repository.GetMeetingsById(batch))
                                        changed |= ReconcileArchive(meeting, backgroundScan: true,
                                            startup: previous is null && !settingsChanged, scan: scan);
                                }
                            }
                        }
                        // Keep the pre-read version so that a commit during this scan triggers the next one.
                        previous = current;
                    }
                    finally { operations.Release(); }

                    if (changed) RaiseChanged();
                    if (scanned || changed) workWake.Writer.TryWrite(true);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    if (ex is SqliteException)
                    {
                        changeReader?.Dispose();
                        changeReader = null;
                        previous = null;
                    }
                    var error = "会议原文状态暂不可用：" + ex.Message;
                    if (backgroundError != error)
                    {
                        backgroundError = error;
                        RaiseChanged();
                    }
                    try { await Task.Delay(1000, lifetime.Token); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }
        finally { changeReader?.Dispose(); }
    }

    private sealed record SourceMonitorSnapshot(long Version, IReadOnlyDictionary<Guid, string> PersonNames,
        string Zone, TextApiConfiguration Configuration, bool AutoGenerate, bool HasCredential, string OutputDirectory,
        bool DingTalkLabelsEnabled, bool MeetingPageLabelsEnabled)
    {
        internal bool Matches(SourceMonitorSnapshot? other) => other is not null && Version == other.Version
            && Zone == other.Zone && Configuration == other.Configuration && AutoGenerate == other.AutoGenerate
            && HasCredential == other.HasCredential && OutputDirectory == other.OutputDirectory
            && DingTalkLabelsEnabled == other.DingTalkLabelsEnabled
            && MeetingPageLabelsEnabled == other.MeetingPageLabelsEnabled
            && PersonNames.Count == other.PersonNames.Count
            && PersonNames.All(person => other.PersonNames.TryGetValue(person.Key, out var name) && name == person.Value);
    }
}
