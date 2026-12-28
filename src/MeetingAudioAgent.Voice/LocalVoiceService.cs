using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Settings;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MeetingAudioAgent.Voice.Tests")]

namespace MeetingAudioAgent.Voice;

/// <summary>Returns local identity suggestions only. The Core engine owns manual assignments and lock protection.</summary>
public sealed partial class LocalVoiceService : IVoiceService, IMeetingVoiceService, IMeetingPageVoiceEnrollment, IDisposable
{
    private readonly AppPaths paths;
    private readonly AppSettings settings;
    private readonly VoiceRepository repository;
    private readonly SemaphoreSlim gate = new(1,1);
    private CampPlusExtractor? extractor;
    private string? loadedModelPath;
    private volatile bool disposed;
    private readonly TimeSpan modelIdleTime;
    private readonly CancellationTokenSource shutdown = new();
    private Task? idleRelease;
    private long lastUse;
    internal bool IsModelLoaded => Volatile.Read(ref extractor) is not null;

    public LocalVoiceService(AppPaths paths, AppSettings settings) : this(paths, settings, TimeSpan.FromSeconds(90)) { }

    internal LocalVoiceService(AppPaths paths, AppSettings settings, TimeSpan modelIdleTime)
    {
        this.paths = paths; this.settings = settings;
        this.modelIdleTime = modelIdleTime;
        repository = new VoiceRepository(paths.VoiceDatabasePath,paths.VoiceSamplesDirectory);
    }
    public Task<VoiceStatus> GetStatusAsync(CancellationToken ct = default) => Run(() => Status(ct),ct);
    public Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct = default) => Run(repository.Persons,ct);
    public Task<PersonProfile> CreatePersonAsync(string name,CancellationToken ct = default) => Run(() => repository.Create(name),ct);
    public Task RenamePersonAsync(Guid personId,string name,CancellationToken ct = default) => Run(() => repository.Rename(personId,name),ct);
    public Task SetPersonAliasesAsync(Guid personId, IReadOnlyList<string> aliases, CancellationToken ct = default) =>
        Run(() => repository.SetAliases(personId, aliases), ct);
    public Task<IReadOnlyList<VoiceSampleInfo>> GetSamplesAsync(Guid personId,CancellationToken ct = default) => Run(() => { repository.EnsurePerson(personId); return repository.Samples(personId); },ct);
    public Task RemoveSampleAsync(Guid sampleId,CancellationToken ct = default) => Run(() => repository.RemoveSample(sampleId),ct);
    public Task MergePersonsAsync(Guid sourcePersonId,Guid targetPersonId,CancellationToken ct = default) => Run(() => repository.Merge(sourcePersonId,targetPersonId),ct);
    public Task DeletePersonAsync(Guid personId,CancellationToken ct = default) => Run(() => repository.Delete(personId),ct);

    private VoiceVector[] ReferencesFor(HashSet<Guid> recordings)
    {
        var eligible = repository.Vectors().Where(v => !recordings.Any(v.FromMeeting)).ToArray();
        var present = eligible.Select(v => v.SampleId).ToHashSet();
        return eligible.Where(v => v.Learning?.ReferenceSamples.All(present.Contains) != false).ToArray();
    }

    public Task<VoiceMatchResult> MatchAsync(VoiceMatchRequest request,CancellationToken ct = default) => Run(() =>
    {
        if (request.ClusteringOnly) return new VoiceMatchResult(null, null, null, "短发言仅用于会议内分组。");
        try
        {
            var status = Status(ct);
            if (!status.Available) return new VoiceMatchResult(null,null,null,status.Message) { RetryableFailure = true };
            var vectors = ReferencesFor([request.RecordingId]);
            if (!vectors.Any(vector => vector.ModelVersion == ModelManifest.Version && vector.PreprocessingVersion == PreprocessingVersion))
                return new VoiceMatchResult(null,null,null,"没有相同模型及预处理版本的已确认人物样本。");
            using var source = new FileStream(request.WavPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (request.ExpectedSourceSha256 is { Length: 64 } expected &&
                !string.Equals(Convert.ToHexStringLower(SHA256.HashData(source)), expected, StringComparison.OrdinalIgnoreCase))
                return new VoiceMatchResult(null,null,null,"音频处理副本与转写时的版本不一致。") { RetryableFailure = true };
            var selected = VoiceQuality.Select(VoiceQuality.ReadWave(request.WavPath),request.Ranges);
            ct.ThrowIfCancellationRequested(); var vector = extractor!.Extract(selected.Samples); ct.ThrowIfCancellationRequested();
            return VoiceMatcher.Match(vector, ModelManifest.Version, PreprocessingVersion, vectors,
                settings.VoiceMatchThreshold, settings.VoiceMatchMargin, request.MicrophoneSelfPersonId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { return new VoiceMatchResult(null,null,null,"人物未知："+ex.Message) { RetryableFailure = ex is not VoiceQualityException }; }
    },ct);

    public string EmbeddingVersion => ModelManifest.Version + "/" + PreprocessingVersion + "/query-quality-v2";

    public Task<IReadOnlyList<VoiceScopeEmbedding>> ExtractChunkEmbeddingsAsync(IReadOnlyList<VoiceMatchRequest> requests,
        CancellationToken ct = default) => Run<IReadOnlyList<VoiceScopeEmbedding>>(() =>
    {
        if (requests.Count == 0) return [];
        var first = requests[0];
        if (first.ExpectedSourceSha256 is not { Length: 64 } hash || requests.Any(request =>
                request.ChunkId != first.ChunkId || request.WavPath != first.WavPath ||
                !string.Equals(hash, request.ExpectedSourceSha256, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("声音向量缓存需要同一转写分片和音频指纹。");

        var results = new List<VoiceScopeEmbedding>(requests.Count);
        if (!File.Exists(first.WavPath) || !Status(ct).Available) return results;

        // Hold a read lease so the audio hashed for this cache entry is the audio read below.
        using var source = new FileStream(first.WavPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(source)), hash, StringComparison.OrdinalIgnoreCase))
            return results;
        var pcm = VoiceQuality.ReadWave(first.WavPath);
        foreach (var request in requests)
        {
            ct.ThrowIfCancellationRequested();
            float[]? vector = null;
            try
            {
                if (request.ClusteringOnly && request.OverlapDurationMs is > 0)
                    throw new VoiceQualityException("短发言需要无重叠的清晰人声。");
                var selected = request.ClusteringOnly ? VoiceQuality.SelectForMeetingCluster(pcm, request.Ranges)
                    : VoiceQuality.Select(pcm, request.Ranges, minimumDurationMs: 2500);
                if (!request.ClusteringOnly && request.OverlapDurationMs is { } overlapMs)
                {
                    var voiced = LocalRecordingSpeechDetector.MeasureContinuousSpeech(pcm, selected.UsedRanges.Single(), ct);
                    // Conservative bound: all overlapped time can contain speech. Silence never improves this ratio.
                    if (voiced < 2500 || overlapMs * 4 > voiced)
                        throw new VoiceQualityException("插话后缺少足够连续、清晰的人声。");
                }
                var enrolled = request.ClusteringOnly ? null
                    : repository.FindEnrolledEmbedding(hash, selected.UsedRanges, ModelManifest.Version, PreprocessingVersion);
                vector = enrolled ?? extractor!.Extract(selected.Samples);
            }
            catch (VoiceQualityException)
            {
                // The same audio and ranges will fail the same quality check on later runs.
            }
            results.Add(new(request.SpeakerScopeKey, request.ChunkId, vector) { ClusteringOnly = request.ClusteringOnly });
        }
        return results;
    }, ct);

    public Task<IReadOnlyList<VoiceClusterMatch>> MatchCachedMeetingAsync(IReadOnlyList<VoiceScopeEmbedding> scopes,
        CancellationToken ct = default) => Run(() =>
    {
        var recordings = scopes.Select(scope => scope.RecordingId).OfType<Guid>().ToHashSet();
        var references = ReferencesFor(recordings);
        return VoiceMatcher.MatchMeeting(scopes, references, ModelManifest.Version, PreprocessingVersion, ct,
            settings.VoiceMatchThreshold, settings.VoiceMatchMargin);
    }, ct);

    public Task<VoiceSampleInfo> RegisterSampleAsync(VoiceEnrollmentRequest request,CancellationToken ct = default) =>
        Run(() => RegisterSample(request, ct).Sample, ct);

    public Task<VoiceRegistration> RegisterConfirmedSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default) =>
        Run(() => RegisterSample(request, ct), ct);

    public Task<bool> BackfillConfirmedSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default) => Run(() =>
    {
        if (!request.UserConfirmed || !request.FromAssignment || request.ExpectedSourceSha256 is not { Length: 64 } sourceHash)
            throw new ArgumentException("历史样本需要已确认的人物归属和原音频指纹。");
        repository.EnsurePerson(request.PersonId);
        var enrolled = ReusableSamples(request, repository.SamplesFromSource(sourceHash));
        var pending = UnenrolledRanges(request.Ranges, enrolled);
        if (pending.Count == 0) return false;

        var ranges = string.Join(',', request.Ranges.Select(range =>
            FormattableString.Invariant($"{range.StartMs}:{range.EndMs}:{range.IsOverlapping}")));
        var qualityKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{sourceHash.ToUpperInvariant()}|{PreprocessingVersion}|{ranges}")));
        if (repository.SkipHistoricalEnrollment(request.PersonId, request.ChunkId, sourceHash, qualityKey))
            return false;

        // Only retry uncovered ranges, even when an explicitly withdrawn sample and a new
        // range share an audio chunk. Only a fresh user action can re-enroll withdrawn audio.
        try { return RegisterSample(request with { Ranges = pending }, ct) is { Added: true, Sample.IsPaused: false }; }
        catch (VoiceQualityException)
        {
            // A byte-identical clip and identical ranges cannot acquire higher quality by being retried.
            repository.RecordHistoricalQualityRejection(request.PersonId, request.ChunkId, qualityKey);
            return false;
        }
    }, ct);

    private VoiceRegistration RegisterSample(VoiceEnrollmentRequest request, CancellationToken ct)
    {
        if (!request.UserConfirmed) throw new InvalidOperationException("注册声音样本前必须人工确认人物及清晰单人区间。");
        repository.EnsurePerson(request.PersonId);
        // Keep the exact processed source read-only until its selected audio and provenance
        // hash are committed. A concurrently writable/replaced input cannot be enrolled.
        using var source = new FileStream(request.WavPath,FileMode.Open,FileAccess.Read,FileShare.Read);
        var hash = Convert.ToHexStringLower(SHA256.HashData(source));
        if (request.ExpectedSourceSha256 is { Length: > 0 } expected &&
            !string.Equals(hash, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("转写使用的音频片段已变化，请恢复原处理副本后再提取声音样本。");
        var ranges = request.Ranges;
        // Continued recordings copy the transcript with new IDs, but the processed WAV and local ranges are the same.
        var existing = repository.SamplesFromSource(hash);
        if (existing.Any(sample => sample.PersonId != request.PersonId &&
                !sample.PausedForSourceCorrection &&
                sample.Ranges.Any(prior => ranges.Any(range => Overlaps(prior, range)))))
            throw new InvalidOperationException("这段声音已归档给另一位人物，请到「人物」页核对归属。");
        var enrolled = ReusableSamples(request, existing)
            .Where(sample => !(sample.PausedForSourceCorrection &&
                (sample.Id == request.ReplacingPausedSampleId || sample.ReviewReason == VoiceSampleInfo.AssignmentUndoneReason ||
                    sample.FromAutomaticMeetingPage &&
                    sample.ReviewReason == VoiceSampleInfo.MeetingPageRevokedReason))).ToArray();
        var covering = enrolled.Where(sample => sample.Ranges.Any(prior => ranges.Any(range => Overlaps(prior, range)))).ToArray();
        foreach (var sample in covering.Where(sample => !request.PreserveExistingSamples && sample.FromAutomaticMeetingPage
            && (!sample.IsPaused || sample.IsMeetingCandidate)
            && sample.Ranges.All(prior => ranges.Any(range => !range.IsOverlapping && range.StartMs <= prior.StartMs
                && range.EndMs >= prior.EndMs))))
        {
            repository.ConfirmMeetingPageSample(sample);
            covering[Array.IndexOf(covering, sample)] = sample with { FromAutomaticMeetingPage = false, IsPaused = false, ReviewReason = "" };
        }
        var active = covering.Where(sample => !sample.IsPaused).ToArray();
        var reused = active.Select(sample => sample.Id).ToArray();
        var reusedRanges = active.SelectMany(sample => sample.Ranges).ToArray();
        ranges = UnenrolledRanges(ranges, covering);
        VoiceRegistration Result(VoiceSampleInfo sample, bool added, string? warning = null) =>
            new(sample, added) { ReusedSampleIds = reused, ReusedRanges = reusedRanges, Warning = warning };
        if (ranges.Count == 0 && covering.Length > 0)
            return Result(covering.FirstOrDefault(sample => sample.IsPaused) ?? covering[0], false);
        try { return Result(CreateSample(request, ranges, hash, ct), true); }
        catch (Exception error) when (request.PreserveExistingSamples && active.Length > 0 && error is not OperationCanceledException)
        {
            // Existing active intervals still count even when quality or model checks fail for the rest.
            return Result(active[0], false, "这次未能保存部分声音样本。 " + error.Message);
        }
    }

    private VoiceSampleInfo CreateSample(VoiceEnrollmentRequest request, IReadOnlyList<TimeRange> ranges, string hash, CancellationToken ct)
    {
        var pcm = VoiceQuality.ReadWave(request.WavPath);
        var selected = VoiceQuality.Select(pcm, ranges,
            minimumDurationMs: request.FromAssignment ? 2500 : 3000);
        foreach (var part in request.Components.Where(part => part.FromOverlappingLine))
            foreach (var used in selected.UsedRanges.Where(range => range.StartMs < part.EndMs && range.EndMs > part.StartMs))
            {
                var clean = new TimeRange(Math.Max(part.StartMs, used.StartMs!.Value), Math.Min(part.EndMs, used.EndMs!.Value));
                if (LocalRecordingSpeechDetector.MeasureContinuousSpeech(pcm, clean, ct) < 5000)
                    throw new VoiceQualityException("重叠发言中的确认切片需要至少 5 秒连续人声。");
            }
        var status = Status(ct); if (!status.Available) throw new InvalidOperationException(status.Message);
        ct.ThrowIfCancellationRequested(); var vector = extractor!.Extract(selected.Samples); ct.ThrowIfCancellationRequested();
        var conflictReason = EnrollmentConflict(request.PersonId, vector);
        var id = Guid.NewGuid(); var audioPath = Path.Combine(paths.VoiceSamplesDirectory,id.ToString("N")+".wav");
        var temporary = audioPath+".tmp";
        try
        {
            VoiceQuality.WriteWave(temporary,selected.Pcm); File.Move(temporary,audioPath);
            var info = new VoiceSampleInfo(id,request.PersonId,request.RecordingId,audioPath,selected.UsedRanges,ModelManifest.Version,PreprocessingVersion,DateTimeOffset.UtcNow)
            {
                ChunkId = request.ChunkId,
                FromAssignment = request.FromAssignment,
                IsPaused = conflictReason is not null,
                ReviewReason = conflictReason ?? string.Empty,
                Components = request.Components.SelectMany(component => selected.UsedRanges
                    .Where(range => range.StartMs < component.EndMs && range.EndMs > component.StartMs)
                    .Select(range => component with { StartMs = Math.Max(component.StartMs, range.StartMs!.Value),
                        EndMs = Math.Min(component.EndMs, range.EndMs!.Value) })).OrderBy(component => component.StartMs).ToArray()
            };
            repository.Add(info,request.ChunkId,Path.GetFullPath(request.WavPath),vector,selected,hash);
            return info;
        }
        catch { if(File.Exists(audioPath)) File.Delete(audioPath); throw; }
        finally { if(File.Exists(temporary)) File.Delete(temporary); }
    }

    private VoiceSampleInfo[] ReusableSamples(VoiceEnrollmentRequest request, IReadOnlyList<VoiceSampleInfo> existing) =>
        existing.Where(sample => sample.PersonId == request.PersonId && sample.ModelVersion == ModelManifest.Version &&
            sample.PreprocessingVersion == PreprocessingVersion && File.Exists(sample.AudioPath)).ToArray();

    private static IReadOnlyList<TimeRange> UnenrolledRanges(IReadOnlyList<TimeRange> requested, IReadOnlyList<VoiceSampleInfo> enrolled)
    {
        if (enrolled.Count == 0) return requested;
        var known = enrolled.SelectMany(sample => sample.Ranges).OrderBy(range => range.StartMs).ToArray();
        var ranges = new List<TimeRange>();
        foreach (var range in requested)
        {
            if (range.IsOverlapping || range.StartMs is not { } start || range.EndMs is not { } end || start < 0 || end <= start)
            {
                ranges.Add(range); // The original quality check reports invalid input.
                continue;
            }
            foreach (var prior in known)
            {
                if (prior.StartMs is not { } knownStart || prior.EndMs is not { } knownEnd || knownEnd <= start) continue;
                if (knownStart >= end) break;
                if (knownStart - start >= 2500) ranges.Add(new(start, knownStart));
                start = Math.Max(start, knownEnd);
                if (start >= end) break;
            }
            if (end - start >= 2500) ranges.Add(new(start, end));
        }
        return ranges;
    }

    private static bool Overlaps(TimeRange first, TimeRange second) =>
        first.StartMs < second.EndMs && second.StartMs < first.EndMs;

    public Task BackupAsync(string destinationPath,CancellationToken ct = default) => Run(() =>
    {
        var full = Path.GetFullPath(destinationPath);
        if (Directory.Exists(full)) throw new ArgumentException("请选择声音资料备份ZIP文件路径。");
        if (File.Exists(full)) throw new IOException("备份目标已存在，请选择新文件名。");
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var stage = Path.Combine(Path.GetTempPath(),"MeetingAudioAgent-VoiceBackup-"+Guid.NewGuid().ToString("N"));
        var temporary = full+"."+Guid.NewGuid().ToString("N")+".tmp"; Directory.CreateDirectory(stage);
        try
        {
            repository.BackupDatabase(Path.Combine(stage,"voices.db"));
            Directory.CreateDirectory(Path.Combine(stage,"voice-samples"));
            var samples = repository.Samples();
            foreach(var sample in samples)
            {
                ct.ThrowIfCancellationRequested();
                File.Copy(sample.AudioPath,Path.Combine(stage,"voice-samples",Path.GetFileName(sample.AudioPath)));
            }
            File.WriteAllText(Path.Combine(stage,"backup-manifest.json"),JsonSerializer.Serialize(new { FormatVersion=1,CreatedAt=DateTimeOffset.UtcNow,ContainsVoiceAudio=true,SampleCount=samples.Count,Model=ModelManifest.Version,ModelSha256=ModelManifest.Sha256 }));
            ZipFile.CreateFromDirectory(stage,temporary,CompressionLevel.Optimal,false); ct.ThrowIfCancellationRequested(); File.Move(temporary,full);
        }
        finally { if(File.Exists(temporary)) File.Delete(temporary); Directory.Delete(stage,true); }
    },ct);

    private string PreprocessingVersion => settings.PreprocessingVersion+"/"+VoiceQuality.Version;
    // Every inference and the startup health check pass through Status under the same gate.
    // Reading a roster must not keep the native voice model resident for the rest of the day.
    private void MarkModelUsed()
    {
        lastUse = System.Diagnostics.Stopwatch.GetTimestamp();
        idleRelease ??= ReleaseIdleModelAsync(shutdown.Token);
    }

    private async Task ReleaseIdleModelAsync(CancellationToken cancellation)
    {
        var remaining = modelIdleTime;
        try
        {
            while (true)
            {
                await Task.Delay(remaining, cancellation).ConfigureAwait(false);
                await gate.WaitAsync(cancellation).ConfigureAwait(false);
                try
                {
                    if (disposed) return;
                    remaining = modelIdleTime - System.Diagnostics.Stopwatch.GetElapsedTime(lastUse);
                    if (remaining > TimeSpan.Zero) continue;
                    var model = extractor;
                    extractor = null;
                    loadedModelPath = null;
                    idleRelease = null;
                    model?.Dispose();
                    return;
                }
                finally { gate.Release(); }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private VoiceStatus Status(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var modelPath = ModelManifest.ResolvePath(settings.VoiceModelPath);
            if (extractor is not null && string.Equals(loadedModelPath,modelPath,StringComparison.OrdinalIgnoreCase))
            {
                MarkModelUsed();
                return new(true,"本地人物模型已就绪（CPU）。",ModelManifest.Version);
            }
            extractor?.Dispose(); extractor=null; loadedModelPath=null;
            if (!File.Exists(modelPath)) return new(false,"本地人物模型未安装；转写仍可使用。",null);
            if (!ModelManifest.Verify(modelPath)) return new(false,"本地人物模型SHA-256校验失败，请导入配套模型；转写仍可使用。",null);
            ct.ThrowIfCancellationRequested(); extractor = new CampPlusExtractor(modelPath); loadedModelPath=modelPath;
            MarkModelUsed();
            return new(true,"本地人物模型已就绪（CPU）。",ModelManifest.Version);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            extractor?.Dispose(); extractor=null; loadedModelPath=null;
            return new(false,"本地人物模型无法加载（模型或本机组件不可用）："+ex.GetBaseException().Message+"；转写仍可使用。",null);
        }
    }
    private async Task<T> Run<T>(Func<T> action,CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { ObjectDisposedException.ThrowIf(disposed,this); return await Task.Run(action,ct).ConfigureAwait(false); }
        finally { gate.Release(); }
    }
    private Task Run(Action action,CancellationToken ct) => Run(() => { action(); return true; },ct);
    public void Dispose()
    {
        if (disposed) return;
        // Refuse new work first so shutdown only waits for the operation already running.
        disposed=true;
        shutdown.Cancel();
        if (!gate.Wait(TimeSpan.FromSeconds(5)))
        {
            System.Diagnostics.Trace.TraceWarning("LocalVoiceService: native model still busy at shutdown; skipping disposal.");
            return;
        }
        try { extractor?.Dispose(); extractor = null; repository.Dispose(); shutdown.Dispose(); }
        finally { gate.Release(); }
    }
}
