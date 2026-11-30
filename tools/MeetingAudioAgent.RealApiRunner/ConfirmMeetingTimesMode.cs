using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.TextProcessing;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.RealApiRunner;

internal static class ConfirmMeetingTimesMode
{
    private static readonly DateOnly TargetDay = new(2026, 11, 17);
    private const string Zone = "Asia/Shanghai";
    private static readonly Dictionary<string, DateTimeOffset> ApprovedStarts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["20261117_135957_Meeting_钉钉会议.mp3"] = new(2026, 11, 17, 13, 59, 57, TimeSpan.FromHours(8)),
        ["20261117_141426_Meeting_飞书会议.mp3"] = new(2026, 11, 17, 14, 14, 26, TimeSpan.FromHours(8))
    };

    // The optional factory is an internal offline-test seam; there is no CLI provider override.
    internal static async Task<int> RunAsync(Options options, AppPaths paths, AppSettings savedSettings,
        SettingsService credentials, Func<ITextCompletionClient, IMinutesGenerator>? generatorFactory = null)
    {
        ValidateOptions(options, savedSettings);
        if (!credentials.HasTextApiKey) throw new InvalidOperationException("The saved text credential must already exist; time confirmation does not create credentials.");
        using var profileLease = await ProfileMutexLease.AcquireAsync(paths.DataRoot);
        var before = State.Read(paths);
        ValidateBefore(before, options);
        var originalJobHashes = ReadJobHashes(paths);
        var protectedFingerprint = ProtectedFingerprint(before);
        var configuration = TextApiConfiguration.From(savedSettings);
        var configurationVersion = Hash(configuration);
        var settings = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(savedSettings))!;
        settings.AutoGenerateMinutes = false;
        settings.AutoProcessNewRecordings = false;
        // These flags are in-memory only. The profile settings and API limits are never saved here.
        var auditPath = Path.Combine(paths.DataRoot, "date-confirm-audit.jsonl");
        var audit = new AuditLog(auditPath);
        var templateVersion = new MinutesGenerator(new DeniedTextClient()).TemplateVersion;
        audit.Write("date-confirm-start", new { targetDay = TargetDay, zone = Zone,
            configurationVersion, templateVersion, asrInitialized = false, asrResumed = false,
            starts = options.MeetingStarts.OrderBy(x => x.Key).Select(x => new { recordingName = x.Key, confirmedStart = x.Value }),
            before = SafeMeetingState(before), asrAttempts = before.Attempts.Count });

        await using var engine = new AgentEngine(paths, settings, new SqliteRepository(paths),
            new DeniedAudioService(), new DeniedAsrClient(), new SnapshotVoiceService(before.PersonNames));
        engine.Pause();
        var absentCredentialPath = Path.Combine(Path.GetTempPath(), "MeetingAudioAgent.AbsentCredentialViews", Guid.NewGuid().ToString("N"));
        var absentCredentials = new SettingsService(new AppPaths(absentCredentialPath));
        if (Directory.Exists(absentCredentialPath) || absentCredentials.HasTextApiKey)
            throw new InvalidOperationException("The metadata-only credential-presence view must be absent.");
        // Phase one uses only credential *presence*. No credential file is read, moved, or created;
        // ScheduleDayAsync consequently returns without inserting a temporary one-meeting job.
        await using (var metadata = new MeetingMinutesCoordinator(paths, settings, engine, absentCredentials,
            new DeniedMinutesGenerator(templateVersion)))
        {
            await metadata.InitializeAsync();
            foreach (var row in before.Meetings.OrderBy(m => m.RecordingName, StringComparer.Ordinal))
            {
                var requested = options.MeetingStarts[row.RecordingName].ToUniversalTime();
                if (row.StartUtc == requested) continue;
                var detail = await metadata.GetMeetingAsync(row.Id);
                var visibleTitle = row.UserTitle ?? detail.Meeting.Title;
                await metadata.SetMeetingMetadataAsync(row.Id, visibleTitle, requested, row.EndUtc);
                audit.Write("meeting-start-confirmed", new { row.Id, row.RecordingName,
                    oldStartUtc = row.StartUtc, startUtc = requested, preservedEndUtc = row.EndUtc,
                    preservedVisibleTitle = visibleTitle, userTitleWasImplicit = row.UserTitle is null,
                    row.CurrentVersionId, regeneratedMeeting = false });
            }
        }
        var afterMetadata = State.Read(paths);
        AssertProtectedUnchanged(before, afterMetadata, protectedFingerprint, originalJobHashes, paths);
        if (!SameHashes(originalJobHashes, ReadJobHashes(paths)))
            throw new InvalidOperationException("The metadata-only phase unexpectedly changed or inserted a job.");
        foreach (var row in afterMetadata.Meetings)
            if (row.StartUtc != options.MeetingStarts[row.RecordingName].ToUniversalTime())
                throw new InvalidOperationException("Both metadata updates must be persisted before any day network is enabled.");
        var dayInputs = BuildExpectedInputs(afterMetadata);
        var expectedDayInput = Hash(new
        {
            day = TargetDay, zone = Zone, input = dayInputs,
            versions = afterMetadata.Meetings.OrderBy(m => m.Id).Select(m => new { m.Id, m.CurrentVersionId }).ToArray()
        });
        var dayKey = Zone + "|" + TargetDay.ToString("yyyy-MM-dd");
        audit.Write("all-metadata-confirmed-before-network", new { targetDay = TargetDay,
            networkArmed = false, dayJobsInserted = 0, expectedDayInput,
            state = SafeMeetingState(afterMetadata), asrAttempts = afterMetadata.Attempts.Count });

        using var fence = new NetworkFence(audit);
        var submissions = 0;
        fence.RequestPermission = (transport, stage) => transport == "text"
            && stage?.StartsWith("day:2026-11-17/", StringComparison.Ordinal) == true
            && Interlocked.Increment(ref submissions) == 1;
        var privateResponses = new PrivateApiResponseCheckpoint(paths);
        using var textHttp = new HttpClient(new MetadataHandler("text", settings.TextApiModel, audit, fence, privateResponses))
            { Timeout = Timeout.InfiniteTimeSpan };
        using var textClient = new TextCompletionClient(settings, credentials, textHttp);
        var realGenerator = generatorFactory?.Invoke(textClient) ?? new MinutesGenerator(textClient);
        var dayOnly = new DayOnlyGenerator(new ObservedGenerator(realGenerator, fence), dayInputs, configurationVersion);
        await using var coordinator = new MeetingMinutesCoordinator(paths, settings, engine, credentials, dayOnly);
        await coordinator.InitializeAsync();
        var existing = State.Read(paths).Jobs.LastOrDefault(j => j.Kind == 1 && j.Target == dayKey
            && j.InputVersion == expectedDayInput && j.ConfigurationVersion == configurationVersion && j.TemplateVersion == templateVersion);
        if (existing?.State is MinutesJobState.Failed or MinutesJobState.Uncertain)
        {
            audit.Write("day-retry-refused", new { existing.Id, state = existing.State.ToString(), reason = "An explicit separate retry decision is required; this metadata command never retries a failed/uncertain request." });
            await coordinator.DisposeAsync();
            await ExportAsync(options, before, State.Read(paths), null, "existing-day-failure-no-retry", auditPath, submissions);
            return 2;
        }
        var dashboard = await coordinator.GetDayAsync(TargetDay);
        var reused = dashboard.Status == MinutesJobState.Completed && !dashboard.NeedsUpdate;
        if (!reused)
        {
            // Public product API creates exactly the final two-meeting day job. Preflight above
            // excludes failures, so this call cannot silently retry failed or uncertain work.
            await coordinator.RetryDayAsync(TargetDay);
            var queued = State.Read(paths);
            var newJobs = queued.Jobs.Where(j => !originalJobHashes.ContainsKey(j.Id)).ToArray();
            if (newJobs.Length != 1 || newJobs[0].Kind != 1 || newJobs[0].Target != dayKey
                || newJobs[0].InputVersion != expectedDayInput || newJobs[0].ConfigurationVersion != configurationVersion
                || newJobs[0].TemplateVersion != templateVersion)
                throw new InvalidOperationException("Only one final authorized two-meeting day job may exist before enabling network.");
            AssertProtectedUnchanged(before, queued, protectedFingerprint, originalJobHashes, paths);
            // Register the text secret only for the explicitly authorized real network phase.
            // No ASR key is loaded, and the metadata-only phase never reads a key.
            if (generatorFactory is null) SafeText.Register(credentials.LoadTextApiKey(settings.TextApiBaseUrl));
            audit.Write("final-day-queued-before-network", new { newJobs[0].Id, targetDay = TargetDay,
                expectedDayInput, configurationVersion, templateVersion, meetings = dayInputs.Select(m => m.MeetingId),
                networkArmed = false, maxHttpSubmissions = 1 });
            fence.Arm();
            var deadline = DateTimeOffset.UtcNow.AddMinutes(options.TimeoutMinutes);
            MinutesJobState? previous = null;
            while (DateTimeOffset.UtcNow < deadline)
            {
                dashboard = await coordinator.GetDayAsync(TargetDay);
                if (previous != dashboard.Status)
                {
                    audit.Write("day-state", new { targetDay = TargetDay, state = dashboard.Status.ToString(), dashboard.NeedsUpdate,
                        error = SafeText.Error(dashboard.DayError), submissions });
                    Console.WriteLine(JsonSerializer.Serialize(new { targetDay = TargetDay, dayState = dashboard.Status.ToString(), dashboard.NeedsUpdate, submissions }));
                    previous = dashboard.Status;
                }
                if (dashboard.Status is MinutesJobState.Completed or MinutesJobState.Failed or MinutesJobState.Uncertain) break;
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
            if (dashboard.Status is MinutesJobState.Queued or MinutesJobState.Generating)
                fence.Stop("Date confirmation run ended before the day job reached a terminal state.");
        }
        else audit.Write("completed-day-reused", new { targetDay = TargetDay, submissions = 0, noMetadataRegeneration = true });
        dashboard = await coordinator.GetDayAsync(TargetDay);
        await coordinator.DisposeAsync();
        var final = State.Read(paths);
        AssertProtectedUnchanged(before, final, protectedFingerprint, originalJobHashes, paths);
        var outcome = dashboard.Status == MinutesJobState.Completed && !dashboard.NeedsUpdate ? (reused ? "reused-completed-day" : "completed-day") : "day-not-completed";
        audit.Write("date-confirm-finished", new { outcome, targetDay = TargetDay, submissions, after = SafeMeetingState(final), asrAttempts = final.Attempts.Count });
        await ExportAsync(options, before, final, dashboard, outcome, auditPath, submissions);
        return dashboard.Status == MinutesJobState.Completed && !dashboard.NeedsUpdate ? 0 : 2;
    }

    private static void ValidateOptions(Options options, AppSettings settings)
    {
        foreach (var flag in new[] { "config", "input-dir", "asr-endpoint", "asr-model", "text-endpoint", "text-model", "text-output-limit", "reasoning-effort", "ffmpeg", "voice-model" })
            if (options.Get(flag) is not null) throw new ArgumentException("Time confirmation preserves stored configuration; omit --" + flag);
        if (options.MeetingStarts.Count != ApprovedStarts.Count || options.MeetingStarts.Any(p =>
                !ApprovedStarts.TryGetValue(p.Key, out var approved) || p.Value.Offset != TimeSpan.FromHours(8) || p.Value != approved))
            throw new ArgumentException("Supply the two explicitly confirmed filename/start mappings with their +08:00 Beijing offsets.");
        if (settings.MeetingsTimeZoneId != Zone || settings.TextReasoningEffort != "high" || settings.TextOutputTokenLimit != 65536
            || settings.TextRequestTimeoutSeconds != 1200 || settings.TextMaxRateLimitRetries != 0
            || settings.ApiBaseUrl != "https://dashscope.aliyuncs.com"
            || settings.TextApiBaseUrl != "https://ark.cn-beijing.volces.com/api/plan/v3"
            || settings.TextApiModel != "deepseek-v4.1-flash-economy")
            throw new InvalidOperationException("The saved authorized endpoint/model/high/65536/1200/zero-retry/timezone settings must already match; this mode never changes them.");
        var output = Path.GetFullPath(options.Required("output-dir"));
        if (!Path.IsPathFullyQualified(options.Required("output-dir"))
            || Directory.Exists(output) && Directory.EnumerateFiles(output, "验收报告.md", SearchOption.TopDirectoryOnly).Any())
            throw new InvalidOperationException("Use an independent supplementary output directory, without an existing acceptance report.");
    }
    private static void ValidateBefore(State state, Options options)
    {
        if (state.Recordings.Count != 2 || state.Meetings.Count != 2 || state.Recordings.Any(r => r.State != RecordingState.Completed)
            || state.Chunks.Count == 0 || state.Chunks.Any(c => c.State != ChunkState.Completed)
            || state.Jobs.Any(j => j.State is MinutesJobState.Queued or MinutesJobState.Generating))
            throw new InvalidOperationException("Exclusive time confirmation requires exactly two complete recordings and no active jobs.");
        foreach (var row in state.Meetings)
        {
            if (!options.MeetingStarts.TryGetValue(row.RecordingName, out var requested) || !row.Source.IsComplete || row.Source.Lines.Count == 0
                || !state.Recordings.Any(r => r.Id == row.Id && r.Name == row.RecordingName)
                || state.Versions.All(v => v.Id != row.CurrentVersionId))
                throw new InvalidOperationException("Every filename must identify one complete existing transcript with an adopted minutes version.");
            MeetingTime.Validate(requested.ToUniversalTime(), row.EndUtc);
        }
        if (state.Jobs.Any(j => j.Kind == 1 && j.Target == Zone + "|2026-11-17" && j.State is MinutesJobState.Failed or MinutesJobState.Uncertain))
            throw new InvalidOperationException("A prior target-day failure/uncertain request exists. This metadata command does not automatically retry it.");
    }
    private static IReadOnlyList<DayMeetingInput> BuildExpectedInputs(State state) => state.Meetings.OrderBy(m => m.StartUtc).ThenBy(m => m.Id).Select(m =>
    {
        var version = state.Versions.Single(v => v.Id == m.CurrentVersionId);
        var auxiliary = version.Artifact.Auxiliary;
        var summary = version.IsManualEdit ? "【用户已编辑纪要】\n" + version.Artifact.PlainText : auxiliary.Summary;
        var dayAuxiliary = version.IsManualEdit ? new MeetingAuxiliary(auxiliary.Title, summary, [], []) : auxiliary;
        return new DayMeetingInput(m.Id, m.UserTitle ?? auxiliary.Title, version.IsPartial ? "【部分转写，可能遗漏】" + summary : summary,
            dayAuxiliary, version.IsManualEdit, version.IsManualEdit ? version.Artifact.PlainText : null);
    }).ToArray();
    private static object SafeMeetingState(State state) => state.Meetings.OrderBy(m => m.RecordingName).Select(m => new
    {
        m.Id, m.RecordingName, m.StartUtc, m.EndUtc, m.CurrentVersionId, m.CandidateVersionId,
        sourceInputVersion = m.Source.InputVersion,
        needsUpdate = state.Versions.Single(v => v.Id == m.CurrentVersionId).InputVersion != m.Source.InputVersion,
        currentIsManualEdit = state.Versions.Single(v => v.Id == m.CurrentVersionId).IsManualEdit,
        currentVersionInput = state.Versions.Single(v => v.Id == m.CurrentVersionId).InputVersion,
        versionIds = state.Versions.Where(v => v.MeetingId == m.Id).Select(v => v.Id).Order().ToArray()
    }).ToArray();
    private static string ProtectedFingerprint(State state) => Hash(new { state.Recordings, state.Chunks, state.Attempts, state.Utterances, state.Versions, state.Questions, state.PersonNames });
    private static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))));
    private static Dictionary<Guid, string> ReadJobHashes(AppPaths paths)
    {
        using var snapshot = new ReadOnlyDatabaseSnapshot();
        var copy = snapshot.Capture(paths.MeetingsDatabasePath);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT id,payload FROM jobs ORDER BY rowid";
        using var rows = cmd.ExecuteReader(); var result = new Dictionary<Guid, string>();
        while (rows.Read()) result.Add(Guid.Parse(rows.GetString(0)), Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rows.GetString(1)))));
        return result;
    }
    private static bool SameHashes(Dictionary<Guid, string> a, Dictionary<Guid, string> b) => a.Count == b.Count && a.All(p => b.GetValueOrDefault(p.Key) == p.Value);
    private static void AssertProtectedUnchanged(State before, State after, string fingerprint, Dictionary<Guid, string> originalJobs, AppPaths paths)
    {
        if (ProtectedFingerprint(after) != fingerprint) throw new InvalidOperationException("ASR, adopted/manual versions, questions, or identities changed unexpectedly.");
        foreach (var row in before.Meetings)
        {
            var next = after.Meetings.Single(m => m.Id == row.Id);
            if (row.CurrentVersionId != next.CurrentVersionId || row.CandidateVersionId != next.CandidateVersionId || row.EndUtc != next.EndUtc
                || (row.UserTitle is not null && row.UserTitle != next.UserTitle))
                throw new InvalidOperationException("Adopted versions, explicit titles, candidate versions, and existing end times must be preserved.");
        }
        var jobHashes = ReadJobHashes(paths);
        if (originalJobs.Any(p => jobHashes.GetValueOrDefault(p.Key) != p.Value)) throw new InvalidOperationException("A historical job payload was changed unexpectedly.");
    }
    private static async Task ExportAsync(Options options, State before, State after, DayDashboard? dashboard, string outcome, string auditPath, int submissions)
    {
        var output = Path.GetFullPath(options.Required("output-dir")); Directory.CreateDirectory(output);
        var metadata = new { targetDay = TargetDay, timeZoneId = Zone, outcome, submissions,
            asrAttemptsBefore = before.Attempts.Count, asrAttemptsAfter = after.Attempts.Count,
            before = SafeMeetingState(before), after = SafeMeetingState(after),
            originalMinutesRegenerated = false, sourceTimeChangeMarksOriginalMinutesNeedsUpdate = true,
            note = "The original adopted/manual minutes and their generation-time empty date fields are retained. Metadata changes the transcript fingerprint, so the original minutes remain visibly stale. Day highlights use those retained adopted minutes and still require semantic review." };
        await File.WriteAllTextAsync(Path.Combine(output, "会议时间补录结果.json"), JsonSerializer.Serialize(metadata, Program.Json));
        if (dashboard is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(output, "2026-11-17_日汇总与时间线.json"), JsonSerializer.Serialize(dashboard, Program.Json));
            var text = new StringBuilder("# 2026-11-17 日汇总与时间线\n\n").AppendLine(dashboard.Coverage).AppendLine()
                .AppendLine($"状态：{dashboard.Status}；日摘要待更新：{dashboard.NeedsUpdate}。").AppendLine();
            foreach (var meeting in dashboard.Meetings)
                text.AppendLine($"- {meeting.StartUtc?.ToOffset(TimeSpan.FromHours(8)):yyyy-MM-dd HH:mm:ss zzz} · {meeting.Title}；原会议纪要待更新：{meeting.NeedsUpdate}；版本：{meeting.CurrentVersionId}。");
            text.AppendLine().AppendLine("## 自动重点").AppendLine();
            foreach (var point in dashboard.Highlights) text.AppendLine("- " + point.Text);
            text.AppendLine().AppendLine("## 待确认事项").AppendLine();
            foreach (var question in dashboard.Questions) text.AppendLine($"- {question.Text}（会议 {question.MeetingId}；确认状态 {question.Confirmed}）");
            await File.WriteAllTextAsync(Path.Combine(output, "2026-11-17_日汇总与时间线.md"), text.ToString());
        }
        File.Copy(auditPath, Path.Combine(output, "日期补录安全审计.jsonl"), overwrite: true);
        await File.WriteAllTextAsync(Path.Combine(output, "时间补录说明.md"),
            "# 已确认会议时间\n\n两场开始时间按用户确认补录为北京时间 2026-11-17 13:59:57、14:14:26。ASR 未启动或重发，原有会议标题、结束时间、采用/人工版本及问题确认保留。\n\n原纪要生成时日期为空；本次时间更新改变源输入版本，原纪要保持原样并显示待更新。本模式没有重生成会议或把旧版本重标为新鲜。日摘要按这两份仍需语义校订的已采用纪要生成，须结合父目录“内容核对清单.md”核对，日摘要完成不代表问题已修正。\n\n实际 DayDashboard（时间线、覆盖、重点、问题及 NeedsUpdate）见本目录 JSON。失败或不确定请求不会由本命令自动重试。父目录原验收报告和两场原始导出保持不变。\n");
        Console.WriteLine(JsonSerializer.Serialize(new { outcome, targetDay = TargetDay, submissions, outputDirectory = output, asrAttemptsUnchanged = before.Attempts.Count == after.Attempts.Count }));
    }

    private sealed class DayOnlyGenerator(IMinutesGenerator inner, IReadOnlyList<DayMeetingInput> expected, string configurationVersion) : IMinutesGenerator
    {
        public string TemplateVersion => inner.TemplateVersion;
        public Task<MinutesArtifact> GenerateAsync(MeetingTranscript source, TextApiConfiguration configuration, IGenerationCheckpoint checkpoint,
            IProgress<string>? progress = null, CancellationToken ct = default) => throw new GenerationFailureException("Meeting regeneration is disabled during time confirmation.");
        public Task<DayDigest> GenerateDayAsync(DateOnly day, string timeZoneId, IReadOnlyList<DayMeetingInput> meetings, TextApiConfiguration configuration,
            IGenerationCheckpoint checkpoint, IProgress<string>? progress = null, CancellationToken ct = default)
        {
            if (day != TargetDay || timeZoneId != Zone || Hash(meetings) != Hash(expected) || Hash(configuration) != configurationVersion)
                throw new GenerationFailureException("Only the final exact two-meeting target-day input and saved configuration are authorized.");
            return inner.GenerateDayAsync(day, timeZoneId, meetings, configuration, checkpoint, progress, ct);
        }
    }
    private sealed class DeniedMinutesGenerator(string version) : IMinutesGenerator
    {
        public string TemplateVersion => version;
        public Task<MinutesArtifact> GenerateAsync(MeetingTranscript source, TextApiConfiguration configuration, IGenerationCheckpoint checkpoint, IProgress<string>? progress = null, CancellationToken ct = default) => throw new GenerationFailureException("Metadata phase does not generate minutes.");
        public Task<DayDigest> GenerateDayAsync(DateOnly day, string timeZoneId, IReadOnlyList<DayMeetingInput> meetings, TextApiConfiguration configuration, IGenerationCheckpoint checkpoint, IProgress<string>? progress = null, CancellationToken ct = default) => throw new GenerationFailureException("Metadata phase does not generate day digests.");
    }
    private sealed class DeniedTextClient : ITextCompletionClient
    {
        public Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt, CancellationToken ct = default) => throw new InvalidOperationException("Network is disabled in the metadata phase.");
        public Task<TextConnectionResult> TestConnectionAsync(TextApiConfiguration configuration, string? unsavedApiKey = null, CancellationToken ct = default) => throw new InvalidOperationException("Network is disabled in the metadata phase.");
    }
    private sealed class DeniedAsrClient : IAsrClient
    { public Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default) => throw new InvalidOperationException("ASR is disabled in time confirmation."); }
    private sealed class DeniedAudioService : IAudioService
    { public Task<IReadOnlyList<Chunk>> PrepareAsync(Recording recording, CancellationToken ct = default) => throw new InvalidOperationException("Audio preparation is disabled in time confirmation."); }
    private sealed class SnapshotVoiceService(IReadOnlyDictionary<Guid, string> names) : IVoiceService
    {
        public Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PersonProfile>>(names.Select(p => new PersonProfile(p.Key, p.Value, 0, null)).ToArray());
        public Task<VoiceStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(new VoiceStatus(false, "Metadata-only identity snapshot", null));
        private static InvalidOperationException Disabled() => new("Voice mutations and matching are disabled in time confirmation.");
        public Task<VoiceMatchResult> MatchAsync(VoiceMatchRequest request, CancellationToken ct = default) => throw Disabled();
        public Task<PersonProfile> CreatePersonAsync(string name, CancellationToken ct = default) => throw Disabled();
        public Task RenamePersonAsync(Guid personId, string name, CancellationToken ct = default) => throw Disabled();
        public Task<IReadOnlyList<VoiceSampleInfo>> GetSamplesAsync(Guid personId, CancellationToken ct = default) => throw Disabled();
        public Task<VoiceSampleInfo> RegisterSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default) => throw Disabled();
        public Task RemoveSampleAsync(Guid sampleId, CancellationToken ct = default) => throw Disabled();
        public Task MergePersonsAsync(Guid sourcePersonId, Guid targetPersonId, CancellationToken ct = default) => throw Disabled();
        public Task DeletePersonAsync(Guid personId, CancellationToken ct = default) => throw Disabled();
        public Task BackupAsync(string destinationPath, CancellationToken ct = default) => throw Disabled();
    }
}

// Windows mutex ownership is thread-affine. One dedicated thread owns/releases the
// same App mutex while async work continues, preventing accidental abandoned ownership.
internal sealed class ProfileMutexLease : IDisposable
{
    private readonly ManualResetEventSlim release = new();
    private readonly TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread owner;
    private ProfileMutexLease(string root)
    {
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserName + "|"
            + Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant())))[..24];
        owner = new Thread(() =>
        {
            try
            {
                using var mutex = new Mutex(true, @"Local\MeetingAudioAgent-" + identity, out var created);
                if (!created) { ready.TrySetResult(false); return; }
                ready.TrySetResult(true);
                try { release.Wait(); } finally { mutex.ReleaseMutex(); }
            }
            catch (Exception ex) { ready.TrySetException(ex); }
        }) { IsBackground = true, Name = "MeetingAudioAgent profile exclusivity" };
        owner.Start();
    }
    public static async Task<ProfileMutexLease> AcquireAsync(string root)
    {
        var lease = new ProfileMutexLease(root);
        if (await lease.ready.Task) return lease;
        lease.Dispose(); throw new InvalidOperationException("The same profile is already open in the App or another confirmation process.");
    }
    public void Dispose() { release.Set(); owner.Join(); release.Dispose(); }
}
