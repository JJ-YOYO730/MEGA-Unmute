using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.RealApiRunner;

internal static class SafeText
{
    private static readonly HashSet<string> Secrets = new(StringComparer.Ordinal);
    public static void Register(string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        Secrets.Add(value);
        Secrets.Add(Uri.EscapeDataString(value));
        Secrets.Add(Convert.ToBase64String(Encoding.UTF8.GetBytes(value)));
        var quoted = JsonSerializer.Serialize(value);
        if (quoted.Length > 2) Secrets.Add(quoted[1..^1]);
    }
    public static string? Error(string? value)
    {
        if (value is null) return null;
        foreach (var secret in Secrets.OrderByDescending(s => s.Length)) value = value.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        var safe = Regex.Replace(value, @"(?i)(Bearer\s+)[^\s\""']+", "$1[REDACTED]");
        safe = Regex.Replace(safe, @"(?i)\bsk-[a-z0-9_-]{8,}", "[REDACTED]");
        safe = Regex.Replace(safe, @"data:audio/[^\s]+", "[REDACTED_AUDIO]", RegexOptions.IgnoreCase);
        return safe.Length > 600 ? safe[..600] + "…" : safe;
    }
    public static string? Identifier(string? value)
    {
        var clean = Error(value);
        return clean is not null && clean.Length <= 160 && Regex.IsMatch(clean, @"^[a-zA-Z0-9_.:/-]+$") ? clean : null;
    }
}

internal sealed class AuditLog(string path)
{
    private readonly object gate = new();
    public void Write(string kind, object data)
    {
        var json = JsonSerializer.Serialize(new { atUtc = DateTimeOffset.UtcNow, kind, data });
        lock (gate) File.AppendAllText(path, json + Environment.NewLine, new UTF8Encoding(false));
    }
}

internal sealed class NetworkFence(AuditLog audit) : IDisposable
{
    private readonly TaskCompletionSource armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource textStop = new();
    private int stopped;
    public bool Stopped => Volatile.Read(ref stopped) != 0;
    public Action? OnStop { get; set; }
    public CancellationToken TextToken => textStop.Token;
    public AsyncLocal<string?> Stage { get; } = new();
    public AsyncLocal<AsrChunkContext?> AsrContext { get; } = new();
    public Func<string, string?, bool>? RequestPermission { get; set; }
    public void Arm() => armed.TrySetResult();
    public async Task AllowAsync(string transport, CancellationToken ct)
    {
        await armed.Task.WaitAsync(ct);
        if (Stopped) throw new HttpRequestException("Execution stopped after a previous failure; explicit operator action is required.");
        if (RequestPermission is { } permission && !permission(transport, Stage.Value))
        {
            Stop("Request scope or submission budget does not allow this request.");
            throw new GenerationFailureException("This mode permits only its explicitly authorized day request, once; further submissions were blocked before HTTP.");
        }
        if (transport == "text") textStop.Token.ThrowIfCancellationRequested();
    }
    public void Stop(string reason, bool cancelText = true)
    {
        if (Interlocked.Exchange(ref stopped, 1) == 0)
        {
            audit.Write("network-stopped", new { reason = SafeText.Error(reason) });
            OnStop?.Invoke();
        }
        if (cancelText) textStop.Cancel();
        armed.TrySetResult();
    }
    public void Dispose() { textStop.Cancel(); textStop.Dispose(); }
}

/// <summary>Observes only whitelisted response metadata; request headers and bodies are never logged.</summary>
internal sealed class MetadataHandler(string transport, string configuredModel, AuditLog audit, NetworkFence fence,
    PrivateApiResponseCheckpoint? privateCheckpoint = null) : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        await fence.AllowAsync(transport, ct);
        using var linked = transport == "text" ? CancellationTokenSource.CreateLinkedTokenSource(ct, fence.TextToken) : null;
        var token = linked?.Token ?? ct;
        var watch = Stopwatch.StartNew(); var call = Guid.NewGuid();
        var endpoint = request.RequestUri?.GetLeftPart(UriPartial.Path);
        var inputBytes = request.Content?.Headers.ContentLength;
        var textParameters = transport == "text" ? await DescribeTextParameters(request, token) : null;
        audit.Write("request-start", new { call, transport, endpoint, configuredModel = SafeText.Identifier(configuredModel), stage = fence.Stage.Value, inputBytes, textParameters });
        try
        {
            var response = await base.SendAsync(request, token);
            // Preserve the production text client's 4 MiB bound while observing metadata.
            byte[] bytes;
            try
            {
                const int limit = 4 * 1024 * 1024;
                if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Response exceeds the acceptance runner byte limit.");
                using var memory = new MemoryStream();
                await using var stream = await response.Content.ReadAsStreamAsync(token);
                var buffer = new byte[16384]; int read;
                while ((read = await stream.ReadAsync(buffer, token)) > 0)
                {
                    if (memory.Length + read > limit) throw new InvalidDataException("Response exceeds the acceptance runner byte limit.");
                    await memory.WriteAsync(buffer.AsMemory(0, read), token);
                }
                bytes = memory.ToArray();
                var previousContent = response.Content;
                var replacement = new ByteArrayContent(bytes);
                foreach (var header in previousContent.Headers) replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
                response.Content = replacement; previousContent.Dispose();
            }
            catch { response.Dispose(); throw; }
            string? requestId = null; string? model = null; string? finish = null;
            var usage = new Dictionary<string, long>();
            try
            {
                using var doc = JsonDocument.Parse(bytes); var root = doc.RootElement;
                if (root.TryGetProperty("request_id", out var id) || root.TryGetProperty("id", out id)) requestId = SafeText.Identifier(id.GetString());
                if (root.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String) model = SafeText.Identifier(m.GetString());
                if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0
                    && choices[0].TryGetProperty("finish_reason", out var f) && f.ValueKind == JsonValueKind.String) finish = SafeText.Identifier(f.GetString());
                if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                    CollectNumbers(u, "", usage);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
            foreach (var header in new[] { "x-request-id", "x-dashscope-request-id", "x-tt-logid" })
                if (requestId is null && response.Headers.TryGetValues(header, out var ids)) requestId = SafeText.Identifier(ids.FirstOrDefault());
            if (privateCheckpoint is not null)
            {
                (string FileName, int ProtectedBytes) saved;
                try
                {
                    saved = privateCheckpoint.Save(call, transport, request.RequestUri?.AbsoluteUri,
                        textParameters?.model ?? configuredModel, textParameters?.reasoningEffort,
                        fence.Stage.Value, fence.AsrContext.Value, (int)response.StatusCode, requestId, bytes);
                }
                catch { response.Dispose(); throw; }
                audit.Write(transport == "asr" ? "private-asr-response-checkpoint" : "private-text-response-checkpoint", new
                { call, transport, saved.FileName, saved.ProtectedBytes, stage = fence.Stage.Value,
                    chunkId = fence.AsrContext.Value?.ChunkId, httpStatus = (int)response.StatusCode, requestId,
                    responseBytes = bytes.LongLength });
            }
            audit.Write("request-response", new { call, transport, endpoint, stage = fence.Stage.Value,
                httpStatus = (int)response.StatusCode, requestId, model, usage, finishReason = finish,
                durationMs = watch.ElapsedMilliseconds, inputBytes, responseBytes = bytes.LongLength });
            if (!response.IsSuccessStatusCode) fence.Stop("HTTP " + (int)response.StatusCode + " from " + transport, cancelText: transport != "text");
            return response;
        }
        catch (Exception ex)
        {
            audit.Write("request-exception", new { call, transport, endpoint, stage = fence.Stage.Value,
                exceptionType = ex.GetType().Name, durationMs = watch.ElapsedMilliseconds, inputBytes });
            fence.Stop("Transport failed or became uncertain: " + transport, cancelText: transport != "text"); throw;
        }
    }
    private sealed record TextRequestParameters(string? model, string? reasoningEffort, long? maxTokens, long? maxCompletionTokens);
    private static async Task<TextRequestParameters?> DescribeTextParameters(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Content is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)); var root = doc.RootElement;
            string? Text(string name) => root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? SafeText.Identifier(field.GetString()) : null;
            long? Number(string name) => root.TryGetProperty(name, out var field) && field.TryGetInt64(out var number) ? number : null;
            return new(Text("model"), Text("reasoning_effort"), Number("max_tokens"), Number("max_completion_tokens"));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }
    private static void CollectNumbers(JsonElement source, string prefix, Dictionary<string, long> target)
    {
        foreach (var property in source.EnumerateObject())
        {
            if (!Regex.IsMatch(property.Name, @"^[a-z_]{1,60}$")) continue;
            var name = prefix + property.Name;
            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt64(out var n)) target[name] = n;
            else if (property.Value.ValueKind == JsonValueKind.Object && prefix.Length < 80) CollectNumbers(property.Value, name + ".", target);
        }
    }
}

