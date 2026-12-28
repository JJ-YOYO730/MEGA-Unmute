using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Core.Meetings;

/// <summary>Owns generation independently of pages, navigation, exports, and the ASR queue.</summary>
public sealed partial class MeetingMinutesCoordinator : IAsyncDisposable
{
    private readonly AppPaths paths;
    private readonly AppSettings settings;
    private readonly AgentEngine engine;
    private readonly SettingsService credentials;
    private readonly IMinutesGenerator generator;
    private readonly MeetingMinutesRepository repository;
    private readonly TimeProvider clock;
    private readonly bool archiveMinutes;
    private readonly bool backfillTitles;
    private readonly MinutesArchive minutesArchive;
    private readonly ConcurrentDictionary<Guid, ArchiveState> archives = new();
    private readonly MinutesPresentationCache<VersionPresentation> presentations = new(v => v.Version, 48, 8 * 1024 * 1024);
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly Channel<bool> wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Channel<bool> workWake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource lifetime = new();
    private Task? runner;
    private Task? scanner;
    private bool initialized;
    private bool disposed;
    private int settingsChangePending;
    private string? backgroundError;
    public event EventHandler? Changed;
    private int activeMeetingJobs, activeDayJobs;
    /// <summary>Jobs executing right now (live, independent of list snapshots).</summary>
    public (int Meetings, int Days) ActiveJobs => (Volatile.Read(ref activeMeetingJobs), Volatile.Read(ref activeDayJobs));

    public MeetingMinutesCoordinator(AppPaths paths, AppSettings settings, AgentEngine engine,
        SettingsService settingsService, IMinutesGenerator generator, TimeProvider? timeProvider = null,
        bool archiveMinutes = false, bool backfillTitles = true,
        bool enableAutomaticDayDigest = true, TimeSpan? dayDigestInterval = null, bool refreshTranscriptExports = true)
    {
        this.paths = paths; this.settings = settings; this.engine = engine;
        credentials = settingsService; this.generator = generator; clock = timeProvider ?? TimeProvider.System;
        repository = new MeetingMinutesRepository(paths, backfillTitles);
        if (refreshTranscriptExports) repository.TranscriptMetadataChanged += engine.ScheduleTranscriptExport;
        minutesArchive = new MinutesArchive(paths.DataRoot);
        engine.ConnectMeetingLibrary(this);
        this.archiveMinutes = archiveMinutes;
        this.backfillTitles = backfillTitles;
        this.enableAutomaticDayDigest = enableAutomaticDayDigest;
        this.dayDigestInterval = dayDigestInterval ?? TimeSpan.FromHours(1);
        if (this.dayDigestInterval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(dayDigestInterval));
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await operations.WaitAsync(ct);
        try
        {
            if (initialized) return;
            new SqliteRepository(paths).Initialize(); repository.Initialize(); repository.RecoverInterruptedJobs();
            repository.MigrateDayFingerprints(MigrateDayInput);
            var roster = generator is MinutesGenerator ? await ReadNameRosterAsync(ct) : [];
            repository.UpgradeQueuedJobs(generator.TemplateVersion, roster);
            // Historical completed recordings are imported for review, never silently charged on first use.
            await Task.Run(async () =>
            {
                await ImportSourcesAsync(true, ct);
                if (backfillTitles) repository.BackfillMeetingTitles(engine.ExcludedMeetingIds(), ct);
            }, ct);
            repository.StartReadCache();
            engine.StateChanged += EngineChanged;
            settings.TextConcurrencyChanged += TextConcurrencyChanged;
            initialized = true;
            runner = Task.Run(RunAsync);
            scanner = Task.Run(ScanSourcesLoopAsync);
        }
        finally { operations.Release(); }
        RaiseChanged(); Wake();
    }

