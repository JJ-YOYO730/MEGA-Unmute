using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    private sealed class ChunkWork
    {
        public Task Task { get; set; } = Task.CompletedTask;
        public volatile bool AwaitingResponse = true;
    }

    private readonly Dictionary<Guid, ChunkWork> active = [];
    private readonly Dictionary<Guid, long> lastScheduled = [];
    private long sequence;
    private int networkFailures;
    private long networkRetryTicks;

    private Task? preparation;
    private volatile bool asrInFlight;
    private bool recoveringSavedResponses;
    private readonly SemaphoreSlim pumpWake = new(0, 1);
    private static readonly TimeSpan AsrIdleWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MinInFlightWait = TimeSpan.FromMilliseconds(100);
    private void WakePump() { try { if (pumpWake.CurrentCount == 0) pumpWake.Release(); } catch (SemaphoreFullException) { } }

    private async Task RunAsync()
    {
        while (!lifetime.IsCancellationRequested)
        {
            try
            {
                foreach (var finished in active.Where(entry => entry.Value.Task.IsCompleted).ToArray())
                {
                    active.Remove(finished.Key);
                    await finished.Value.Task.ConfigureAwait(false);
                }
                if (preparation is { IsCompleted: true } prepared)
                {
                    preparation = null;
                    await prepared.ConfigureAwait(false);
                }

                var wait = AsrIdleWait;
                if (!paused)
                {
                    var recordings = store.GetAsrWorkRecordings();
                    if (preparation is null && recordings.FirstOrDefault(recording => recording.State == RecordingState.Queued) is { } next
                        && store.FindRecording(next.Id) is { State: RecordingState.Queued, CombinedRecordingId: null } queued
                        && store.GetRecordingExclusion(next.Id) is null)
                        preparation = Task.Run(() => PrepareRecordingAsync(queued));
                    wait = StageReadyRequests(recordings);
                    // Enqueue, unpause and state changes wake the pump. Retain a low-frequency
                    // fallback for out-of-process writers without delaying scheduled retries.
                    if (recordings.Count == 0 && active.Count == 0 && preparation is null)
                        wait = TimeSpan.FromSeconds(10);
                }
                asrInFlight = active.Count != 0 || preparation is not null;
                // Uncertain results and delayed retries do not require in-flight polling.
                if (!paused && asrInFlight) await WaitForInFlightProgressAsync(wait).ConfigureAwait(false);
                else await pumpWake.WaitAsync(wait, lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                Pause();
                Changed(message: "队列后台错误：" + ex.Message);
                try { await Task.Delay(500, lifetime.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private static bool CanProcess(Recording recording) => !recording.CombinedRecordingId.HasValue
        && recording.State is RecordingState.Transcribing or RecordingState.Matching or RecordingState.Uncertain;

    private static bool CanSend(Recording recording, Chunk chunk) => CanProcess(recording)
        && (recording.State != RecordingState.Uncertain || chunk.ManualRetryRequested);

    internal static TimeSpan? GetAsrRequestDelay(Recording recording, Chunk chunk, DateTimeOffset now) =>
        CanProcess(recording) ? GetAsrRequestDelay(recording.State, chunk, now) : null;

    private static TimeSpan? GetAsrRequestDelay(RecordingState state, Chunk chunk, DateTimeOffset now)
    {
        if (chunk.State != ChunkState.Pending || state == RecordingState.Uncertain && !chunk.ManualRetryRequested) return null;
        return chunk.NextAttemptAtUtc is { } due && due > now ? due - now : TimeSpan.Zero;
    }

    /// <summary>Waits until an in-flight request or preparation finishes, the pump is woken, or the
    /// next pacing deadline passes. Capacity only grows when work finishes or a response arrives (which
    /// wakes the pump), so this replaces re-reading the library every 100 ms during transcription.</summary>
    private async Task WaitForInFlightProgressAsync(TimeSpan wait)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var signals = active.Values.Select(work => work.Task).Append(preparation).OfType<Task>()
            .Append(pumpWake.WaitAsync(wait < MinInFlightWait ? MinInFlightWait : wait, stop.Token)).ToArray();
        try { await Task.WhenAny(signals).ConfigureAwait(false); }
        finally { stop.Cancel(); }
        lifetime.Token.ThrowIfCancellationRequested();
    }

    private TimeSpan StageReadyRequests(IReadOnlyList<SqliteRepository.AsrWorkItem> recordings)
    {
        var now = DateTimeOffset.UtcNow;
        var networkDelay = Interlocked.Read(ref networkRetryTicks) - now.UtcTicks;
        if (networkDelay > 0) return TimeSpan.FromTicks(Math.Min(networkDelay, AsrIdleWait.Ticks));
        // After repeated connection failures allow only one probe request at a time.
        if (Volatile.Read(ref networkFailures) >= 3 && active.Count != 0) return AsrIdleWait;
        // Bound prepared HTTP bodies and concurrent local work independently of the network cap.
        var capacity = Math.Min(asrPacer.PreparationWindow - active.Values.Count(work => work.AwaitingResponse),
            2 * AppSettings.AsrDefaultInFlightLimit - active.Count);
        if (Volatile.Read(ref networkFailures) >= 3) capacity = Math.Min(capacity, 1);
        if (capacity <= 0) return AsrIdleWait;
        var eligible = recordings.Where(item => item.State != RecordingState.Queued).ToDictionary(item => item.Id, item => item.State);
        foreach (var id in lastScheduled.Keys.Where(id => !eligible.ContainsKey(id)).ToArray()) lastScheduled.Remove(id);
        if (eligible.Count == 0) return AsrIdleWait;

        var wait = AsrIdleWait;
        var ready = new List<Chunk>();
        foreach (var chunk in store.GetPendingAsrChunks())
        {
            if (active.ContainsKey(chunk.Id) || !eligible.TryGetValue(chunk.RecordingId, out var state)
                || GetAsrRequestDelay(state, chunk, now) is not { } delay) continue;
            if (delay == TimeSpan.Zero) ready.Add(chunk);
            else if (delay < wait) wait = delay;
        }
        var rounds = new Queue<Queue<Chunk>>(ready
            .GroupBy(chunk => chunk.RecordingId)
            .OrderBy(group => lastScheduled.GetValueOrDefault(group.Key))
            .Select(group => new Queue<Chunk>(group)));
        // One chunk per recording on each pass. Backoff entries remain in the durable queue
        // until due, releasing their worker and leaving room for other recordings.
        while (capacity-- > 0 && !paused && !lifetime.IsCancellationRequested && rounds.TryDequeue(out var group))
        {
            var chunk = group.Dequeue();
            if (group.Count > 0) rounds.Enqueue(group);
            lastScheduled[chunk.RecordingId] = ++sequence;
            var work = new ChunkWork();
            active.Add(chunk.Id, work);
            work.Task = Task.Run(() => ProcessChunkAsync(chunk, work));
        }
        return wait;
    }

    private async Task PrepareRecordingAsync(Recording recording)
    {
        try
        {
            if (paused || lifetime.IsCancellationRequested) return;
            if (!recording.RecordingFilterChecked)
            {
                if (!await ScreenLegacyAsrJobAsync(recording.Id).ConfigureAwait(false)) return;
                recording = store.GetRecording(recording.Id);
            }
            recording = recording with { State = RecordingState.Preprocessing, PreparationStartedAtUtc = DateTimeOffset.UtcNow };
            store.SaveRecording(recording);
            Changed(recording.Id);
            var chunks = store.GetChunks(recording.Id);
            if (chunks.Count == 0)
            {
                recording = await ConfigureSpeechPreparationAsync(recording, lifetime.Token).ConfigureAwait(false);
                chunks = await audio.PrepareAsync(recording, lifetime.Token).ConfigureAwait(false);
                if (chunks.Count == 0) throw new InvalidDataException("音频无有效样本");
                if (recording.MicrophoneSelfPersonId.HasValue && chunks.All(chunk => chunk.Channel == AudioChannel.Mixed))
                    recording = UseMixedTranscript(recording, "音频未提供可分离的双声道");
                store.SavePreparedChunks(recording, chunks);
                if (chunks.All(chunk => chunk.State == ChunkState.Completed))
                    await WriteAutomaticExportsAsync(recording.Id, lifetime.Token).ConfigureAwait(false);
            }
            else store.SaveRecording(recording with { State = RecordingState.Transcribing,
                DurationMs = chunks.Max(chunk => chunk.StartMs + chunk.DurationMs), Error = null });
            Changed(recording.Id);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            store.SaveRecording(recording with { State = RecordingState.Failed, Error = ex.Message });
            Changed(recording.Id);
        }
    }

    private async Task ProcessChunkAsync(Chunk chunk, ChunkWork work)
    {
        Attempt? attempt = null;
        try
        {
            if (paused || lifetime.IsCancellationRequested) return;
            var recording = store.GetRecording(chunk.RecordingId);
            if (!recording.RecordingFilterChecked && !await ScreenLegacyAsrJobAsync(recording.Id).ConfigureAwait(false)) return;
            var config = recording.ProcessingConfigJson is { } json ? JsonSerializer.Deserialize<ProcessingConfig>(json) : null;
            var request = new AsrRequest(chunk, config);
            void BeginAttempt()
            {
                var checkpoint = new Attempt(Guid.NewGuid(), chunk.Id, store.GetAttempts(chunk.Id).Count + 1,
                    AttemptState.InFlight, DateTimeOffset.UtcNow,
                    RawResponsePath: Path.Combine(paths.ResponsesDirectory, Guid.NewGuid().ToString("N") + ".json"));
                // Commit before the first byte may reach the remote service. Waiting work has no attempt row.
                store.SaveAsrCheckpoint(chunk with { State = ChunkState.Requesting, Error = null, NextAttemptAtUtc = null }, checkpoint);
                attempt = checkpoint;
            }

            Task<AsrResponse?> Submit(Func<Task<AsrResponse>> send) => asrPacer.SendAsync(() =>
            {
                if (paused || lifetime.IsCancellationRequested || DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref networkRetryTicks)) return null;
                chunk = store.GetChunk(chunk.Id);
                if (chunk.State != ChunkState.Pending || store.GetRecordingExclusion(recording.Id) is not null
                    || !CanSend(store.GetRecording(recording.Id), chunk)) return null;
                if (!HasVerifiedAsrAudio(recording, chunk))
                {
                    foreach (var pending in store.GetChunks(recording.Id).Where(item => item.State == ChunkState.Pending))
                        store.SaveChunk(pending with { State = ChunkState.SourceChanged, Error = "源文件版本已变更；已有请求及结果保留", NextAttemptAtUtc = null, ManualRetryRequested = false });
                    RefreshRecording(recording.Id);
                    return null;
                }
                if (paused || lifetime.IsCancellationRequested || DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref networkRetryTicks)) return null;

                if (asr is not DashScopeClient) BeginAttempt();
                var response = send();
                Changed(recording.Id);
                return response;
            }, lifetime.Token);

            var response = asr is DashScopeClient dashScope
                ? await dashScope.TranscribeScheduledAsync(request, Submit, lifetime.Token, BeginAttempt).ConfigureAwait(false)
                : await Submit(() => asr.TranscribeAsync(request, lifetime.Token)).ConfigureAwait(false);
            work.AwaitingResponse = false;
            WakePump(); // frees a preparation slot before this work finishes
            if (response is null || attempt is null) return;

            Interlocked.Exchange(ref networkFailures, 0);
            Interlocked.Exchange(ref networkRetryTicks, 0);
            // The raw body is the final atomic file commit marker. Sidecar metadata is written first.
            if (response.WasRedacted) Changed(recording.Id, "服务端响应含凭据或音频回显，已在保存前脱敏");
            AtomicFile.WriteAllText(attempt.RawResponsePath! + ".meta.json", JsonSerializer.Serialize(response));
            AtomicFile.WriteAllText(attempt.RawResponsePath!, response.RawJson);
            var saved = WithReceivedResponse(attempt, response);
            store.SaveAsrCheckpoint(chunk with { State = ChunkState.ResponseSaved, Error = null, NextAttemptAtUtc = null }, saved);
            attempt = saved;
            if (response.StatusCode is >= 200 and < 300) Changed(recording.Id);
            await AcceptResponseAsync(chunk, saved, response, CancellationToken.None).ConfigureAwait(false);
        }
        catch (AsrConfigurationException ex)
        {
            var current = store.GetChunk(chunk.Id);
            if (attempt is null && current.State != ChunkState.Pending) return;
            var failed = current with { State = ChunkState.ConfigurationError, Error = ex.Message, NextAttemptAtUtc = null, ManualRetryRequested = false };
            if (attempt is null) store.SaveChunk(failed);
            else store.SaveAsrCheckpoint(failed, attempt with { State = AttemptState.Failed, EndedAt = DateTimeOffset.UtcNow, Error = ex.Message });
            // Invalid job-specific snapshots must not stop other recordings. HTTP 401/403 still pause the queue.
            RefreshRecording(chunk.RecordingId);
        }
        catch (OperationCanceledException) when (attempt is null && lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            var latest = store.GetChunk(chunk.Id);
            if (attempt is { State: AttemptState.InFlight } && IsConnectionFailure(ex))
            {
                var failures = Interlocked.Increment(ref networkFailures);
                var retryAt = DateTimeOffset.UtcNow + RetryDelay(new AsrResponse(503, ""), Math.Min(failures - 1, 8));
                store.SaveAsrCheckpoint(latest with { State = ChunkState.Pending, Error = "网络不可用，等待重试",
                    NextAttemptAtUtc = retryAt },
                    attempt with { State = AttemptState.Failed, EndedAt = DateTimeOffset.UtcNow, Error = ex.Message });
                if (failures >= 3) Interlocked.Exchange(ref networkRetryTicks, retryAt.UtcTicks);
                Changed(chunk.RecordingId, "网络不可用，等待自动恢复");
            }
            else if (attempt is not null && TryReadResponse(attempt, out _))
            {
                // Leave the durable attempt recoverable if the database checkpoint failed.
                Changed(chunk.RecordingId, "完整响应已保存，重启后恢复处理：" + ex.Message);
            }
            else if (attempt is { State: AttemptState.InFlight })
            {
                store.SaveAsrCheckpoint(latest with { State = ChunkState.Uncertain, ManualRetryRequested = false,
                    Error = "响应未完整保存，结果不确定；可能已产生费用" },
                    attempt with { State = AttemptState.Uncertain, EndedAt = DateTimeOffset.UtcNow, Error = "未取得已保存响应：" + ex.Message });
            }
            else if (latest.State is ChunkState.Pending or ChunkState.ResponseSaved)
                store.SaveChunk(latest with { State = ChunkState.Failed, Error = ex.Message, NextAttemptAtUtc = null, ManualRetryRequested = false });
            RefreshRecording(chunk.RecordingId);
        }
        finally { work.AwaitingResponse = false; }
    }

    internal static bool IsConnectionFailure(Exception error) => error switch
    {
        System.Net.Sockets.SocketException socket => socket.SocketErrorCode is
            System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.TryAgain or
            System.Net.Sockets.SocketError.NetworkUnreachable or System.Net.Sockets.SocketError.HostUnreachable or
            System.Net.Sockets.SocketError.ConnectionRefused or System.Net.Sockets.SocketError.NetworkDown,
        HttpRequestException http => http.HttpRequestError == HttpRequestError.NameResolutionError
            || http.HttpRequestError == HttpRequestError.ConnectionError && http.InnerException is not null && IsConnectionFailure(http.InnerException),
        _ => false
    };

    private async Task RecoverAsrRequestsAsync(CancellationToken ct)
    {
        var completedBadRequests = new HashSet<Guid>();
        foreach (var (chunk, attempt) in store.GetRecoveryAttempts(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (chunk.State == ChunkState.Completed)
            {
                if (attempt is { State: AttemptState.Completed, HttpStatus: 400 })
                    completedBadRequests.Add(chunk.RecordingId);
                continue;
            }
            if (chunk.State is ChunkState.ConfigurationError or ChunkState.Failed && attempt.HttpStatus == 400)
            {
                if (ReadSavedBadRequest(attempt) is { } saved)
                    await TryCompleteNoWordsAsync(chunk, attempt, saved, ct).ConfigureAwait(false);
                continue;
            }
            if (attempt.State == AttemptState.Uncertain && !TryReadResponse(attempt, out _)) continue;
            // Also recover an older separate-write checkpoint left in Requesting/ResponseSaved.
            if (attempt.State is not (AttemptState.InFlight or AttemptState.ResponseSaved or AttemptState.Completed or AttemptState.Uncertain)
                && chunk.State is not (ChunkState.Requesting or ChunkState.ResponseSaved)) continue;
            if (TryReadResponse(attempt, out var response))
                await AcceptResponseAsync(chunk, WithReceivedResponse(attempt, response!), response!, ct).ConfigureAwait(false);
            else
            {
                store.SaveAsrCheckpoint(chunk with { State = ChunkState.Uncertain, Error = "结果不确定：可能已产生费用", NextAttemptAtUtc = null, ManualRetryRequested = false },
                    attempt with { State = AttemptState.Uncertain, Error = "重启时无完整响应；可能已产生费用，需人工决定是否重发" });
                RefreshRecording(chunk.RecordingId);
            }
        }
        // The response checkpoint and its chunk state are atomic. A process may exit
        // before the subsequent meeting status refresh, even after the final chunk.
        foreach (var recording in store.GetRecoveryRecordings(RecordingState.Transcribing, RecordingState.Matching,
                     RecordingState.Uncertain, RecordingState.Partial, RecordingState.Failed))
        {
            ct.ThrowIfCancellationRequested();
            var finishBadRequest = completedBadRequests.Contains(recording.Id) &&
                recording.State is RecordingState.Transcribing or RecordingState.Matching or RecordingState.Uncertain or RecordingState.Partial or RecordingState.Failed;
            if (!finishBadRequest && !CanProcess(recording)) continue;
            if (RefreshRecording(recording.Id) == RecordingState.Completed && finishBadRequest)
                await WriteAutomaticExportsAsync(recording.Id, ct).ConfigureAwait(false);
        }
    }

    private AsrResponse? ReadSavedBadRequest(Attempt attempt)
    {
        if (attempt.RawResponsePath is not { } path || !Path.IsPathFullyQualified(path)) return null;
        try
        {
            if (!string.Equals(Path.GetDirectoryName(path), Path.GetFullPath(paths.ResponsesDirectory), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(path, PathPolicy.Normalize(path), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase)
                || !File.Exists(path)) return null;
            var raw = File.ReadAllText(path);
            if (attempt.RawResponseHash is { } hash && !string.Equals(hash,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))), StringComparison.OrdinalIgnoreCase)) return null;
            return new(400, raw, attempt.RequestId, attempt.UsageJson, WasRedacted: attempt.ResponseRedacted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
    }

    private static Attempt WithReceivedResponse(Attempt attempt, AsrResponse response) => attempt with
    {
        State = AttemptState.ResponseSaved,
        ResponseRedacted = response.WasRedacted,
        EndedAt = attempt.EndedAt ?? DateTimeOffset.UtcNow,
        HttpStatus = response.StatusCode,
        RequestId = response.RequestId,
        UsageJson = response.UsageJson,
        RawResponseHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(response.RawJson)))
    };

    private static bool TryReadResponse(Attempt attempt, out AsrResponse? response)
    {
        response = null;
        if (attempt.RawResponsePath is not { } path || !File.Exists(path) || !File.Exists(path + ".meta.json")) return false;
        try
        {
            var raw = File.ReadAllText(path);
            var metadata = JsonSerializer.Deserialize<AsrResponse>(File.ReadAllText(path + ".meta.json"));
            if (metadata is null || metadata.RawJson != raw) return false;
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
            if (attempt.RawResponseHash is { } expected && hash != expected) return false;
            response = metadata with { RawJson = raw };
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException) { return false; }
    }

    private async Task AcceptResponseAsync(Chunk chunk, Attempt attempt, AsrResponse response, CancellationToken ct)
    {
        if (await TryCompleteNoWordsAsync(chunk, attempt, response, ct).ConfigureAwait(false)) return;
        if (response.StatusCode is >= 200 and < 300)
        {
            try
            {
                var parsed = AsrResponseParser.Parse(response.RawJson, chunk);
                var lines = store.GetUtterances(chunk.RecordingId).Where(line => line.ChunkId == chunk.Id).ToArray();
                if (lines.Length == 0)
                {
                    lines = parsed.Utterances.ToArray();
                    store.SaveUtterances(lines);
                }
                if (voice is not IMeetingVoiceService) await MatchLegacyChunkAsync(chunk, ct).ConfigureAwait(false);
                else if (!recoveringSavedResponses)
                    await CacheChunkVoicesAsync(chunk, lines, store.GetSpeakerEmbeddings(chunk.RecordingId).Where(entry => entry.ChunkId == chunk.Id), ct)
                        .ConfigureAwait(false);
                await SaveCompletedAsrChunkAsync(chunk, attempt with { State = AttemptState.Completed, ParserVersion = AsrResponseParser.Version,
                    RequestId = parsed.RequestId ?? response.RequestId, UsageJson = parsed.UsageJson ?? response.UsageJson }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                store.SaveAsrCheckpoint(chunk with { State = ChunkState.Failed, Error = "解析失败，原始响应已保留：" + ex.Message, NextAttemptAtUtc = null, ManualRetryRequested = false },
                    attempt with { State = AttemptState.Failed, Error = ex.Message });
            }
        }
        else
        {
            var rejection = AsrRequestPacer.Classify(response);
            var maxRetries = settings.MaxRateLimitRetries;
            var status = response.StatusCode == 429 && rejection == AsrRejectionKind.None
                ? "语音服务额度已用尽（HTTP 429）" + Net.ServiceQuota.ResetHint(response.RawJson, null)
                    + "，待额度恢复后重试失败片段" : $"HTTP {response.StatusCode}";
            var detail = rejection switch
            {
                AsrRejectionKind.Concurrency => "服务并发限流",
                AsrRejectionKind.Rate => "服务频率限流",
                AsrRejectionKind.Unavailable => "服务暂不可用",
                _ => null
            };
            var configuration = detail is null && response.StatusCode is (400 or 401 or 403 or 404 or 422);
            var uncertain = rejection == AsrRejectionKind.Uncertain;
            var state = uncertain ? ChunkState.Uncertain : configuration ? ChunkState.ConfigurationError : ChunkState.Failed;
            var reason = uncertain ? $"{status}，结果不确定，需人工决定是否重发" : detail is null ? status : $"{detail}（{status}）";
            var result = chunk with { State = state, Error = $"{reason}；原始响应已保留", NextAttemptAtUtc = null, ManualRetryRequested = false };
            if (detail is not null && chunk.AutomaticRetryCount < maxRetries)
            {
                var delay = RetryDelay(response, chunk.AutomaticRetryCount);
                var nextRetry = chunk.AutomaticRetryCount + 1;
                result = result with { State = ChunkState.Pending, AutomaticRetryCount = nextRetry, ManualRetryRequested = chunk.ManualRetryRequested,
                    NextAttemptAtUtc = (attempt.EndedAt ?? DateTimeOffset.UtcNow) + delay,
                    Error = $"{detail}，等待第 {nextRetry}/{maxRetries} 次重试" };
            }
            store.SaveAsrCheckpoint(result, attempt with { State = uncertain ? AttemptState.Uncertain : AttemptState.Failed, Error = reason });
            if (configuration && response.StatusCode is (401 or 403)) Pause();
        }
        await PublishAsrResultAsync(chunk, ct).ConfigureAwait(false);
    }

    private async Task<bool> TryCompleteNoWordsAsync(Chunk chunk, Attempt attempt, AsrResponse response, CancellationToken ct)
    {
        if (!AsrResponseParser.TryReadNoWordsResponse(response, out var requestId, out var usage)) return false;

        await SaveCompletedAsrChunkAsync(chunk, attempt with
        {
            State = AttemptState.Completed, ParserVersion = AsrResponseParser.Version, Error = null,
            EndedAt = attempt.EndedAt ?? DateTimeOffset.UtcNow, RequestId = requestId, UsageJson = usage
        }, ct).ConfigureAwait(false);
        await PublishAsrResultAsync(chunk, ct).ConfigureAwait(false);
        return true;
    }

    private async Task PublishAsrResultAsync(Chunk chunk, CancellationToken ct)
    {
        var stateAfterResponse = RefreshRecording(chunk.RecordingId);
        if (stateAfterResponse == RecordingState.Completed)
            await TryEnrollMeetingPageVoicesAsync(chunk.RecordingId, ct).ConfigureAwait(false);
        if (chunk.Channel == AudioChannel.Mixed && stateAfterResponse == RecordingState.Transcribing)
            ScheduleTranscriptExport(chunk.RecordingId);
        else
            await WriteAutomaticExportsAsync(chunk.RecordingId, ct).ConfigureAwait(false);
    }

    private TimeSpan RetryDelay(AsrResponse response, int retryIndex)
    {
        var exponential = Math.Min(60, Math.Max(0.25, settings.RetryBaseSeconds) * Math.Pow(2, retryIndex));
        var minimum = Math.Max(exponential, response.RetryAfter.GetValueOrDefault().TotalSeconds);
        var jitter = Random.Shared.NextDouble() * Math.Min(minimum, 1);
        return TimeSpan.FromSeconds(Math.Clamp(minimum + jitter, 0, 300));
    }
}
