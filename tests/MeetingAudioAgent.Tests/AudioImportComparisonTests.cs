using System.Buffers.Binary;
using System.Runtime.InteropServices;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Tests;

public sealed class AudioImportComparisonTests : IDisposable
{
    private const int Rate = 16_000;
    private readonly string root = Path.Combine(Path.GetTempPath(), "recording-import-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Batch_finds_renamed_samples_and_different_container_bytes_and_retains_shared_content()
    {
        var library = Path.Combine(root, "library");
        var incoming = Path.Combine(root, "incoming");
        Directory.CreateDirectory(incoming);
        var signal = Signal(31, 32);
        var original = Wave(library, "meeting.wav", signal);
        var duplicateBytes = Path.Combine(incoming, "1-重命名.wav");
        File.Copy(original, duplicateBytes);
        var equivalentAudio = Wave(incoming, "2-元数据不同.wav", signal, withMetadata: true);
        var partial = Wave(incoming, "3-部分重叠.wav", signal.AsSpan(4_535 * 16, 23 * Rate).ToArray());
        var extended = Wave(incoming, "4-带新增内容.wav", signal.Concat(Signal(32, 11)).ToArray());
        var newMeeting = Wave(incoming, "5-新会议.wav", Signal(71, 23));
        var newMeetingAlias = Path.Combine(incoming, "6-本批副本.wav");
        File.Copy(newMeeting, newMeetingAlias);

        var paths = new AppPaths(Path.Combine(root, "data"));
        var settings = new AppSettings { InputDirectories = [library], StableSeconds = 0, OutputDirectory = Path.Combine(root, "results"),
            RecordingMinimumSeconds = 0, RecordingSpeechMinimumSeconds = 0 };
        var store = new SqliteRepository(paths);
        store.Initialize();
        var noNetwork = new DashlessAsr();
        await using var engine = new AgentEngine(paths, settings, store, new AudioService(paths, settings), noNetwork, new NullVoiceService());
        await engine.ScanAsync();
        var stored = Assert.Single(store.GetRecordings());
        settings.InputDirectories.Add(incoming);
        settings.Model = "changed-config";

        var result = await engine.ScanImportedDirectoryAsync(incoming);

        Assert.Empty(result.Errors);
        Assert.Equal(3, result.Duplicates);
        var exact = result.ImportMatches.Where(match => match.Kind == AudioImportMatchKind.Identical).ToArray();
        Assert.Contains(exact, match => match.FilePath == duplicateBytes && match.ExistingRecordingId == stored.Id);
        Assert.Contains(exact, match => match.FilePath == equivalentAudio && match.ExistingRecordingId == stored.Id);
        Assert.Contains(exact, match => match.FilePath == newMeetingAlias && match.ExistingName == Path.GetFileName(newMeeting));
        Assert.Contains(result.ImportMatches, match => match.FilePath == partial && match.ExistingRecordingId == stored.Id && match.Kind == AudioImportMatchKind.SuspectedOverlap);
        Assert.Contains(result.ImportMatches, match => match.FilePath == extended && match.ExistingRecordingId == stored.Id && match.Kind == AudioImportMatchKind.SuspectedOverlap);
        Assert.Equal(4, store.GetRecordings().Count);
        Assert.Equal(6, Directory.GetFiles(incoming).Length);
        Assert.Contains(store.GetSources(stored.Id), source => source.Path == equivalentAudio && source.ImportedContentAlias);
        var repeated = await engine.ScanImportedDirectoryAsync(incoming);
        Assert.Equal(3, repeated.Duplicates);
        Assert.Equal(4, store.GetRecordings().Count);
        Assert.Equal(0, noNetwork.Requests);
    }

    [Fact]
    public async Task Embedded_capture_receipts_restore_archive_metadata_only_for_matching_audio()
    {
        var archive = Path.Combine(root, "moved-archive");
        var day = Path.Combine(archive, "原始录音", "2026-11-19");
        Directory.CreateDirectory(day);
        var started = new DateTimeOffset(2026, 11, 19, 11, 0, 0, TimeSpan.FromHours(8));
        var first = MakeReceipt(Guid.NewGuid(), true);
        var wrong = MakeReceipt(Guid.NewGuid(), false);
        var paths = new AppPaths(Path.Combine(root, "data"));
        var settings = new AppSettings { InputDirectories = [archive], StableSeconds = 0, CompletionPolicy = CompletionPolicy.Strict,
            OutputDirectory = Path.Combine(root, "other-output"), RecordingMinimumSeconds = 0, RecordingSpeechMinimumSeconds = 0 };
        var store = new SqliteRepository(paths);
        store.Initialize();
        await using var engine = new AgentEngine(paths, settings, store, new AudioService(paths, settings), new DashlessAsr(), new NullVoiceService());
        Assert.Equal(0, (await engine.ScanAsync()).Found);

        var import = await engine.ScanImportedDirectoryAsync(archive);

        Assert.Equal(2, import.Found);
        var captured = Assert.Single(store.GetRecordings(), recording => recording.Capture is not null);
        Assert.Equal(first.Id, captured.Id);
        Assert.Equal(started, captured.Capture!.StartedAt);
        Assert.Equal(archive, captured.Capture.ResultsDirectory);
        Assert.True(Assert.Single(await engine.GetRecordingsAsync(), item => item.Id == captured.Id).IsImported);
        Assert.Equal(CaptureChannelLayout.LeftMicrophoneRightComputer, captured.ChannelLayout);
        Assert.Equal(RecordingState.Ready, captured.State);
        // A verified receipt proves file completion in strict mode, but does not contain local
        // names, revoked flags, speaker diagnostics or the user's corrected title.
        var local = captured.Capture with
        {
            Title = "本地校正标题", MeetingPageSpeakerLabelsRevoked = true, SpeakerPageIssue = PageSamplingIssue.Filtered,
            DingTalkSpeakerSamples =
            [
                new(300, true, "本地姓名") { ReliableName = true },
                new(900, false, null) { WrongOutputUntilMs = 2400, Provider = MeetingPageProvider.Feishu }
            ]
        };
        store.SaveRecording(captured with { Capture = local, AutoEligible = true, DurationMs = 44_750 });
        var repeated = await engine.ScanImportedDirectoryAsync(archive);
        Assert.Empty(repeated.Errors);
        var reopened = store.GetRecording(captured.Id);
        Assert.Equal(RecordingState.Ready, reopened.State);
        Assert.False(reopened.AutoEligible);
        Assert.Equal(44_750, reopened.DurationMs);
        Assert.Equal(captured.ContentHash, reopened.ContentHash);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(local), System.Text.Json.JsonSerializer.Serialize(reopened.Capture));
        var untrusted = Assert.Single(store.GetRecordings(), item => store.GetSources(item.Id).Any(s => s.Path == wrong.Path));
        Assert.Equal(RecordingState.WaitingConfirmation, untrusted.State);
        Assert.Equal(CaptureChannelLayout.Unknown, untrusted.ChannelLayout);
        await engine.ConfirmCompletedAsync(untrusted.Id);
        Assert.Equal(RecordingState.Ready, store.GetRecording(untrusted.Id).State);

        (Guid Id, string Path) MakeReceipt(Guid id, bool valid)
        {
            var file = Path.Combine(day, $"20261119_110000_capture_{id:N}.mp3");
            File.WriteAllBytes(file, id.ToByteArray());
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
            File.WriteAllText(file + ".capture.json", System.Text.Json.JsonSerializer.Serialize(new
            {
                schemaVersion = 2, id, startedAt = started, endedAt = started.AddSeconds(45), duration = TimeSpan.FromSeconds(45), interrupted = false,
                fileLength = 16, sha256 = valid ? hash : new string('0', 64), report = new { title = "归档恢复" }
            }));
            return (id, file);
        }
    }

