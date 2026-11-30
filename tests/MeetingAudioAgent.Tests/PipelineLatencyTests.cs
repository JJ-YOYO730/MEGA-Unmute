using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.TextProcessing;
using Xunit.Abstractions;

namespace MeetingAudioAgent.Tests;

public sealed class PipelineLatencyTests(ITestOutputHelper output)
{
    private static readonly string[] Statements =
    ["最初建议周三发布。", "核对后决定周五发布。", "李工周四完成接口回归。", "发布前保留变更记录。"];

    [Fact]
    public async Task Whole_meeting_waits_for_all_ASR_chunks_and_sends_one_text_request()
    {
        var result = await RunAsync();
        output.WriteLine(JsonSerializer.Serialize(result));
        Assert.True(result.AsrPeak > 1);
        Assert.True(result.WholeRequestMs >= result.LastAsrMs);
        Assert.Equal(1, result.MeetingTextRequests);
    }

    private static async Task<RunResult> RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "meeting-pipeline-fixture-" + Guid.NewGuid().ToString("N"));
        var input = Path.Combine(root, "input");
        Directory.CreateDirectory(input);
        try
        {
            var paths = AppPaths.CreateDefault(Path.Combine(root, "data"));
            var settings = new AppSettings
            {
                InputDirectories = [input], OutputDirectory = Path.Combine(root, "output"),
                RecordingMinimumSeconds = 0, RecordingSpeechMinimumSeconds = 0,
                CompletionPolicy = CompletionPolicy.Strict, ScanIntervalSeconds = 3600, ApiBaseUrl = "https://speech.invalid",
                TextApiBaseUrl = "https://text.invalid/v1", TextApiModel = "fixture", AutoProcessNewRecordings = true,
                AutoGenerateMinutes = true, AsrInFlightLimit = 16, TextConcurrency = 8
            };
            var credentials = new SettingsService(paths);
            credentials.SaveTextApiKey("only-for-local-fixture", settings.TextApiBaseUrl);
            var elapsed = new Stopwatch();
            var asr = new DelayedSpeech(elapsed);
            var text = new DelayedText(elapsed);
            await using var engine = new AgentEngine(paths, settings, new SqliteRepository(paths), new AudioService(paths, settings), asr, new UnavailableVoice());
            await using var coordinator = new MeetingMinutesCoordinator(paths, settings, engine, credentials, new MinutesGenerator(text, settings));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            await coordinator.InitializeAsync(ct);
            await engine.InitializeAsync(ct);
            await engine.ScanAsync(ct);
            var source = Path.Combine(input, "合成发布评审.wav");
            var pcm = new byte[32_000 * 721];
            var synthetic = new Random(37);
            for (var start = 0; start < 721; start += 240)
                synthetic.NextBytes(pcm.AsSpan(start * 32_000, 32_000));
            WavePcm.Write(source, new(16000, 1, 16, pcm));
            elapsed.Start();
            await File.WriteAllTextAsync(source + settings.CompletionMarkerSuffix,
                JsonSerializer.Serialize(SourceSnapshot.CaptureVersion(source, true)), ct);
            await engine.ScanAsync(ct);
            var recording = Assert.Single(await engine.GetRecordingsAsync(ct));
            async Task<MeetingDetail> ReadAsync()
            {
                while (true)
                {
                    try { return await coordinator.GetMeetingAsync(recording.Id, ct); }
                    catch (KeyNotFoundException) { await Task.Delay(40, ct); }
                }
            }
            MeetingDetail result;
            while ((result = await ReadAsync()).CurrentVersion is null)
            {
                Assert.False(result.Status is MinutesJobState.Failed or MinutesJobState.Uncertain, result.Meeting.Error);
                await Task.Delay(40, ct);
            }
            var duration = elapsed.ElapsedMilliseconds;
            var data = ApprovedMinutesTemplate.ParseData(result.CurrentVersion.Artifact.DataJson, result.Source);
            var decision = Assert.Single(data["decisions"]!.AsArray());
            Assert.Contains("周五发布", decision!["outcome"]!.GetValue<string>());
            var task = Assert.Single(data["actions"]!.AsArray());
            Assert.Contains("完成接口回归", task!["task"]!.GetValue<string>());
            Assert.Equal("李工", task["owner"]!.GetValue<string>());
            Assert.Equal("周四", task["due"]!.GetValue<string>());
            Assert.Equal(4, result.Source.Lines.Count);
            Assert.Empty(result.CurrentVersion.Artifact.Auxiliary.Questions);
            Assert.InRange(result.Meeting.RecordingToMinutesElapsed?.TotalMilliseconds ?? -1, duration - 2000, duration + 2000);
            Assert.Equal(result.Source.Lines[1].Id, Assert.Single(Assert.Single(result.CurrentVersion.Artifact.Auxiliary.DecisionEvidence!).LineIds));
            return new(duration, asr.Peak, asr.LastReplyMs, text.WholeRequestMs, text.MeetingRequests);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed record RunResult(long ElapsedMs, int AsrPeak, long LastAsrMs, long WholeRequestMs, int MeetingTextRequests);

    private sealed class DelayedSpeech(Stopwatch clock) : IAsrClient
    {
        private readonly object gate = new();
        private int active;
        public int Peak { get; private set; }
        public long LastReplyMs { get; private set; }

        public async Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default)
        {
            lock (gate) { active++; Peak = Math.Max(Peak, active); }
            try
            {
                await Task.Delay(request.Chunk.Index == 3 ? 2100 : 1000, ct);
                var sentence = new { text = Statements[request.Chunk.Index], speaker_id = "0", begin_time = 0, end_time = 900 };
                return new(200, JsonSerializer.Serialize(new { output = new { sentences = new[] { sentence } } }));
            }
            finally { lock (gate) { LastReplyMs = clock.ElapsedMilliseconds; active--; } }
        }
    }

    private sealed class DelayedText(Stopwatch clock) : ITextCompletionClient
    {
        private long wholeRequest = -1;
        public long WholeRequestMs => Interlocked.Read(ref wholeRequest);
        public int MeetingRequests;

        public async Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            var input = JsonNode.Parse(userPrompt)!.AsObject();
            Assert.Null(input["day"]);
            Assert.Equal("full", input["coverage"]!.GetValue<string>());
            Interlocked.CompareExchange(ref wholeRequest, clock.ElapsedMilliseconds, -1);
            Interlocked.Increment(ref MeetingRequests);
            await Task.Delay(500, ct);
            var lines = input["lines"]!.AsArray().OfType<JsonArray>().ToArray();
            var items = new JsonArray();
            var tasks = new JsonArray();
            var refs = new JsonArray();
            foreach (var line in lines)
            {
                var id = line[0]!.GetValue<string>();
                var spoken = line[5]!.GetValue<string>();
                refs.Add(id);
                if (spoken.Contains("接口回归", StringComparison.Ordinal))
                {
                    tasks.Add(new JsonObject { ["id"] = "T1", ["topic_id"] = "P1", ["action"] = "完成接口回归",
                        ["assignment"] = "assigned", ["owner"] = "李工", ["due"] = new JsonObject { ["raw"] = "周四", ["strength"] = "firm" },
                        ["evidence"] = new JsonArray(id) });
                }
                else
                {
                    items.Add(new JsonObject { ["id"] = "I" + (items.Count + 1), ["topic_id"] = "P1",
                        ["kind"] = spoken.Contains("决定", StringComparison.Ordinal) ? "decision" : "proposal", ["text"] = spoken,
                        ["evidence"] = new JsonArray(id) });
                }
            }
            return new JsonObject { ["items"] = items, ["tasks"] = tasks, ["topics"] = new JsonArray(new JsonObject
                { ["id"] = "P1", ["title"] = "发布评审", ["refs"] = refs }) }.ToJsonString();
        }

        public Task<TextConnectionResult> TestConnectionAsync(TextApiConfiguration configuration, string? unsavedApiKey = null, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private sealed class UnavailableVoice : IVoiceService
    {
        public Task<VoiceStatus> GetStatusAsync(CancellationToken ct = default) => Task.FromResult(new VoiceStatus(false, "fixture", null));
        public Task<VoiceMatchResult> MatchAsync(VoiceMatchRequest request, CancellationToken ct = default) => Task.FromResult(new VoiceMatchResult(null, null, null, "fixture"));
        public Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PersonProfile>>([]);
        public Task<PersonProfile> CreatePersonAsync(string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenamePersonAsync(Guid personId, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<VoiceSampleInfo>> GetSamplesAsync(Guid personId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<VoiceSampleInfo> RegisterSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveSampleAsync(Guid sampleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task MergePersonsAsync(Guid sourcePersonId, Guid targetPersonId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeletePersonAsync(Guid personId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task BackupAsync(string destinationPath, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
