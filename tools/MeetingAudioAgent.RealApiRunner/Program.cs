using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.TextProcessing;
using MeetingAudioAgent.Voice;

namespace MeetingAudioAgent.RealApiRunner;

internal static class Program
{
    internal static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    public static async Task<int> Main(string[] args)
    {
        try
        {
            var options = Options.Parse(args);
            if (options.Help) { Console.WriteLine(Options.Usage); return 0; }
            var paths = AppPaths.CreateDefault(options.Required("profile-root"));
            var service = new SettingsService(paths);
            if (options.Mode is "status" or "export")
            {
                var state = State.Read(paths);
                Console.WriteLine(JsonSerializer.Serialize(state.Summary(), Json));
                if (options.Mode == "export") state.Export(options.Required("output-dir"), paths);
                return 0;
            }
            if (options.Mode == "confirm-meeting-times")
                return await ConfirmMeetingTimesMode.RunAsync(options, paths, service.Load(), service);
            var settings = Configure(options, service);
            if (options.Mode == "bootstrap")
            {
                // The one secret-bearing input is consumed only from redirected standard input.
                if (!Console.IsInputRedirected) throw new InvalidOperationException("Bootstrap requires redirected standard input; never put keys in command arguments.");
                var line = await Console.In.ReadLineAsync() ?? throw new InvalidOperationException("Missing bootstrap input.");
                using var input = JsonDocument.Parse(line);
                var asr = input.RootElement.GetProperty("asrKey").GetString();
                var text = input.RootElement.GetProperty("textKey").GetString();
                if (string.IsNullOrWhiteSpace(asr) || string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("Both bootstrap keys are required.");
                SafeText.Register(asr); SafeText.Register(text);
                // Validate endpoint before any write. No network, logs, or plaintext credential file.
                TextApiEndpoint.Resolve(settings.TextApiBaseUrl);
                service.SaveApiKey(asr); service.SaveTextApiKey(text, settings.TextApiBaseUrl); service.Save(settings);
                Console.WriteLine("{\"bootstrap\":\"protected-for-current-Windows-user\",\"networkRequests\":0}");
                return 0;
            }
            paths.EnsureDirectories();
            SafeText.Register(service.LoadApiKey()); SafeText.Register(service.LoadTextApiKey(settings.TextApiBaseUrl));
            var audit = new AuditLog(Path.Combine(paths.DataRoot, "real-api-audit.jsonl"));
            using var fence = new NetworkFence(audit);
            var privateResponses = new PrivateApiResponseCheckpoint(paths);
            using var asrHttp = new HttpClient(new MetadataHandler("asr", settings.Model, audit, fence, privateResponses)) { Timeout = Timeout.InfiniteTimeSpan };
            using var textHttp = new HttpClient(new MetadataHandler("text", settings.TextApiModel, audit, fence, privateResponses)) { Timeout = Timeout.InfiniteTimeSpan };
            using var textClient = new TextCompletionClient(settings, service, textHttp);
            if (options.Mode == "probe-text")
            {
                fence.Stage.Value = "text:connection-probe";
                fence.Arm();
                var result = await textClient.TestConnectionAsync(TextApiConfiguration.From(settings));
                var safe = new { result.Success, Message = SafeText.Error(result.Message), AtUtc = DateTimeOffset.UtcNow };
                audit.Write("text-probe", safe);
                File.WriteAllText(Path.Combine(paths.DataRoot, "text-probe-result.json"), JsonSerializer.Serialize(safe, Json));
                Console.WriteLine(JsonSerializer.Serialize(safe, Json)); return result.Success ? 0 : 2;
            }
            if (!service.HasApiKey || !service.HasTextApiKey) throw new InvalidOperationException("Bootstrap both DPAPI credentials before execution.");
            service.Save(settings);
            using var voice = new LocalVoiceService(paths, settings);
            using var asrClient = new DashScopeClient(settings, service, asrHttp);
            await using var engine = new AgentEngine(paths, settings, new SqliteRepository(paths), new AudioService(paths, settings), new ObservedAsrClient(asrClient, audit, fence), voice);
            engine.Pause();
            var generator = new ObservedGenerator(new MinutesGenerator(textClient), fence);
            await using var coordinator = new MeetingMinutesCoordinator(paths, settings, engine, service, generator);
            fence.OnStop = () => engine.Pause();
            // This order is deliberate: subscribe to completions before starting the ASR engine.
            await coordinator.InitializeAsync();
            Guid? retryTarget = options.Mode is "retry-minutes" or "queue-minutes" ? Guid.Parse(options.Required(options.Mode)) : null;
            if (options.Mode is "run" or "resolve-asr")
            {
                var inputFiles = ValidateInputs(options.Required("input-dir"), paths, settings);
                await engine.InitializeAsync();
                var scan = await engine.ScanAsync();
                if (scan.Errors.Count > 0) throw new InvalidOperationException("Input scan has errors; execution stopped before upload.");
                var found = await engine.GetRecordingsAsync();
                if (found.Count != 2 || !found.All(r => inputFiles.Contains(r.SourcePath!, StringComparer.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("The isolated profile must contain exactly the two selected recordings.");
                foreach (var recording in found.Where(r => r.State is RecordingState.Discovered or RecordingState.WaitingStable or RecordingState.WaitingConfirmation))
                    await engine.ConfirmCompletedAsync(recording.Id);
                found = await engine.GetRecordingsAsync();
                if (found.Count != 2 || !found.All(r => inputFiles.Contains(r.SourcePath!, StringComparer.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Input scope changed while confirming; execution stopped.");
                foreach (var pair in options.MeetingStarts)
                {
                    var recording = found.SingleOrDefault(r => r.Name.Equals(pair.Key, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException("Meeting-start filename does not match the selected files.");
                    await WaitForImport(coordinator, recording.Id);
                    await coordinator.SetMeetingMetadataAsync(recording.Id, Path.GetFileNameWithoutExtension(recording.Name), pair.Value, null);
                }
                if (options.Mode == "resolve-asr")
                {
                    var chunkId = Guid.Parse(options.Required("resolve-asr"));
                    var uncertain = State.Read(paths).Chunks.SingleOrDefault(c => c.Id == chunkId)
                        ?? throw new InvalidOperationException("The explicitly selected ASR chunk does not exist.");
                    if (uncertain.State != ChunkState.Uncertain || !found.Any(r => r.Id == uncertain.RecordingId))
                        throw new InvalidOperationException("Explicit resend is only allowed for an uncertain chunk within the two selected recordings.");
                    audit.Write("manual-asr-resend", new { chunkId, uncertain.RecordingId, uncertain.Index,
                        originalState = uncertain.State.ToString(), explicitResend = true,
                        reason = "Operator explicitly requested resend after inspecting a local response-saving failure.",
                        priorAttemptIds = State.Read(paths).Attempts.Where(a => a.ChunkId == chunkId).Select(a => a.Id).ToArray() });
                    await engine.ResolveUncertainAsync(chunkId, resend: true);
                    found = await engine.GetRecordingsAsync();
                }
                var before = State.Read(paths);
                if (before.HasFailure()) { PrintState(before); return 2; }
                await engine.EnqueueAsync(found.Where(r => r.State is RecordingState.Ready or RecordingState.Queued or RecordingState.Preprocessing or RecordingState.Transcribing or RecordingState.Matching).Select(r => r.Id));
            }
            else if (retryTarget is { } id)
            {
                if (options.Mode == "retry-minutes") await coordinator.RetryMeetingAsync(id);
                else await coordinator.QueueMeetingAsync(id);
            }
            else if (options.Mode == "queue-all-minutes")
            {
                // Deliberately do not initialize/scan/recover/resume the ASR engine.
                var recordings = await engine.GetRecordingsAsync();
                if (recordings.Count != 2 || recordings.Any(r => r.State != RecordingState.Completed))
                    throw new InvalidOperationException("Text-only batch recovery requires exactly two completed recordings.");
                foreach (var recording in recordings)
                {
                    var detail = await coordinator.GetMeetingAsync(recording.Id);
                    if (!detail.Source.IsComplete || detail.Source.Lines.Count == 0
                        || detail.Meeting.SourceState != RecordingState.Completed)
                        throw new InvalidOperationException("Text-only batch recovery requires complete, non-empty meeting transcripts.");
                }
                var configVersion = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(TextApiConfiguration.From(settings)))));
                audit.Write("manual-queue-all-minutes", new { meetingIds = recordings.Select(r => r.Id).ToArray(),
                    configurationVersion = configVersion, templateVersion = generator.TemplateVersion, textModel = settings.TextApiModel,
                    asrInitialized = false, asrResumed = false });
                foreach (var recording in recordings) await coordinator.QueueMeetingAsync(recording.Id);
                var queued = State.Read(paths);
                var latest = recordings.Select(r => queued.Jobs.LastOrDefault(j => j.Kind == 0 && j.Target == r.Id.ToString())).ToArray();
                if (latest.Any(j => j is null || j.ConfigurationVersion != configVersion || j.TemplateVersion != generator.TemplateVersion))
                    throw new InvalidOperationException("Both meeting jobs must be persisted with the current text configuration and template before enabling network.");
                if (queued.Jobs.Any(j => (j.ConfigurationVersion != configVersion || j.TemplateVersion != generator.TemplateVersion)
                    && j.State is MinutesJobState.Queued or MinutesJobState.Generating))
                    throw new InvalidOperationException("An older text configuration or template still has queued or in-flight work; operator inspection is required before enabling this batch.");
                audit.Write("all-minutes-queued-before-network", new { networkArmed = false,
                    jobs = latest.Select(j => new { j!.Id, j.Target, j.ConfigurationVersion, j.TemplateVersion, state = j.State.ToString() }).ToArray() });
            }
            else throw new InvalidOperationException("Unknown execution mode.");

            void ObserveFailure()
            {
                try
                {
                    if (State.Read(paths).HasFailure(retryTarget)) fence.Stop("Persisted failed or uncertain work requires an explicit operator decision.");
                }
                catch (Exception ex) { audit.Write("state-read-error", new { type = ex.GetType().Name }); }
            }
            engine.StateChanged += (_, e) =>
            {
                audit.Write("engine-change", new { e.RecordingId, Message = SafeText.Error(e.Message) }); ObserveFailure();
            };
            coordinator.Changed += (_, _) => ObserveFailure();
            ObserveFailure();
            if (!fence.Stopped) { fence.Arm(); if (options.Mode is "run" or "resolve-asr") engine.Resume(); }
            var finishBy = DateTimeOffset.UtcNow.AddMinutes(options.TimeoutMinutes);
            string? previous = null;
            var successfulSnapshots = 0;
            var outcome = "timeout";
            while (DateTimeOffset.UtcNow < finishBy)
            {
                var state = State.Read(paths);
                var compact = JsonSerializer.Serialize(state.Summary());
                if (compact != previous) { Console.WriteLine(compact); audit.Write("state", state.Summary()); previous = compact; }
                if (fence.Stopped || state.HasFailure(retryTarget)) { outcome = "stopped-after-failure"; fence.Stop(outcome); break; }
                var complete = retryTarget is { } target ? state.TargetComplete(target, settings, generator.TemplateVersion) : state.AllComplete(settings, generator.TemplateVersion);
                successfulSnapshots = complete ? successfulSnapshots + 1 : 0;
                // Give the source scanner and final day scheduling a chance to persist their last event.
                if (successfulSnapshots >= 3) { outcome = "completed"; break; }
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
            if (outcome == "timeout") fence.Stop("Runner reached its execution time limit.");
            engine.Pause();
            audit.Write("run-finished", new { outcome, atUtc = DateTimeOffset.UtcNow });
            // Dispose before final export so no in-flight result can change the delivered checkpoint.
            await coordinator.DisposeAsync(); await engine.DisposeAsync();
            var final = State.Read(paths);
            PrintState(final);
            File.WriteAllText(Path.Combine(paths.DataRoot, "real-api-run-result.json"), JsonSerializer.Serialize(new { outcome, state = final.Summary() }, Json));
            if (options.Get("output-dir") is { } output) final.Export(output, paths);
            return outcome == "completed" ? 0 : 2;
        }
        catch (Exception ex)
        {
            // Never serialize exceptions: their inner state could include request/credential material.
            Console.Error.WriteLine(JsonSerializer.Serialize(new { errorType = ex.GetType().Name, error = SafeText.Error(ex.Message) })); return 1;
        }
    }

    private static void PrintState(State state) => Console.WriteLine(JsonSerializer.Serialize(state.Summary(), Json));
    private static async Task WaitForImport(MeetingMinutesCoordinator coordinator, Guid id)
    {
        for (var i = 0; i < 100; i++)
        {
            try { await coordinator.GetMeetingAsync(id); return; }
            catch (KeyNotFoundException) { await Task.Delay(100); }
        }
        throw new InvalidOperationException("Meeting source was not imported within ten seconds.");
    }
    private static string[] ValidateInputs(string input, AppPaths paths, AppSettings settings)
    {
        var full = Path.GetFullPath(input);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("Selected input directory is missing.");
        var files = Directory.GetFiles(full).Where(f => settings.AudioExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)).ToArray();
        if (files.Length != 2) throw new InvalidOperationException("Input directory must contain exactly two selected audio copies.");
        if (full.StartsWith(paths.DataRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Input directory must be outside the profile directory because product intake excludes its own profile.");
        return files;
    }
    private static AppSettings Configure(Options options, SettingsService service)
    {
        var settings = service.Load();
        if (options.Get("config") is { } config)
        {
            var raw = File.ReadAllText(config);
            using var check = JsonDocument.Parse(raw);
            if (check.RootElement.EnumerateObject().Any(p => p.Name.Contains("key", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("secret", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Configuration files must not contain credentials.");
            settings = JsonSerializer.Deserialize<AppSettings>(raw, Json) ?? throw new InvalidDataException("Invalid settings configuration.");
        }
        settings.ApiBaseUrl = options.Get("asr-endpoint") ?? settings.ApiBaseUrl;
        settings.Model = options.Get("asr-model") ?? settings.Model;
        settings.TextApiBaseUrl = options.Get("text-endpoint") ?? settings.TextApiBaseUrl;
        settings.TextApiModel = options.Get("text-model") ?? settings.TextApiModel;
        // This acceptance runner is authorized for these exact billing routes only.
        if (!StringComparer.Ordinal.Equals(settings.ApiBaseUrl, "https://dashscope.aliyuncs.com")
            || !StringComparer.Ordinal.Equals(settings.TextApiBaseUrl, "https://ark.cn-beijing.volces.com/api/plan/v3"))
            throw new InvalidOperationException("This acceptance profile must use the two explicitly authorized exact ASR/text endpoint strings.");
        settings.FfmpegPath = options.Get("ffmpeg") ?? settings.FfmpegPath;
        settings.ModelPath = options.Get("voice-model") ?? settings.ModelPath;
        if (options.Get("text-output-limit") is { } limit) settings.TextOutputTokenLimit = int.Parse(limit, CultureInfo.InvariantCulture);
        if (options.Get("reasoning-effort") is { } reasoningEffort)
        {
            if (reasoningEffort is not ("none" or "high")) throw new ArgumentException("This recovery runner accepts an explicit reasoning effort of high or none.");
            settings.TextReasoningEffort = reasoningEffort;
        }
        if (options.Get("input-dir") is { } input) settings.InputDirectories = [Path.GetFullPath(input)];
        settings.OutputDirectory = Path.Combine(service.Paths.DataRoot, "automatic-exports");
        settings.Recursive = false; settings.CompletionPolicy = CompletionPolicy.Strict;
        settings.AutoProcessNewRecordings = false; settings.AutoGenerateMinutes = true;
        settings.AsrInFlightLimit = 1;
        settings.MaxRateLimitRetries = 0;
        settings.TextMaxRateLimitRetries = 0;
        return settings;
    }
}

internal sealed class Options
{
    private readonly Dictionary<string, string> values = new(StringComparer.Ordinal);
    public Dictionary<string, DateTimeOffset> MeetingStarts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string Mode { get; private set; } = "status";
    public bool Help { get; private set; }
    public bool ExplicitResend { get; private set; }
    public int TimeoutMinutes => Math.Clamp(int.Parse(Get("timeout-minutes") ?? "30", CultureInfo.InvariantCulture), 1, 120);
    public string? Get(string name) => values.GetValueOrDefault(name);
    public string Required(string name) => Get(name) is { Length: > 0 } value ? value : throw new ArgumentException("Missing --" + name);
    public static Options Parse(string[] args)
    {
        var result = new Options(); var modeSeen = false;
        string[] modes = ["bootstrap", "probe-text", "run", "status", "export", "retry-minutes", "queue-minutes", "queue-all-minutes", "resolve-asr", "confirm-meeting-times"];
        string[] valueFlags = ["profile-root", "input-dir", "output-dir", "config", "ffmpeg", "voice-model", "asr-endpoint", "asr-model", "text-endpoint", "text-model", "text-output-limit", "reasoning-effort", "timeout-minutes", "meeting-start"];
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--help" or "-h") { result.Help = true; continue; }
            if (args[i] == "--resend") { result.ExplicitResend = true; continue; }
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("All arguments must be named flags.");
            var name = args[i][2..];
            if (modes.Contains(name))
            {
                if (modeSeen) throw new ArgumentException("Choose one mode."); result.Mode = name; modeSeen = true;
                if (name is not ("retry-minutes" or "queue-minutes" or "resolve-asr")) continue;
            }
            else if (!valueFlags.Contains(name)) throw new ArgumentException("Unknown flag (credential arguments are forbidden).");
            if (++i >= args.Length) throw new ArgumentException("Missing flag value.");
            if (name == "meeting-start")
            {
                var split = args[i].LastIndexOf('='); if (split <= 0) throw new ArgumentException("Use --meeting-start filename=ISO8601-with-offset.");
                var stamp = args[i][(split + 1)..];
                if (!System.Text.RegularExpressions.Regex.IsMatch(stamp, @"(?:Z|[+-]\d{2}:\d{2})$")) throw new ArgumentException("Meeting time needs an explicit UTC offset.");
                result.MeetingStarts.Add(args[i][..split], DateTimeOffset.Parse(stamp, CultureInfo.InvariantCulture));
            }
            else result.values.Add(name, args[i]);
        }
        if (!result.Help && !Path.IsPathFullyQualified(result.Required("profile-root")))
            throw new ArgumentException("--profile-root must be an absolute path.");
        if (!result.Help && (result.Mode == "resolve-asr") != result.ExplicitResend)
            throw new ArgumentException("An uncertain ASR resend requires both --resolve-asr CHUNK_ID and --resend.");
        return result;
    }
    public const string Usage = """
        RealApiRunner --profile-root ABSOLUTE_PATH [one mode; default --status]
          --bootstrap       Read one redirected stdin JSON line {asrKey,textKey}; DPAPI only, no network.
          --probe-text      One real TextCompletionClient.TestConnectionAsync call.
          --run             Scan/confirm/enqueue exactly two copies in --input-dir; resume pending work.
          --resolve-asr ID --resend  Explicitly resend one uncertain ASR chunk, then resume remaining work.
          --retry-minutes ID Explicit text-only retry, preserving completed generation checkpoints.
          --queue-minutes ID Queue complete existing transcript; no ASR engine start.
          --queue-all-minutes Queue both completed transcripts under the current configuration; no ASR start.
          --confirm-meeting-times Confirm the two authorized starts, then generate/reuse only the target day digest.
          --status          Strictly read-only existing SQLite summary; no network or initialization.
          --export          Strictly read-only export to required --output-dir; no network.
        Optional: --config PATH (AppSettings JSON without credentials), --ffmpeg PATH,
        --voice-model PATH, --asr-endpoint URL, --asr-model NAME, --text-endpoint URL,
        --text-model NAME, --text-output-limit N, --reasoning-effort high|none, --output-dir PATH, --timeout-minutes 1..120 (default 30),
        --meeting-start "ORIGINAL_FILENAME=2026-11-17T14:00:00+08:00" (repeatable, --run only).
        Filename dates remain unconfirmed candidates until an explicit meeting-start is supplied.
        Failure stops network submission; no automatic retry, including HTTP 429.
        """;
}