internal sealed class ObservedAsrClient(IAsrClient inner, AuditLog audit, NetworkFence fence) : IAsrClient
{
    public async Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default)
    {
        var old = fence.Stage.Value;
        var oldContext = fence.AsrContext.Value;
        fence.Stage.Value = $"asr:{request.Chunk.RecordingId:N}/chunk:{request.Chunk.Index + 1}";
        fence.AsrContext.Value = new(request.Chunk.RecordingId, request.Chunk.Id, request.Chunk.Index,
            request.Chunk.Sha256, request.Chunk.ConfigVersion, request.Chunk.StartSample,
            request.Chunk.SampleCount, request.Chunk.SampleRate);
        audit.Write("asr-chunk", new { request.Chunk.RecordingId, chunkId = request.Chunk.Id, request.Chunk.Index,
            request.Chunk.StartMs, request.Chunk.DurationMs, request.Chunk.SampleCount, request.Chunk.SampleRate });
        try { return await inner.TranscribeAsync(request, ct); }
        catch { fence.Stop("ASR request failed or became uncertain."); throw; }
        finally { fence.Stage.Value = old; fence.AsrContext.Value = oldContext; }
    }
}

internal sealed class ObservedGenerator(IMinutesGenerator inner, NetworkFence fence) : IMinutesGenerator
{
    public string TemplateVersion => inner.TemplateVersion;
    public Task<MinutesArtifact> GenerateAsync(MeetingTranscript source, TextApiConfiguration configuration,
        IGenerationCheckpoint checkpoint, IProgress<string>? progress = null, CancellationToken ct = default)
        => Run("meeting:" + source.MeetingId, () => inner.GenerateAsync(source, configuration, new ObservedCheckpoint(checkpoint, fence), progress, ct));
    public Task<DayDigest> GenerateDayAsync(DateOnly day, string timeZoneId, IReadOnlyList<DayMeetingInput> meetings,
        TextApiConfiguration configuration, IGenerationCheckpoint checkpoint, IProgress<string>? progress = null, CancellationToken ct = default)
        => Run("day:" + day.ToString("yyyy-MM-dd"), () => inner.GenerateDayAsync(day, timeZoneId, meetings, configuration,
            new ObservedCheckpoint(checkpoint, fence), progress, ct));
    private async Task<T> Run<T>(string stage, Func<Task<T>> action)
    {
        fence.Stage.Value = stage;
        try { return await action(); }
        catch { fence.Stop("Generation failed; completed durable steps were retained."); throw; }
        finally { fence.Stage.Value = null; }
    }
    private sealed class ObservedCheckpoint(IGenerationCheckpoint innerCheckpoint, NetworkFence network) : IGenerationCheckpoint
    {
        public Task InvalidateAsync(string stepKey, CancellationToken ct = default) => innerCheckpoint.InvalidateAsync(stepKey, ct);
        public async Task<string> GetOrRequestAsync(string stepKey, string requestFingerprint, Func<CancellationToken, Task<string>> request, CancellationToken ct = default)
        {
            var old = network.Stage.Value; network.Stage.Value = old + "/" + stepKey;
            try { return await innerCheckpoint.GetOrRequestAsync(stepKey, requestFingerprint, request, ct); }
            finally { network.Stage.Value = old; }
        }
    }
}