    private void EnsureInitialized()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!initialized) throw new InvalidOperationException("会议纪要尚未初始化");
    }
    private void EngineChanged(object? sender, AgentStateChangedEventArgs args) => wake.Writer.TryWrite(true);
    private void TextConcurrencyChanged(object? sender, EventArgs args) => workWake.Writer.TryWrite(true);
    private void Wake() { wake.Writer.TryWrite(true); workWake.Writer.TryWrite(true); }
    public void NotifySettingsChanged() { Interlocked.Exchange(ref settingsChangePending, 1); Wake(); }
    private void RaiseChanged()
    {
        if (Changed is not { } handlers) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
            try { handler(this, EventArgs.Empty); } catch (Exception) { /* UI failures cannot invalidate persisted work. */ }
    }
    private string Zone => string.IsNullOrWhiteSpace(settings.MeetingsTimeZoneId) ? "Asia/Shanghai" : settings.MeetingsTimeZoneId;
    private static string Fingerprint<T>(T value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))));
    private bool TextServiceReady => generator is MinutesGenerator { UsesSavedTextService: true }
        ? credentials.TextConfigured(settings) : credentials.HasTextApiKey;
    private TextApiConfiguration Configuration => TextApiConfiguration.From(settings);
    private static string DayKey(DateOnly day, string zone) => zone + "|" + day.ToString("yyyy-MM-dd");

    private async Task<bool> ImportSourcesAsync(bool baseline, CancellationToken ct,
        IReadOnlyDictionary<Guid, string>? personNames = null, bool allowAutoQueue = true, Guid? onlyMeeting = null,
        Dictionary<Guid, string>? inspection = null, Action? onConflict = null)
    {
        var changed = false;
        IReadOnlyList<MeetingPersonName>? roster = null;
        personNames ??= await engine.GetMeetingPersonNamesAsync(ct);
        // Capture the source revisions before reading. Later commits cannot be incorrectly
        // marked synchronized. An explicit single-meeting check always reads the full source.
        var revisions = onlyMeeting.HasValue ? null : inspection ?? new SqliteRepository(paths).ReadSourceRevisions();
        string ContextKey() => Fingerprint(new
        {
            projection = 2, Zone, settings.AutoGenerateMinutes, engine.DingTalkSpeakerLabelsEnabled,
            engine.MeetingPageSpeakerLabelsEnabled, people = personNames.OrderBy(pair => pair.Key)
        });
        var contextKey = ContextKey();
        var previous = revisions is null ? null : repository.ReadImportedSources(contextKey);
        var dirty = revisions?.Where(row => row.Value.Length == 0 || row.Value != previous!.GetValueOrDefault(row.Key))
            .Select(row => row.Key).ToArray();
        if (dirty is { Length: 0 }) return false;
        var imported = new Dictionary<Guid, (string Stamp, string RowVersion)>();
        void Conflict()
        {
            onConflict?.Invoke();
            Interlocked.Exchange(ref settingsChangePending, 1);
            Wake();
            if (onlyMeeting.HasValue)
                throw new InvalidOperationException("会议在读取期间已修改，请刷新后重试。");
        }
        var snapshots = engine.GetMeetingSourceSnapshots(personNames, ct, onlyMeeting,
            dirty is not null && dirty.Length < revisions!.Count ? dirty : null, forMinutesImport: true);
        foreach (var snapshot in snapshots)
        {
            ct.ThrowIfCancellationRequested();
            var raw = snapshot.Recording;
            var (old, rowVersion) = repository.ReadForImport(raw.Recording.Id);
            var complete = raw.Recording.State == RecordingState.Completed && raw.Chunks.Count > 0
                && raw.Chunks.All(c => c.State == ChunkState.Completed);
            var finishedChunks = raw.Chunks.Count(c => c.State == ChunkState.Completed);
            var coverage = complete ? $"全部 {raw.Chunks.Count} 个分片转写完成"
                : raw.Chunks.Count == 0 ? "尚无已完成转写；不能生成完整纪要" : $"部分转写：{finishedChunks}/{raw.Chunks.Count} 个分片完成；纪要可能遗漏内容";
            var chunkIndexes = raw.Chunks.ToDictionary(chunk => chunk.Id, chunk => chunk.Index);
            var awaitingChannelFilter = !complete && raw.Chunks.Any(chunk => chunk.Channel != AudioChannel.Mixed);
            if (awaitingChannelFilter) coverage = "两路转写尚未完整，完成后可整理纪要。";
            var visibleLines = raw.Utterances.Where(u => !awaitingChannelFilter && !string.IsNullOrWhiteSpace(u.DisplayText)).ToArray();
            var lines = visibleLines.Select(u =>
            {
                var chunkIndex = chunkIndexes.GetValueOrDefault(u.ChunkId, int.MaxValue);
                var pending = u.VoiceRecheckPending && !u.ExcludesGroupInheritedAudio;
                var partialIdentity = pending || !u.ExcludesGroupInheritedAudio && u.IsOverlapping && u.PrincipalSpeakerRanges is { Count: > 0 };
                var speaker = !partialIdentity && u.PersonId is { } id && snapshot.PersonNames.TryGetValue(id, out var name)
                    ? name : u.MeetingSpeakerNumber is { } number ? $"说话人 {number}" :
                        u.RawSpeakerId is { } speakerId ? $"片段{chunkIndex + 1}说话人{speakerId}" : "未知说话人";
                var speakerIdentity = !partialIdentity && u.PersonId is { } personId ? "person:" + personId.ToString("N")
                    : u.MeetingSpeakerKey is { } key ? "meeting-speaker:" + key
                        : u.RawSpeakerId is { } rawSpeaker ? $"chunk:{chunkIndex}:speaker:{rawSpeaker}" : null;
                return new MeetingLine(u.Id.ToString("N"), u.Id, chunkIndex, u.Index, u.StartMs, u.EndMs,
                    speaker, u.IdentitySource.ToString(), u.DisplayText, u.TimingWarning is null && u.StartMs >= 0 && u.EndMs > u.StartMs, speakerIdentity)
                {
                    RecognitionWarning = pending ? "历史人物匹配缺少输入，等待重新核实。" : partialIdentity ? "重叠发言，主讲人仅覆盖清晰切片。" : u.EditedText is null ? u.RecognitionWarning : null,
                    MeetingSpeakerNumber = u.MeetingSpeakerNumber,
                    DingTalkSpeakerName = u.DingTalkSpeakerName,
                    MeetingPageSpeakerName = u.MeetingPageSpeakerName,
                    MeetingPageSpeakerSource = u.MeetingPageSpeakerSource
                };
            }).ToArray();
            Dictionary<Guid, MeetingVoiceCandidate>? voiceCandidates = null;
            foreach (var line in visibleLines)
                if (line.PersonId is null && line.AdvisoryPersonId is { } candidate && snapshot.PersonNames.TryGetValue(candidate, out var candidateName))
                    (voiceCandidates ??= []).Add(line.Id, new(candidate, candidateName));
            var noConversation = complete && lines.Length == 0 && !raw.HasSpeakerExclusions
                && raw.Chunks.Any(chunk => chunk.NonSpeechRanges is { Count: > 0 });
            if (noConversation)
                coverage = "未识别到可用于纪要的会话。原始录音和时间轴已保留。";
            var capture = raw.Recording.Capture;
            var start = old is null ? capture?.StartedAt : old.StartUtc;
            var endTime = old is null ? capture?.EndedAt : old.EndUtc;
            var startTimeSource = old?.StartTimeSource ?? (capture is null ? MeetingStartTimeSource.Unknown : MeetingStartTimeSource.Capture);
            if (start.HasValue && startTimeSource == MeetingStartTimeSource.Unknown)
                startTimeSource = MeetingStartTimeSource.Manual;
            if (!start.HasValue && startTimeSource != MeetingStartTimeSource.Manual)
            {
                var namedStart = MeetingTime.FilenameStartUtc(old?.UserTitle, Zone)
                    ?? MeetingTime.FilenameStartUtc(raw.Recording.Name, Zone);
                if (namedStart.HasValue && (old?.EndUtc is not { } end || namedStart.Value <= end))
                {
                    start = namedStart;
                    startTimeSource = MeetingStartTimeSource.Filename;
                }
            }
            var timeCandidate = start.HasValue ? null
                : (old?.UserTitle is { } title ? MeetingTime.FilenameCandidate(title) : null)
                    ?? MeetingTime.FilenameCandidate(raw.Recording.Name);
            var source = new MeetingTranscript(raw.Recording.Id, old?.UserTitle ?? capture?.Title ?? raw.Recording.Name,
                start, endTime, raw.Recording.DurationMs, Zone, complete, coverage, "", lines)
            {
                // Preserve the stored source fingerprint for older minutes and day digests.
                SplitForParallelExtraction = raw.Chunks.Any(chunk => chunk.Channel != AudioChannel.Mixed)
                    ? raw.Chunks.Select(chunk => (chunk.SourceRecordingId, chunk.StartSample)).Distinct().Skip(1).Any()
                    : raw.Chunks.Count > 1,
                SpeakerExclusionVersion = raw.SpeakerExclusionVersion,
                NoConversationDetected = noConversation
            };
            source = source with { InputVersion = Fingerprint(source) };
            var autoEligible = old?.AutoEligible ?? (!complete || !baseline && raw.Recording.SegmentRecordingIds is null);
            if (complete && !settings.AutoGenerateMinutes) autoEligible = false;
            var meeting = new StoredMeeting(raw.Recording.Id, raw.Recording.Name, old?.UserTitle,
                start, endTime, timeCandidate, source, raw.Recording.State, autoEligible,
                old?.CurrentVersionId, old?.CandidateVersionId, startTimeSource)
            {
                Capture = capture,
                IsCombinedRecording = raw.Recording.SegmentRecordingIds is { Count: > 0 },
                TitleBackfill = old?.TitleBackfill,
                ManualMinutesTitle = old?.ManualMinutesTitle,
                UnsentAutomaticReview = old?.UnsentAutomaticReview,
                VoiceCandidates = voiceCandidates
            };
            if (old is null || !JsonSerializer.SerializeToUtf8Bytes(old).AsSpan()
                    .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(meeting)))
            {
                if (!repository.TrySaveImport(meeting, ref rowVersion)) { Conflict(); continue; }
                if (old is not null)
                {
                    repository.NotifyTranscriptMetadataChanged(old, meeting);
                    if (old.Source.SpeakerExclusionVersion != meeting.Source.SpeakerExclusionVersion)
                        ReconcileArchive(meeting, backgroundScan: true);
                }
                changed = true;
            }
            if (allowAutoQueue && complete && lines.Length > 0 && autoEligible && settings.AutoGenerateMinutes)
            {
                // Enqueue idempotently before consuming eligibility so a transient queue failure can recover.
                if (TextServiceReady && !repository.HasLegacySegmentRequests(meeting.Id))
                {
                    var automatic = Configuration;
                    if (UsesSavedCredential)
                    {
                        var scope = TextServiceHistory.SavedScope(credentials, automatic.BaseUrl);
                        if (scope is null || !TextServiceHistory.For(credentials).TryCapture(scope, out var binding))
                        {
                            // No outbound job exists. Persist a local review marker together
                            // with consumption of eligibility, so a later key cannot claim it.
                            meeting = meeting with { UnsentAutomaticReview = Guid.NewGuid() };
                        }
                        else automatic = automatic with { CredentialBinding = binding };
                    }
                    if (meeting.UnsentAutomaticReview is null)
                        EnsureMeetingJob(meeting, false, roster: roster ??= await ReadNameRosterAsync(ct),
                            recordingEndedAt: EstimatedCaptureEnd(meeting, raw), reviewedConfiguration: automatic);
                }
                // Consume this completion even if configuration is missing; enabling a key later does not batch-charge history.
                if (!repository.TrySaveImport(meeting with { AutoEligible = false }, ref rowVersion)) { Conflict(); continue; }
                changed = true;
            }
            // Retain eligibility when an inspection explicitly suppressed automatic processing.
            if (revisions?.GetValueOrDefault(meeting.Id) is { Length: > 0 } stamp
                && (allowAutoQueue || !complete || !autoEligible))
                imported[meeting.Id] = (stamp, rowVersion!);
        }
        if (contextKey != ContextKey() || imported.Count > 0 && !repository.MarkImportedSources(imported, contextKey)) Conflict();
        return changed;
    }

    private MinutesJob EnsureMeetingJob(StoredMeeting meeting, bool allowPartial, bool force = false,
        DateTimeOffset? recordingEndedAt = null, IReadOnlyList<MeetingPersonName>? roster = null,
        TextApiConfiguration? reviewedConfiguration = null, bool reviewedCredentialChange = false)
    {
        var configuration = MeetingConfiguration(meeting, reviewedConfiguration ?? Configuration);
        var configVersion = MeetingConfigurationVersion(configuration);
        var key = "meeting|" + meeting.Id.ToString("N") + "|" + meeting.Source.InputVersion + "|" + configVersion + "|" + generator.TemplateVersion;
        var job = new MinutesJob(Guid.NewGuid(), MinutesJobKind.Meeting, meeting.Id.ToString(), key,
            MinutesJobState.Queued, meeting.Source.InputVersion, configVersion, generator.TemplateVersion,
            JsonSerializer.Serialize(meeting.Source with { PersonRoster = MeetingPersonNames.ForRequest(meeting.Source, roster) }), JsonSerializer.Serialize(configuration), clock.GetUtcNow(), AllowPartial: allowPartial)
        {
            SourceSpeakerExclusionVersion = meeting.Source.SpeakerExclusionVersion,
            RecordingEndedAtUtc = recordingEndedAt,
            CredentialBinding = configuration.CredentialBinding ?? CaptureCredential(configuration.BaseUrl)
        };
        if (force || reviewedCredentialChange) return repository.EnsureForcedMeetingJob(job, reviewedCredentialChange);
        var durable = repository.EnsureJob(job);
        if (durable.State == MinutesJobState.Completed
            && (meeting.CurrentVersionId is null || repository.GetVersion(meeting.CurrentVersionId)?.SourceSpeakerExclusionVersion != meeting.Source.SpeakerExclusionVersion))
        {
            var reusable = repository.GetVersions(meeting.Id).FirstOrDefault(version => version.InputVersion == durable.InputVersion
                && version.ConfigurationVersion == durable.ConfigurationVersion && version.TemplateVersion == durable.TemplateVersion
                && version.SourceSpeakerExclusionVersion == meeting.Source.SpeakerExclusionVersion);
            if (reusable is not null)
            {
                repository.UseVersion(meeting.Id, reusable.Id);
                ReconcileArchive(repository.GetMeeting(meeting.Id)!);
            }
        }
        return durable;
    }

    public Task<MeetingDetail> GetMeetingAsync(Guid meetingId, CancellationToken ct = default) =>
        GetMeetingCoreAsync(meetingId, presentNames: true, ct);

    internal Dictionary<Guid, string> ImportedSourceRevisions() => repository.ReadImportedSources(null);
    internal Dictionary<Guid, string> MeetingRowVersions() => repository.ReadMeetingRowVersions();

    // SQLite edits can precede the background scanner. Compare committed revisions with
    // the imported rows, not just with another read from the same source database. A
    // read may refresh the projection but must never consume auto-queue eligibility.
    internal async Task<Dictionary<Guid, string>?> PrepareEvidenceAsync(CancellationToken ct)
    {
        EnsureInitialized();
        Dictionary<Guid, string> revisions;
        bool changed;
        var conflicted = false;
        await operations.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            revisions = new SqliteRepository(paths).ReadSourceRevisions();
            changed = await ImportSourcesAsync(false, ct, allowAutoQueue: false, inspection: revisions,
                onConflict: () => conflicted = true).ConfigureAwait(false);
        }
        finally { operations.Release(); }
        if (changed) RaiseChanged();
        return conflicted ? null : revisions;
    }

    internal Task<MeetingDetail> GetMeetingForFollowUpAsync(Guid meetingId, CancellationToken ct) =>
        GetMeetingCoreAsync(meetingId, presentNames: false, ct);

    private async Task<MeetingDetail> GetMeetingCoreAsync(Guid meetingId, bool presentNames, CancellationToken ct)
    {
        EnsureInitialized(); ct.ThrowIfCancellationRequested();
        EnsureMeetingVisible(meetingId);
        var (meeting, storedVersions) = repository.ReadMeetingWithVersions(meetingId, currentOnly: !presentNames);
        var exclusions = await engine.GetSpeakerExclusionVersionAsync(meetingId, ct);
        if (meeting.Source.SpeakerExclusionVersion != exclusions)
        {
            await operations.WaitAsync(ct);
            try { await ImportSourcesAsync(false, ct, allowAutoQueue: presentNames, onlyMeeting: meetingId); }
            finally { operations.Release(); Wake(); }
            (meeting, storedVersions) = repository.ReadMeetingWithVersions(meetingId, currentOnly: !presentNames);
        }
        var versions = storedVersions.Select(version => PresentVersion(meeting, version)).ToArray();
        if (presentNames && versions.Length > 0 && await ReadNameRosterAsync(ct) is { Count: > 0 } roster)
        {
            var revision = Fingerprint(roster);
            var names = new Lazy<MeetingPersonNames>(() => new(roster));
            versions = versions.Select(version => PresentPersonNames(meeting, version, revision, names)).ToArray();
        }
        var selected = versions.FirstOrDefault(version => version.Version.Id == meeting.CurrentVersionId);
        var current = selected?.Version.SourceSpeakerExclusionVersion == exclusions ? selected : null;
        var questions = !presentNames || current is null ? [] : repository.GetQuestions(meetingId)
            .Select(question => PresentQuestion(question, current.Names, current.Version.IsManualEdit))
            .Where(question => !string.IsNullOrWhiteSpace(question.Text)).ToArray();
        return new(Summary(meeting, selected is null ? null : MinutesVersionBrief.From(selected.Version), repository.GetJobBriefs()),
            meeting.Source, current?.Version, versions.Select(version => version.Version).ToArray(), questions)
        { VoiceCandidates = meeting.VoiceCandidates };
    }

    public Task<IReadOnlyList<MeetingSummary>> GetMeetingSummariesAsync(CancellationToken ct = default)
    {
        EnsureInitialized(); ct.ThrowIfCancellationRequested();
        var rows = repository.GetMeetingSummaryRows();
        var hidden = HiddenStoredMeetingIds(rows.Select(row => row.Meeting));
        var jobs = repository.GetJobBriefs().ToLookup(job => job.Target, StringComparer.Ordinal);
        IReadOnlyList<MeetingSummary> summaries = rows
            .Where(row => !hidden.Contains(row.Meeting.Id))
            .Select(row => Summary(row.Meeting, row.Version, jobs[row.Meeting.Id.ToString()], row.HasLines)).ToArray();
        return Task.FromResult(summaries);
    }

    private MeetingTranscript? FindFrozenSource(MinutesVersion version)
    {
        if (repository.FindSourceJob(version) is not { } job) return null;
        try
        {
            var source = JsonSerializer.Deserialize<MeetingTranscript>(job.InputJson);
            return source?.MeetingId == version.MeetingId && source.InputVersion == version.InputVersion ? source : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Returns the exact transcript used by a saved version, when its completed job is available.</summary>
    public MeetingTranscript? GetMinutesEvidenceSource(MinutesVersion version)
    {
        EnsureInitialized();
        return FindFrozenSource(version);
    }

    private VersionPresentation PresentVersion(StoredMeeting meeting, MinutesVersion version)
    {
        var inputVersion = meeting.Source.InputVersion;
        if (!MinutesGenerator.HasSpeakerCodes(version.TemplateVersion))
            return new(inputVersion, version, null);
        if (presentations.TryGetValue(version, out var cached) && cached.SourceVersion == inputVersion) return cached;
        if (!version.Artifact.IsProvisional && MinutesPresentation.IsHistoricalFallback(version))
            version = version with { Artifact = version.Artifact with { IsProvisional = true } };

        // Use the job's immutable numbering without changing the saved version or its references.
        var source = FindFrozenSource(version);
        var names = source is null ? null : new MinutesSpeakerNames(source, meeting.Source,
            confirmedOnly: MinutesGenerator.RequiresConfirmedSpeakerNames(version.TemplateVersion));
        try
        {
            var displayed = names is null || version.IsManualEdit ? version : version with { Artifact = names.Apply(version.Artifact) };
            return presentations.Store(new(inputVersion, displayed, names));
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return presentations.Store(new(inputVersion, version, null));
        }
    }

    private static MeetingQuestion PresentQuestion(MeetingQuestion question, MinutesSpeakerNames? names, bool manual) =>
        question.IsCurrent && names is not null
            ? question with { Text = manual ? names.ResolveText(question.Text) : names.PresentText(question.Text) }
            : question;

    private MeetingSummary Summary(StoredMeeting meeting)
    {
        var current = repository.GetVersion(meeting.CurrentVersionId);
        var version = current is null ? null : MinutesVersionBrief.From(PresentVersion(meeting, current).Version);
        return Summary(meeting, version, repository.GetJobBriefs());
    }

    private MeetingSummary Summary(StoredMeeting meeting, MinutesVersionBrief? storedVersion, IEnumerable<MinutesJob> jobs, bool? hasLines = null)
    {
        var hidden = storedVersion is not null && storedVersion.SourceSpeakerExclusionVersion != meeting.Source.SpeakerExclusionVersion;
        var current = hidden ? null : storedVersion;
        var destinationConfig = Configuration;
        if (jobs is not MinutesJob[]) jobs = jobs.ToArray();
        var configVersion = MeetingConfigurationVersion(current is null && meeting.UnsentAutomaticReview is null && !jobs.Any()
            ? destinationConfig : MeetingConfiguration(meeting, destinationConfig));
        var active = jobs.LastOrDefault(j => j.Kind == MinutesJobKind.Meeting && j.Target == meeting.Id.ToString()
            && j.State is MinutesJobState.Queued or MinutesJobState.Generating);
        var job = active ?? jobs.LastOrDefault(j => j.Kind == MinutesJobKind.Meeting && j.Target == meeting.Id.ToString()
            && j.InputVersion == meeting.Source.InputVersion && j.ConfigurationVersion == configVersion && j.TemplateVersion == generator.TemplateVersion);
        // A changed model or address gives the meeting a different request key. Preserve
        // the last failure as a separate, non-retryable notice. Never reuse the former
        // service's partial steps or display its raw response as a new-service error.
        var changedCredential = job is { State: MinutesJobState.Failed or MinutesJobState.Uncertain or MinutesJobState.NotRequested }
            && !CredentialMatches(job, destinationConfig.BaseUrl);
        var last = changedCredential ? job : job is null && (current is null || !meeting.Source.IsComplete) ? jobs.LastOrDefault(j =>
            j.Kind == MinutesJobKind.Meeting && j.Target == meeting.Id.ToString()) : null;
        if (changedCredential) job = null;
        PreviousTextAttempt? previousService = null;
        if (last is { State: MinutesJobState.Failed or MinutesJobState.Uncertain or MinutesJobState.NotRequested }
            && last.InputVersion == meeting.Source.InputVersion && last.TemplateVersion == generator.TemplateVersion
            && (changedCredential || last.ConfigurationVersion != configVersion)
            && (hasLines ?? meeting.Source.Lines is { Count: > 0 }))
        {
            var quota = last.State == MinutesJobState.Failed && Net.ServiceQuota.IsQuotaNotice(last.Error);
            var destination = Uri.TryCreate(destinationConfig.BaseUrl, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps ? $"{uri.Authority} · {destinationConfig.Model}" : "尚未配置文字服务";
            previousService = new(last.State == MinutesJobState.Uncertain, quota,
                quota ? Net.ServiceQuota.MessageResetAt(last.Error) : null, destination,
                Fingerprint(new { last.AttemptKey, last.State, last.InputVersion, last.TemplateVersion, last.AllowPartial,
                    configVersion, credential = ReviewCredentialRevision() }))
                { ChangedCredential = changedCredential };
        }
        var prior = job is null && previousService is null ? jobs.LastOrDefault(j => j.Kind == MinutesJobKind.Meeting && j.Target == meeting.Id.ToString()
            && j.TemplateVersion != generator.TemplateVersion
            && j.State is MinutesJobState.Failed or MinutesJobState.Uncertain) : null;
        var reviewLegacySegment = job is null && current is null
            && jobs.Any(j => j.Kind == MinutesJobKind.MeetingSegment && j.Target == meeting.Id.ToString()
                && (j.State is MinutesJobState.Completed or MinutesJobState.Uncertain || j.Error == MeetingMinutesRepository.UpgradedJobWithSteps));
        var error = job?.Error ?? (prior?.State switch
        {
            MinutesJobState.Uncertain => "旧版请求结果不确定。请先核对服务记录，重新整理会发起新版请求。",
            MinutesJobState.Failed => prior.Error == MeetingMinutesRepository.UpgradedJobWithSteps ? prior.Error : "上一轮整理在旧版未完成，可用新版流程重新整理。",
            _ => null
        });
        if (previousService is { } old)
            error = (old.Uncertain ? "原配置的整理结果不确定，请先核对服务记录。"
                : old.Quota ? "上次整理时原配置的文字服务额度不足。" : "上次使用原配置整理纪要失败。")
                + "文字服务配置已变更。请先核对当前服务，再决定是否重新整理。";
        if (changedCredential) error = (previousService?.Uncertain == true ? "上次请求结果不确定，请先核对账单。" : "")
            + TextCompletionClient.CredentialChanged;
        if (job is null && previousService is null && meeting.UnsentAutomaticReview is { } held
            && (hasLines ?? meeting.Source.Lines is { Count: > 0 }))
        {
            var destination = Uri.TryCreate(destinationConfig.BaseUrl, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps ? $"{uri.Authority} · {destinationConfig.Model}" : "尚未配置文字服务";
            previousService = new(false, false, null, destination,
                Fingerprint(new { held, meeting.Source.InputVersion, configVersion, generator.TemplateVersion,
                    credential = ReviewCredentialRevision() }));
            error = "自动整理未发送。无法核对或保存文字服务账号，请检查本机数据目录和账号，恢复后核对当前服务并手动整理。";
        }
        if (error is null && reviewLegacySegment)
            error = "旧版有分段请求记录。整场整理会发起新的文字请求，请确认后继续。";
        var stale = current is not null && (current.InputVersion != meeting.Source.InputVersion
            || current.ConfigurationVersion != configVersion
            || current.TemplateVersion != generator.TemplateVersion && !UsesPreviousTemplate(current.TemplateVersion));
        stale |= active is not null && (active.InputVersion != meeting.Source.InputVersion
            || active.ConfigurationVersion != configVersion || active.TemplateVersion != generator.TemplateVersion);
        var archive = archives.GetValueOrDefault(meeting.Id);
        if (archive is not null && archive.Key != ArchiveKeyFor(meeting))
            archive = null;
        var shortSummary = current is { IsManualEdit: false, Summary: { } generated } ? MinutesIdentityText.Clean(generated) : current?.Summary;
        var (title, sourceLabel, canUndoTitle) = MeetingTitles.Display(meeting, current?.Title, !backfillTitles);
        return new(meeting.Id, title,
            meeting.RecordingName, meeting.StartUtc, meeting.EndUtc, meeting.Source.DurationMs,
            meeting.Source.IsComplete, meeting.Source.CoverageMessage, job?.State ?? (current is null ? MinutesJobState.NotRequested : MinutesJobState.Completed),
            stale, current is not null, current?.IsManualEdit ?? false, error, current?.Id,
            null, meeting.TimeCandidate, meeting.SourceState, job?.State == MinutesJobState.Generating ? job.Stage : null,
            shortSummary, current?.IsPartial ?? false, meeting.StartTimeSource, hidden ? null : archive?.Directory, archive?.Error ?? archive?.Warning)
            {
                RequiresGenerationConfirmation = previousService is not null || prior is not null || reviewLegacySegment,
                PreviousService = previousService, Progress = MinutesProgress.For(job),
                CanRetryFailedMinutes = job is { State: MinutesJobState.Failed, AllowPartial: false }
                    && job.Error != MeetingMinutesRepository.UpgradedJobWithSteps && current?.IsManualEdit != true
                    && meeting.Source.IsComplete && (hasLines ?? meeting.Source.Lines is { Count: > 0 }),
                ArchiveTargetPath = hidden ? null : archive?.TargetPath,
                TranscriptOutputRoot = engine.TranscriptOutputRoot(meeting.Capture),
                HasExcludedSpeakers = meeting.Source.SpeakerExclusionVersion is not null,
                SourceInputVersion = meeting.Source.InputVersion,
                MinutesPresentationVersion = current is null ? null : meeting.Source.InputVersion,
                MayHaveDecisionEvidence = current is { HasDecisionEvidence: true, IsPartial: false, IsProvisional: false }
                    && meeting.Source.IsComplete && current.InputVersion == meeting.Source.InputVersion,
                HasHiddenMinutes = hidden,
                IsProvisionalMinutes = current?.IsProvisional ?? false,
                RecordingToMinutesElapsed = current?.RecordingToMinutesElapsed,
                MinutesCreatedAtUtc = current?.CreatedAtUtc,
                SourceLabel = sourceLabel,
                ProcessingAttempt = (job ?? prior) is { } attempt
                    ? attempt.AttemptKey : null,
                CanUndoTitleBackfill = canUndoTitle,
                HasExplicitTitle = meeting.UserTitle is not null || meeting.ManualMinutesTitle is not null
                    || meeting.TitleBackfill is { Undone: true }
            };
    }

    private static string? ArchiveTitleOverride(StoredMeeting meeting)
    {
        var metadataTitle = meeting.UserTitle ?? meeting.ManualMinutesTitle;
        if (metadataTitle is null && meeting.TitleBackfill is { Undone: true } undone)
            metadataTitle = undone.OriginalTitle;
        if (metadataTitle is null && meeting.TitleBackfill is { } backfill
            && backfill.SourceSpeakerExclusionVersion == meeting.Source.SpeakerExclusionVersion)
            metadataTitle = backfill.SuggestedTitle;
        return metadataTitle;
    }

    private static string ArchiveTitle(StoredMeeting meeting, string? metadataTitle) =>
        MeetingTitles.ForTranscriptExport(metadataTitle, meeting.Capture?.Title, meeting.RecordingName, meeting.IsCombinedRecording);

    private ArchiveKey ArchiveKeyFor(StoredMeeting meeting) =>
        new(meeting.CurrentVersionId, meeting.Source.InputVersion, engine.MinutesOutputRoot(meeting.Capture),
            meeting.Capture?.ResultsDirectory, meeting.StartUtc,
            meeting.StartUtc is null && meeting.TimeCandidate is not null
                ? MeetingTime.FilenameDay(meeting.UserTitle) ?? MeetingTime.FilenameDay(meeting.RecordingName)
                : null,
            ArchiveDuration(meeting.Source.DurationMs, meeting.StartUtc, meeting.EndUtc), Zone, ArchiveTitleOverride(meeting));

    private static long? ArchiveDuration(long? durationMs, DateTimeOffset? start, DateTimeOffset? end)
    {
        if (durationMs is > 0) return durationMs;
        if (start is not { } from || end is not { } to || to <= from) return null;
        return Math.Max(1, (to - from).Ticks / TimeSpan.TicksPerMillisecond);
    }

    public string GetMinutesExportFileStem(MeetingDetail detail, MinutesVersion version)
    {
        if (repository.GetMeeting(detail.Meeting.Id) is { } meeting)
        {
            var key = ArchiveKeyFor(meeting);
            var (day, clock) = key.LocalStart();
            return MinutesArchive.FileStem(day, clock, key.DurationMs, ArchiveTitle(meeting, key.Title));
        }

        var (exportDay, exportClock) = ArchiveLocalStart(detail.Meeting.StartUtc,
            MeetingTime.FilenameDay(detail.Meeting.RecordingName), detail.Source.TimeZoneId);
        return MinutesArchive.FileStem(exportDay, exportClock,
            ArchiveDuration(detail.Source.DurationMs, detail.Meeting.StartUtc, detail.Meeting.EndUtc), detail.Meeting.Title);
    }

    private static (DateOnly? Day, TimeOnly? Clock) ArchiveLocalStart(DateTimeOffset? start, DateOnly? dateOnly, string zone)
    {
        if (start is not { } utc) return (dateOnly, null);
        var local = TimeZoneInfo.ConvertTime(utc, MeetingTime.GetTimeZone(zone)).DateTime;
        return (DateOnly.FromDateTime(local), TimeOnly.FromDateTime(local));
    }

    private bool ReconcileArchive(StoredMeeting meeting, bool backgroundScan = false, bool force = false, bool startup = false,
        MinutesArchive? scan = null)
    {
        if (!archiveMinutes || meeting.CurrentVersionId is not { } versionId) return false;
        var key = ArchiveKeyFor(meeting);
        var previous = archives.GetValueOrDefault(meeting.Id);
        if (!force && previous is { Error: null } && (backgroundScan || !previous.ExistingOnly)
            && previous.Key == key)
            return false;

        var version = repository.GetVersion(versionId);
        if (version is null) return false;
        var archive = scan ?? minutesArchive;
        ArchiveState next;
        try
        {
            var existingOnly = backgroundScan && version.TemplateVersion != generator.TemplateVersion;
            string? directory = null, warning = null;
            if (version.SourceSpeakerExclusionVersion != meeting.Source.SpeakerExclusionVersion)
            {
                if (minutesArchive.Retire(meeting.Id, rememberEdits: true) is { } kept)
                    warning = $"已保留手工修改的纪要，可能含已排除的发言。请核对 {kept}";
            }
            else if (!version.IsPartial && !engine.IsCombinedPart(meeting.Id))
            {
                var title = ArchiveTitle(meeting, key.Title);
                var (day, clock) = key.LocalStart();
                if (existingOnly)
                {
                    var legacy = MinutesArchive.GetDirectory(key.LegacyCaptureDirectory ?? key.OutputDirectory,
                        meeting.RecordingName, meeting.Id);
                    directory = archive.Find(key.OutputDirectory, day, title, version, legacy, clock, key.DurationMs,
                        version.Artifact, presentIfNeeded: () => PresentVersion(meeting, version).Version);
                    if (directory is null && Directory.Exists(legacy)) directory = legacy;
                }
                else
                {
                    var presented = PresentVersion(meeting, version).Version;
                    if (previous is null && startup) directory = archive.ExistingLocation(key.OutputDirectory, presented);
                    directory ??= archive.Save(key.OutputDirectory, day, title, presented, clock, key.DurationMs,
                        engine.ManagedArchivePaths(meeting.Id, key.OutputDirectory));
                }
            }
            var target = directory is null ? null : archive.ResolveTargetPath(directory, meeting.Id);
            next = new(key, directory, null, existingOnly, target, warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidDataException or NotSupportedException or System.Security.SecurityException or JsonException)
        {
            var scopeChanged = version.SourceSpeakerExclusionVersion != meeting.Source.SpeakerExclusionVersion;
            next = new(key, null, (scopeChanged ? "旧纪要仍可能含已排除的内容。请解除文件占用，程序会重试清理。"
                : "纪要已保存。归档失败，程序会重试。") + ex.Message);
        }
        archives[meeting.Id] = next;
        return next != previous;
    }

    public string? ResolveArchiveTargetPath(MeetingSummary meeting) => meeting.ArchiveDirectory is { } directory
        ? minutesArchive.ResolveTargetPath(directory, meeting.Id) : null;

    public async Task<string> WriteBrowserPreviewAsync(MinutesVersion version, CancellationToken ct = default)
    {
        await operations.WaitAsync(ct);
        try
        {
            EnsureMeetingVisible(version.MeetingId);
            return await Task.Run(() => minutesArchive.SavePreview(version), ct);
        }
        finally { operations.Release(); }
    }

    private bool IsOverviewMeeting(StoredMeeting meeting) => !meeting.Source.NoConversationDetected
        || meeting.UserTitle is not null || meeting.StartTimeSource == MeetingStartTimeSource.Manual
        || meeting.CurrentVersionId.HasValue || meeting.CandidateVersionId.HasValue
        || repository.GetVersions(meeting.Id).Count > 0;

    public Task<IReadOnlyList<DateOnly>> GetOverviewMarkedDatesAsync(DateOnly month, CancellationToken ct = default)
    {
        EnsureInitialized(); ct.ThrowIfCancellationRequested();
        var zone = Zone;
        var dates = new HashSet<DateOnly>();
        foreach (var meeting in VisibleMeetingHeaders())
        {
            ct.ThrowIfCancellationRequested();
            if (MeetingTime.GetDay(meeting.StartUtc, zone) is { } day
                && day.Year == month.Year && day.Month == month.Month && IsOverviewMeeting(meeting))
                dates.Add(day);
        }
        return Task.FromResult<IReadOnlyList<DateOnly>>(dates.Order().ToArray());
    }

    public Task<DayDashboard> GetDayAsync(DateOnly day, CancellationToken ct = default)
    {
        EnsureInitialized(); ct.ThrowIfCancellationRequested();
        var zone = Zone; MeetingTime.GetTimeZone(zone);
        var meetingSnapshot = VisibleDayMeetings(day, zone);
        var all = meetingSnapshot.Where(IsOverviewMeeting).ToArray();
        var jobs = repository.GetJobBriefs().ToLookup(job => job.Target, StringComparer.Ordinal);
        var presentationsById = new Dictionary<Guid, VersionPresentation?>();
        VersionPresentation? SourcePresentation(StoredMeeting meeting)
        {
            if (presentationsById.TryGetValue(meeting.Id, out var view)) return view;
            if (repository.GetVersion(meeting.CurrentVersionId) is { } version)
                view = PresentVersion(meeting, version);
            return presentationsById[meeting.Id] = view;
        }
        MeetingSummary DaySummary(StoredMeeting meeting) => Summary(meeting,
            SourcePresentation(meeting) is { } view ? MinutesVersionBrief.From(view.Version) : null,
            jobs[meeting.Id.ToString()]);

        var rows = all.Where(m => MeetingTime.GetDay(m.StartUtc, zone) == day).OrderBy(m => m.StartUtc).ThenBy(m => m.Id).Select(DaySummary).ToArray();
        var unknown = all.Where(m => m.StartUtc is null).OrderBy(m => m.RecordingName).ThenBy(m => m.Id).Select(DaySummary).ToArray();
        var key = DayKey(day, zone); var stored = repository.GetDay(key);
        var input = BuildDayInput(day, zone, meetingSnapshot);
        var generationInput = CreateDayGenerationInput(day, zone, input, meetingSnapshot);
        var sourceHash = DayInputVersion(generationInput);
        var matching = jobs[key].Where(j => j.Kind == MinutesJobKind.Day && j.InputVersion == sourceHash).ToArray();
        var latest = matching.LastOrDefault();
        var pending = repository.GetPendingDayDigest(key);
        var review = input.Count == 0 ? null : ReviewDay(key, sourceHash, latest, pending, DayConfiguration);
        if (matching.LastOrDefault(j => j.State == MinutesJobState.Completed) is { } completed)
            stored = repository.GetDayVersion(completed.Id) ?? stored;
        var stale = stored is not null && stored.InputVersion != sourceHash;
        var ids = rows.Select(r => r.Id).ToHashSet();
        var meetingsById = all.Where(meeting => ids.Contains(meeting.Id)).ToDictionary(meeting => meeting.Id);
        var provisional = rows.Where(row => row.IsProvisionalMinutes).Select(row => row.Id).ToHashSet();
        var highlights = stored is not null && CanPresentDay(stored, sourceHash, generationInput) ? stored.Digest.Highlights.Select(point =>
        {
            var names = point.MeetingIds.Select(id =>
            {
                if (!meetingsById.TryGetValue(id, out var meeting) || SourcePresentation(meeting) is not { Version.IsManualEdit: false } view
                    || view.Version.SourceSpeakerExclusionVersion != meeting.Source.SpeakerExclusionVersion) return null;
                return view.Names;
            });
            var text = MinutesSpeakerNames.ForSharedSources(names).PresentText(point.Text);
            return point with { Text = text.Length > 0 && point.MeetingIds.Any(provisional.Contains) && !text.StartsWith("【分段纪要待核对】", StringComparison.Ordinal)
                ? "【分段纪要待核对】" + text : text };
        }).Where(point => !string.IsNullOrWhiteSpace(point.Text)).ToArray() : [];
        var draftNote = provisional.Count > 0 ? $"其中 {provisional.Count} 场分段纪要待核对。" : "";
        var coverage = $"当天 {rows.Length} 场，已有纪要 {rows.Count(r => r.HasMinutes)} 场（部分转写纪要 {rows.Count(r => r.IsPartialMinutes)} 场）；未完成转写 {rows.Count(r => !r.IsComplete)} 场，待整理 {rows.Count(r => !r.HasMinutes)} 场。重点依据当前纪要。{draftNote}时间未知 {unknown.Length} 场另列，不计入当天。";
        return Task.FromResult(new DayDashboard(day, zone, rows, unknown, highlights, [], coverage,
            review is null ? latest?.Error ?? backgroundError
                : review.Uncertain ? "上次当日重点结果不确定。请先核对用量和当前服务。"
                : "当日重点的原请求或文字服务需要核对，已暂停自动整理。",
            latest?.State ?? (stored is null ? MinutesJobState.NotRequested : MinutesJobState.Completed), stale)
            {
                Review = review,
                RetryAttempt = latest?.AttemptKey,
                Progress = MinutesProgress.For(latest),
                HighlightsUpdatedAt = stored?.CreatedAtUtc,
                IsUpdatePending = input.Count != 0 && review is null && enableAutomaticDayDigest && pending is not null
                    && (stored is null || stale) && latest?.State is null or MinutesJobState.NotRequested
            });
    }

    public Task QueueMeetingAsync(Guid meetingId, bool force = false, bool allowPartial = false, CancellationToken ct = default) =>
        QueueMeetingCoreAsync(meetingId, force, allowPartial, null, ct);

    internal Task QueueReviewedMeetingAsync(Guid meetingId, string reviewKey, CancellationToken ct = default) =>
        QueueMeetingCoreAsync(meetingId, false, false, reviewKey, ct);

    internal Task QueueReviewedMeetingAsync(Guid meetingId, string reviewKey, bool allowPartial, CancellationToken ct = default) =>
        QueueMeetingCoreAsync(meetingId, false, allowPartial, reviewKey, ct);

    private async Task QueueMeetingCoreAsync(Guid meetingId, bool force, bool allowPartial, string? reviewKey, CancellationToken ct)
    {
        EnsureInitialized();
        var submitted = Configuration;
        var submittedBinding = CaptureCredential(submitted.BaseUrl);
        await operations.WaitAsync(ct);
        try
        {
            EnsureMeetingVisible(meetingId);
            if (reviewKey is null) await ImportSourcesAsync(false, ct);
            else await ImportSourcesAsync(false, ct, allowAutoQueue: false, onlyMeeting: meetingId);
            var meeting = repository.GetMeeting(meetingId) ?? throw new KeyNotFoundException("会议不存在");
            if (!meeting.Source.IsComplete && !allowPartial) throw new InvalidOperationException("转写尚未完整完成；如需整理已有内容，请明确允许部分转写");
            if (meeting.Source.Lines.Count == 0) throw new InvalidOperationException("尚无有效转写文字");
            if (!TextServiceReady) throw new InvalidOperationException("请先核对文字服务的地址、模型和独立 API 密钥。");
            // Explicit regeneration gets one durable nonce; repeated clicks during queued/in-flight work reuse it.
            var roster = await ReadNameRosterAsync(ct);
            var review = reviewKey is null && meeting.Source.IsComplete && meeting.UnsentAutomaticReview is null
                ? null : Summary(meeting).PreviousService;
            if (submitted != Configuration || reviewKey != review?.ReviewKey
                || submittedBinding is not null && submittedBinding != TextServiceHistory.SavedBinding(credentials, submitted.BaseUrl))
                throw new InvalidOperationException("会议、任务或服务配置已改变。请重新核对后再整理。");
            EnsureMeetingJob(meeting, allowPartial, force, roster: roster,
                reviewedConfiguration: submitted with { CredentialBinding = submittedBinding },
                reviewedCredentialChange: review?.ChangedCredential == true);
            if (meeting.UnsentAutomaticReview is { } held && reviewKey is not null)
                repository.UpdateMeeting(meetingId, current => current.UnsentAutomaticReview == held
                    ? current with { UnsentAutomaticReview = null } : current);
            if (repository.GetMeeting(meetingId) is { } adopted && adopted.CurrentVersionId != meeting.CurrentVersionId)
            {
                ReconcileArchive(adopted, backgroundScan: true);
                MarkDayDigestChanged(MeetingTime.GetDay(adopted.StartUtc, Zone));
            }
        }
        finally { operations.Release(); }
        RaiseChanged(); Wake();
    }

    public Task RetryMeetingAsync(Guid meetingId, CancellationToken ct = default) =>
        RetryMeetingAsync(meetingId, allowPartial: false, ct);

    internal async Task RetryMeetingAsync(Guid meetingId, bool allowPartial, CancellationToken ct = default)
    {
        EnsureInitialized(); await operations.WaitAsync(ct);
        try
        {
            EnsureMeetingVisible(meetingId);
            await ImportSourcesAsync(false, ct);
            var meeting = repository.GetMeeting(meetingId) ?? throw new KeyNotFoundException("会议不存在");
            var configuration = MeetingConfiguration(meeting, Configuration);
            var configVersion = MeetingConfigurationVersion(configuration);
            var job = repository.GetJobs().LastOrDefault(j => j.Kind == MinutesJobKind.Meeting && j.Target == meetingId.ToString()
                && j.InputVersion == meeting.Source.InputVersion && j.ConfigurationVersion == configVersion && j.TemplateVersion == generator.TemplateVersion);
            if (job is null) throw new InvalidOperationException("当前内容尚未加入整理队列");
            if (!meeting.Source.IsComplete && !allowPartial)
                throw new InvalidOperationException("转写仍不完整，请重新勾选允许整理部分转写。");
            if (!TextServiceReady) throw new InvalidOperationException("请先核对文字服务的地址、模型和独立 API 密钥。");
            if (!CredentialMatches(job, configuration.BaseUrl))
                throw new InvalidOperationException(TextCompletionClient.CredentialChanged);
            repository.RetryJob(job.Id, configuration.EnableLongMeetingSplit);
        }
        finally { operations.Release(); }
        RaiseChanged(); Wake();
    }

    public async Task SetMeetingMetadataAsync(Guid meetingId, string title, DateTimeOffset? startUtc,
        DateTimeOffset? endUtc, CancellationToken ct = default)
    {
        EnsureInitialized(); ArgumentException.ThrowIfNullOrWhiteSpace(title); MeetingTime.Validate(startUtc, endUtc);
        await operations.WaitAsync(ct);
        try
        {
            EnsureMeetingVisible(meetingId);
            var old = repository.GetMeeting(meetingId) ?? throw new KeyNotFoundException("会议不存在");
            var name = title.Trim();
            var titleChanged = name != Summary(old).Title;
            var start = startUtc?.ToUniversalTime();
            var end = endUtc?.ToUniversalTime();
            var timeSource = start != old.StartUtc ? MeetingStartTimeSource.Manual : old.StartTimeSource;
            if (timeSource == MeetingStartTimeSource.Filename && titleChanged
                && MeetingTime.FilenameStartUtc(name, Zone) is { } namedStart && (end is null || namedStart <= end.Value))
                start = namedStart;
            repository.UpdateMeeting(meetingId, m => m with
            {
                UserTitle = titleChanged ? name : m.UserTitle, StartUtc = start, EndUtc = end, StartTimeSource = timeSource
            });
            await ImportSourcesAsync(false, ct);
            var updated = repository.GetMeeting(meetingId)!;
            ReconcileArchive(updated, backgroundScan: true, force: true);
            MarkDayDigestChanged(MeetingTime.GetDay(old.StartUtc, Zone));
            MarkDayDigestChanged(MeetingTime.GetDay(updated.StartUtc, Zone));
        }
        finally { operations.Release(); }
        RaiseChanged(); Wake();
    }

    public Task SetQuestionConfirmedAsync(string questionId, bool confirmed, CancellationToken ct = default)
    {
        EnsureInitialized(); ct.ThrowIfCancellationRequested(); repository.SetQuestionConfirmed(questionId, confirmed);
        RaiseChanged(); return Task.CompletedTask;
    }

    public async Task SaveMinutesEditAsync(Guid meetingId, string dataJson, int expectedEditRevision,
        Guid? expectedVersionId = null, CancellationToken ct = default)
    {
        EnsureInitialized();
        if (expectedVersionId is null) throw new InvalidOperationException("缺少编辑基底版本，请重新打开纪要后保存");
        await operations.WaitAsync(ct);
        try
        {
            var meeting = repository.GetMeeting(meetingId) ?? throw new KeyNotFoundException("会议不存在");
            var current = repository.GetVersion(meeting.CurrentVersionId) ?? throw new InvalidOperationException("请先生成会议纪要");
            var frozen = FindFrozenSource(current);
            await CheckSourceAsync(meeting.Source, ct);
            if (current.SourceSpeakerExclusionVersion != meeting.Source.SpeakerExclusionVersion)
                throw new InvalidOperationException("请先按当前有效转写重新整理纪要。");
            var names = frozen is not null && MinutesGenerator.HasSpeakerCodes(current.TemplateVersion)
                ? new MinutesSpeakerNames(frozen, meeting.Source,
                    confirmedOnly: MinutesGenerator.RequiresConfirmedSpeakerNames(current.TemplateVersion)) : null;
            var before = PresentVersion(meeting, current);
            if (await ReadNameRosterAsync(ct) is { Count: > 0 } roster)
                before = PresentPersonNames(meeting, before, Fingerprint(roster), new(() => new(roster)));
            var original = before.Version.Artifact;
            var rebuilt = ApprovedMinutesTemplate.Rebuild(dataJson, frozen ?? meeting.Source, current.Artifact.Auxiliary, names);
            var artifact = MinutesPresentation.KeepUnchangedEvidence(original, rebuilt);
            string? manualTitle = null;
            if (artifact.Auxiliary.Title != original.Auxiliary.Title)
                manualTitle = string.IsNullOrWhiteSpace(artifact.Auxiliary.Title) ? MeetingTitles.Original(meeting) : artifact.Auxiliary.Title.Trim();
            repository.SaveManualVersion(meetingId, artifact, expectedEditRevision, clock.GetUtcNow(), expectedVersionId.Value, manualTitle);
            ReconcileArchive(repository.GetMeeting(meetingId)!);
            MarkDayDigestChanged(MeetingTime.GetDay(meeting.StartUtc, Zone));
        }
        finally { operations.Release(); }
        RaiseChanged(); Wake();
    }

    public async Task UseMinutesVersionAsync(Guid meetingId, Guid versionId, CancellationToken ct = default)
    {
        EnsureInitialized(); await operations.WaitAsync(ct);
        try
        {
            EnsureMeetingVisible(meetingId);
            var meeting = repository.GetMeeting(meetingId) ?? throw new KeyNotFoundException("会议不存在");
            var version = repository.GetVersion(versionId) ?? throw new KeyNotFoundException("纪要版本不存在");
            if (version.SourceSpeakerExclusionVersion != await engine.GetSpeakerExclusionVersionAsync(meetingId, ct))
                throw new InvalidOperationException("此版本的发言排除与当前会议不同，可在历史中预览。");
            repository.UseVersion(meetingId, versionId);
            meeting = repository.GetMeeting(meetingId)!;
            ReconcileArchive(meeting);
            MarkDayDigestChanged(MeetingTime.GetDay(meeting.StartUtc, Zone));
        }
        finally { operations.Release(); }
        RaiseChanged(); Wake();
    }

    private IReadOnlyList<DayMeetingInput> BuildDayInput(DateOnly day, string zone, IReadOnlyList<StoredMeeting>? meetingSnapshot = null)
    {
        var result = new List<DayMeetingInput>();
        foreach (var meeting in (meetingSnapshot ?? VisibleStoredMeetings()).Where(m => MeetingTime.GetDay(m.StartUtc, zone) == day).OrderBy(m => m.StartUtc).ThenBy(m => m.Id))
            if (repository.GetVersion(meeting.CurrentVersionId) is { } version
                && version.SourceSpeakerExclusionVersion == meeting.Source.SpeakerExclusionVersion)
            {
                var auxiliary = version.Artifact.Auxiliary;
                var summary = version.IsManualEdit ? "【用户已编辑纪要】\n" + version.Artifact.PlainText : auxiliary.Summary;
                if (version.Artifact.IsProvisional && !summary.StartsWith("分段纪要待整场核对", StringComparison.Ordinal))
                    summary = "【分段纪要待核对】" + summary;
                var dayAuxiliary = version.IsManualEdit
                    ? new MeetingAuxiliary(auxiliary.Title, summary, [], [])
                    : auxiliary with { Questions = [], ActionEvidence = null, DecisionEvidence = null };
                result.Add(new(meeting.Id, meeting.UserTitle ?? auxiliary.Title,
                    version.IsPartial ? "【部分转写，可能遗漏】" + summary : summary, dayAuxiliary,
                    version.IsManualEdit, version.IsManualEdit ? version.Artifact.PlainText : null)
                {
                    RestoredLocally = version.RestoredLocally && !version.IsManualEdit,
                    RestoredDuringDayRequest = version.RestoredDuringDayRequest
                });
            }
        return result;
    }
    private async Task RunAsync()
    {
        var running = new List<Task>();
        while (!lifetime.IsCancellationRequested)
        {
            try
            {
                for (var i = running.Count - 1; i >= 0; i--)
                {
                    var finished = running[i];
                    if (!finished.IsCompleted) continue;
                    running.RemoveAt(i);
                    await finished;
                }
                while (!lifetime.IsCancellationRequested && running.Count < RunnerWidth
                    && await ClaimVisibleJobAsync(lifetime.Token) is { } job)
                    running.Add(ExecuteJobAsync(job, lifetime.Token));

                using var interval = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                interval.CancelAfter(TimeSpan.FromSeconds(30));
                var workAvailable = workWake.Reader.WaitToReadAsync(interval.Token).AsTask();
                await Task.WhenAny(running.Append(workAvailable));
                interval.Cancel();
                workWake.Reader.TryRead(out _);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                backgroundError = "会议整理后台暂不可用：" + ex.Message; RaiseChanged();
                try { await Task.Delay(1000, lifetime.Token); } catch (OperationCanceledException) { break; }
            }
        }
        try { await Task.WhenAll(running); }
        catch (Exception ex) { backgroundError = "会议整理后台暂不可用：" + ex.Message; RaiseChanged(); }
    }

    private async Task ExecuteJobAsync(MinutesJob job, CancellationToken ct)
    {
        var isDay = job.Kind == MinutesJobKind.Day;
        Interlocked.Increment(ref isDay ? ref activeDayJobs : ref activeMeetingJobs);
        try { await ExecuteJobCoreAsync(job, ct).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref isDay ? ref activeDayJobs : ref activeMeetingJobs); RaiseChanged(); }
    }

    private async Task ExecuteJobCoreAsync(MinutesJob job, CancellationToken ct)
    {
        MeetingMinutesRepository.HoldJob(job.Id);
        RaiseChanged();
        var checkpoint = CreateCheckpoint(job, null);
        var progress = new GenerationProgress(stage => { repository.SetJobStage(job.Id, stage); RaiseChanged(); });
        try
        {
            if (job.Kind == MinutesJobKind.MeetingSegment)
            {
                repository.SetJobState(job.Id, MinutesJobState.NotRequested);
                return;
            }
            var config = JsonSerializer.Deserialize<TextApiConfiguration>(job.ConfigurationJson)!;
            // Never combine old receipts and a new account. Completed historical versions are
            // never claimed. Older incomplete jobs must be reviewed before starting anew.
            if (!CredentialMatches(job, config.BaseUrl))
                throw new GenerationFailureException(TextCompletionClient.CredentialChanged);
            config = config with { CredentialBinding = job.CredentialBinding };
            if (job.Kind == MinutesJobKind.Meeting)
            {
                var source = JsonSerializer.Deserialize<MeetingTranscript>(job.InputJson)!;
                await CheckSourceAsync(source, ct);
                checkpoint = CreateCheckpoint(job, source);
                var concrete = generator as MinutesGenerator;
                if (concrete is not null) TrackWorkload(job, source, concrete);
                var artifact = await generator.GenerateAsync(source, config, checkpoint, progress, ct);
                var validLineIds = source.Lines.Select(line => line.Id).ToHashSet(StringComparer.Ordinal);
                var auxiliary = artifact.Auxiliary;
                var evidencePoints = auxiliary.Highlights.Concat(auxiliary.Questions).Concat(auxiliary.DecisionEvidence ?? []);
                var actionEvidence = auxiliary.ActionEvidence ?? [];
                if (evidencePoints.Any(point => point.LineIds.Any(id => !validLineIds.Contains(id)))
                    || actionEvidence.Any(action => action.LineIds.Count == 0 || action.LineIds.Any(id => !validLineIds.Contains(id))))
                    throw new GenerationFailureException("纪要引用了不存在的原文位置", invalidResponse: true);
                await operations.WaitAsync(ct);
                try
                {
                    await CheckSourceAsync(source, ct);
                    var now = clock.GetUtcNow();
                    var elapsed = job.RecordingEndedAtUtc is { } ended && source.IsComplete && now >= ended
                        ? now - ended : (TimeSpan?)null;
                    repository.SaveGeneratedVersion(job, new(Guid.NewGuid(), source.MeetingId, now,
                        job.InputVersion, job.ConfigurationVersion, job.TemplateVersion, artifact, IsPartial: !source.IsComplete)
                    {
                        SourceSpeakerExclusionVersion = source.SpeakerExclusionVersion,
                        RecordingToMinutesElapsed = elapsed,
                        UseFullTitle = true
                    });
                    if (workloads.TryRemove((source.MeetingId, job.ConfigurationVersion), out var sample) && elapsed is { } total)
                        concrete?.CompleteWorkload(job.ConfigurationVersion, source, total, sample);
                    var meeting = repository.GetMeeting(source.MeetingId)!;
                    ReconcileArchive(meeting);
                    MarkDayDigestChanged(MeetingTime.GetDay(meeting.StartUtc, Zone), config);
                    wake.Writer.TryWrite(true);
                }
                finally { operations.Release(); }
            }
            else
            {
                var input = JsonSerializer.Deserialize<DayGenerationInput>(job.InputJson)!;
                async Task CheckDaySourcesAsync(CancellationToken token)
                {
                    foreach (var meeting in input.Meetings)
                        if (engine.GetRecordingVisibility(meeting.MeetingId) != RecordingVisibility.Library
                            || input.ExclusionVersions?.GetValueOrDefault(meeting.MeetingId) != await engine.GetSpeakerExclusionVersionAsync(meeting.MeetingId, token))
                            throw new ObsoleteMeetingSourceException();
                }
                checkpoint = CreateCheckpoint(job, null, CheckDaySourcesAsync);
                await operations.WaitAsync(ct);
                try
                {
                    if (!IsCurrentDayInput(job, input))
                    {
                        repository.SetJobState(job.Id, MinutesJobState.NotRequested);
                        return;
                    }
                }
                finally { operations.Release(); }
                var digest = await generator.GenerateDayAsync(input.Day, input.Zone, input.Meetings, config, checkpoint, progress, ct);
                var valid = input.Meetings.Select(m => m.MeetingId).ToHashSet();
                if (digest.Highlights.Any(p => p.MeetingIds.Count == 0 || p.MeetingIds.Any(id => !valid.Contains(id))))
                    throw new GenerationFailureException("今日重点引用了未知会议", invalidResponse: true);
                var knownLines = input.Meetings.ToDictionary(m => m.MeetingId,
                    m => m.Auxiliary.Highlights.SelectMany(p => p.LineIds).ToHashSet(StringComparer.Ordinal));
                digest = new(digest.Highlights.Select(point => point with
                {
                    LineIds = point.LineIds?.Where(pair => point.MeetingIds.Contains(pair.Key) && knownLines.ContainsKey(pair.Key))
                        .Select(pair => new KeyValuePair<Guid, string[]>(pair.Key, pair.Value.Where(id => knownLines[pair.Key].Contains(id)).ToArray()))
                        .Where(pair => pair.Value.Length > 0).ToDictionary(pair => pair.Key, pair => pair.Value)
                }).ToArray());
                await operations.WaitAsync(ct);
                try
                {
                    await CheckDaySourcesAsync(ct);
                    repository.SaveDay(job, new(job.Target, input.Day, input.Zone, job.InputVersion, digest,
                        clock.GetUtcNow(), job.ConfigurationVersion, job.TemplateVersion)
                    { SourceExclusionVersions = GetDaySourceVersions(input) }, IsCurrentDayInput(job, input));
                }
                finally { operations.Release(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { await PersistFailureAsync(() => repository.RecoverInterruptedJob(job.Id)); }
        catch (ObsoleteMeetingSourceException ex) { await PersistFailureAsync(() => repository.SetJobState(job.Id, MinutesJobState.NotRequested, ex.Message)); }
        catch (Exception ex)
        {
            if (ex is GenerationFailureException { InvalidResponse: true, StepKey: { } step })
                await PersistFailureAsync(() => checkpoint.InvalidateAsync(step, CancellationToken.None));
            var uncertain = ex is GenerationFailureException { Uncertain: true }
                || ex is OperationCanceledException;
            await PersistFailureAsync(() => repository.SetJobState(job.Id, uncertain ? MinutesJobState.Uncertain : MinutesJobState.Failed,
                uncertain ? "请求结果不确定，可能已产生费用；请确认后手动重试。" + ex.Message : ex.Message));
        }
        finally
        {
            MeetingMinutesRepository.ReleaseJob(job.Id);
            if (job.Kind == MinutesJobKind.Meeting)
                workloads.TryRemove((Guid.Parse(job.Target), job.ConfigurationVersion), out _);
            RaiseChanged();
        }
    }

    private Task PersistFailureAsync(Action save) => PersistFailureAsync(() => { save(); return Task.CompletedTask; });
    private async Task PersistFailureAsync(Func<Task> save)
    {
        for (var retry = 0; retry < 3; retry++)
        {
            try { await save(); return; }
            catch (Exception error)
            {
                backgroundError = "会议任务状态保存失败：" + error.Message;
                System.Diagnostics.Trace.TraceError("{0}", error);
                try { File.AppendAllText(Path.Combine(paths.DataRoot, "minutes-recovery.log"), $"{DateTimeOffset.UtcNow:O} {error}\n"); }
                catch (Exception logError) { System.Diagnostics.Trace.TraceError("{0}", logError); }
                if (retry < 2) await Task.Delay(250 * (retry + 1));
            }
        }
    }

    private bool UsesPreviousTemplate(string template) => generator.TemplateVersion == MinutesGenerator.SpeakerCodeTemplateVersion
        && template != generator.TemplateVersion && MinutesGenerator.HasSpeakerCodes(template);

    public async ValueTask DisposeAsync()
    {
        if (disposed) return; disposed = true;
        engine.StateChanged -= EngineChanged;
        repository.TranscriptMetadataChanged -= engine.ScheduleTranscriptExport;
        settings.TextConcurrencyChanged -= TextConcurrencyChanged;
        lifetime.Cancel(); wake.Writer.TryComplete(); workWake.Writer.TryComplete();
        await Task.WhenAll(new[] { runner, scanner }.OfType<Task>());
        repository.StopReadCache();
        engine.DisconnectMeetingLibrary(this);
        lifetime.Dispose(); operations.Dispose();
    }

    private sealed record ArchiveKey(Guid? VersionId, string SourceVersion, string OutputDirectory,
        string? LegacyCaptureDirectory, DateTimeOffset? StartUtc, DateOnly? DateWithoutTime, long? DurationMs, string Zone, string? Title)
    {
        public (DateOnly? Day, TimeOnly? Clock) LocalStart() => ArchiveLocalStart(StartUtc, DateWithoutTime, Zone);
    }
    private sealed record ArchiveState(ArchiveKey Key, string? Directory, string? Error, bool ExistingOnly = false,
        string? TargetPath = null, string? Warning = null);
    private sealed record VersionPresentation(string SourceVersion, MinutesVersion Version, MinutesSpeakerNames? Names);
    private sealed record DayGenerationInput(DateOnly Day, string Zone, IReadOnlyList<DayMeetingInput> Meetings,
        IReadOnlyDictionary<Guid, string?>? ExclusionVersions = null);
    private sealed class GenerationProgress(Action<string> report) : IProgress<string>
    { public void Report(string value) => report(value); }
}