    private static string Wave(string directory, string name, short[] audio, bool withMetadata = false)
    {
        var file = Path.Combine(directory, name);
        var data = MemoryMarshal.AsBytes(audio.AsSpan()).ToArray();
        WavePcm.Write(file, new PcmWave(Rate, 1, 16, data));
        if (!withMetadata) return file;
        using var stream = File.Open(file, FileMode.Open, FileAccess.ReadWrite);
        stream.Position = stream.Length;
        stream.Write("JUNK\u0004\0\0\0tag "u8);
        stream.Position = 4;
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)stream.Length - 8);
        stream.Write(length);
        return file;
    }

    private static short[] Signal(int seed, int seconds)
    {
        var random = new Random(seed);
        var signal = new short[seconds * Rate];
        var band = Rate / 2;
        for (var start = 0; start < signal.Length; start += band)
        {
            var level = Math.Pow(10, random.Next(18, 67) / 20d);
            var frequency = random.Next(85, 1850);
            for (var index = 0; index < band; index++)
                signal[start + index] = (short)(level * Math.Sin(2 * Math.PI * index * frequency / Rate));
        }
        return signal;
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }

    private sealed class DashlessAsr : IAsrClient
    {
        public int Requests { get; private set; }
        public Task<AsrResponse> TranscribeAsync(AsrRequest request, CancellationToken ct = default)
        {
            Requests++;
            throw new InvalidOperationException("导入内容比对不应调用 ASR。");
        }
    }

    private sealed class NullVoiceService : IVoiceService
    {
        public Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PersonProfile>>([]);
        public Task<VoiceStatus> GetStatusAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<VoiceMatchResult> MatchAsync(VoiceMatchRequest request, CancellationToken ct = default) => throw new NotSupportedException();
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
