using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.TextProcessing;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.App;

/// <summary>Prepares silent audio and deterministic transcript lines for the companion UI check.</summary>
internal static class CompanionActionsFixture
{
    internal const string Topic = "离线发布准备";
    internal const string Project = "安装包交付";
    internal const string RecordingMarker = "伙伴验收";
    internal const string SelfName = MinutesFeedbackFixture.SelfName;
    internal const string ColleagueName = "周晓川";
    internal const string ScheduleTitle = "发布结果核对";
    private const int Rate = 8000;
    private const int Duration = 36;

    private sealed record Statement(string Task, string Quote, string? Deadline, bool HasOwner, bool ColleagueSpeaks = false);

    private static readonly Statement[][] MeetingStatements =
    [
        [
            Assignment("整理安装包校验清单"),
            Assignment("准备便携包验证记录"),
            Assignment("更新离线验收步骤"),
            Assignment("提交回归试跑报告", colleagueSpeaks: true),
            new("补齐启动测量记录", $"我回头补齐启动测量记录，再发给{ColleagueName}。", "回头", true),
            new("复核通知触发条件", "我来复核通知触发条件，明天17:00前同步。", "明天17:00", false),
            new("整理发布备注", "我会整理发布备注，下周发给大家。", "下周", false),
            new("确认样本迁移清单", "我来确认样本迁移清单，回头发给大家。", "回头", false),
            new("补齐时间线截图", "我来补齐时间线截图，明天17:00前给大家。", "明天17:00", false)
        ],
        [Assignment("核对安装后启动记录"), Assignment("准备离线更新步骤"), Assignment("复查归档目录结构", colleagueSpeaks: true)],
        [Assignment("复核托盘提示样式"), Assignment("补充回归包版本备注"), Assignment("记录通知投递结果", colleagueSpeaks: true)],
        [Assignment("汇总应用启动样本"), Assignment("核对随附的操作说明"), Assignment("复查开始菜单入口", colleagueSpeaks: true)]
    ];

    private static readonly IReadOnlyDictionary<string, Statement> StatementsByQuote = MeetingStatements.SelectMany(rows => rows)
        .ToDictionary(statement => statement.Quote, StringComparer.Ordinal);

    private static Statement Assignment(string title, bool colleagueSpeaks = false) => new(title,
        $"我来{title}，今天17:00前发给{(colleagueSpeaks ? SelfName : ColleagueName)}。", "今天17:00", true, colleagueSpeaks);

    internal static Guid AddMeeting(AppServices services, PersonProfile self, PersonProfile colleague,
        int number, DateTimeOffset start, DateTimeOffset? end = null, string? captureTitle = null)
    {
        var folder = Path.Combine(services.Paths.DataRoot, "companion-fixture");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "synthetic-silence.wav");
        if (!File.Exists(path)) WriteSilentWave(path);
        var id = Guid.NewGuid();
        var chunk = Guid.NewGuid();
        var recordingName = $"{start:yyyyMMdd_HHmmss}_{RecordingMarker}-{number}.wav";
        var title = captureTitle ?? $"{RecordingMarker}-{number}";
        var repository = new SqliteRepository(services.Paths);
        var archive = Path.Combine(folder, $"meeting-{number}");
        repository.SaveRecording(new Recording(id, recordingName, id.ToString("N"), path, RecordingMarker,
            RecordingState.Completed, DurationMs: Duration * 1000)
        {
            Capture = new(archive, title, start, end ?? start.AddSeconds(Duration), false)
        });
        repository.SaveChunk(new(chunk, id, 0, RecordingMarker, path, 0, Rate * Duration,
            Rate, id.ToString("N"), ChunkState.Completed));
        var samples = MeetingStatements[number - 1];
        repository.SaveUtterances(samples.Select((row, index) =>
        {
            var from = 500 + index * 3700;
            var to = from + 2400;
            var person = row.HasOwner ? row.ColleagueSpeaks ? colleague : self : null;
            return new Utterance(Guid.NewGuid(), id, chunk, index, row.Quote, null,
                row.ColleagueSpeaks ? "2" : row.HasOwner ? "1" : "3", from, to, from, to,
                ManualPersonId: person?.Id, IdentitySource: person is null ? IdentitySource.Unknown : IdentitySource.Manual,
                IsLocked: person is not null);
        }));
        return id;
    }

    internal sealed class FixtureMinutesGenerator : IMinutesGenerator
    {
        // Use the active template identity so old diagnostic versions still load exactly as before.
        public string TemplateVersion { get; } = new MinutesGenerator(new OfflineTextClient(), new()).TemplateVersion;
        internal ConcurrentDictionary<Guid, int> GeneratedMeetings { get; } = new();
        internal Func<Guid, CancellationToken, Task>? BeforeMeeting { get; set; }
        internal int DayCalls;

        public async Task<MinutesArtifact> GenerateAsync(MeetingTranscript source, TextApiConfiguration configuration,
            IGenerationCheckpoint checkpoint, IProgress<string>? progress = null, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (BeforeMeeting is { } before) await before(source.MeetingId, ct);
            if (source.RecordingName.Contains(MinutesFeedbackFixture.RecordingMarker, StringComparison.Ordinal))
                return MinutesFeedbackFixture.Generate(source, GeneratedMeetings.AddOrUpdate(source.MeetingId, 1, (_, count) => count + 1));
            if (source.RecordingName.Contains(VoiceIdentityFixture.RecordingMarker, StringComparison.Ordinal))
                return VoiceIdentityFixture.Generate(source);
            if (!source.RecordingName.Contains(RecordingMarker, StringComparison.Ordinal))
                throw new GenerationFailureException("伙伴验收只生成合成会议纪要。");
            var valid = source.Lines.Select(line => (Line: line, Statement: StatementsByQuote[line.Text])).ToArray();
            var self = valid.First(row => row.Statement.HasOwner && !row.Statement.ColleagueSpeaks).Line;
            var colleague = valid.First(row => row.Statement.ColleagueSpeaks).Line;
            var actions = valid.Select(row => new MeetingActionEvidence(row.Statement.Task,
                row.Statement.HasOwner ? row.Line.Speaker : null, null,
                row.Statement.HasOwner ? row.Statement.ColleagueSpeaks ? self.Speaker : colleague.Speaker : null,
                null, row.Statement.Deadline, null, "deadline", "assigned", [row.Line.Id])
            {
                OwnerIdentity = row.Statement.HasOwner ? row.Line.SpeakerIdentity : null,
                RecipientIdentity = row.Statement.HasOwner
                    ? row.Statement.ColleagueSpeaks ? self.SpeakerIdentity : colleague.SpeakerIdentity
                    : null
            }).ToArray();
            var highlights = new[] { new EvidencePoint("package", Topic, [self.Id, colleague.Id]) };
            var aux = new MeetingAuxiliary(Topic, "确认校验清单、便携包验证和离线验收步骤。", highlights, [])
            {
                ActionEvidence = actions
            };
            var data = JsonSerializer.Serialize(new
            {
                title = Topic,
                date = "",
                meta = "",
                lead = aux.Summary,
                board = new
                {
                    title = "交付准备",
                    summary = new[] { aux.Summary },
                    cardsTitle = "",
                    cards = Array.Empty<object>(),
                    tableTitle = "",
                    columns = Array.Empty<string>(),
                    rows = Array.Empty<object>()
                },
                topics = Array.Empty<object>(),
                flow = (object?)null,
                chapters = Array.Empty<object>(),
                decisions = Array.Empty<object>(),
                actions = actions.Select(action => new { task = action.Action, owner = action.Owner ?? "", due = action.DueRaw ?? "" }),
                quotes = Array.Empty<object>()
            });
            var artifact = ApprovedMinutesTemplate.Rebuild(data, source, aux);
            GeneratedMeetings.AddOrUpdate(source.MeetingId, 1, (_, count) => count + 1);
            return artifact;
        }

        public Task<DayDigest> GenerateDayAsync(DateOnly day, string timeZoneId, IReadOnlyList<DayMeetingInput> meetings,
            TextApiConfiguration configuration, IGenerationCheckpoint checkpoint, IProgress<string>? progress = null,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref DayCalls);
            return CompleteDayAsync(ct);
        }

        internal TaskCompletionSource? DayHold;

        private async Task<DayDigest> CompleteDayAsync(CancellationToken ct)
        {
            if (DayHold is { } hold) await hold.Task.WaitAsync(ct);
            return new DayDigest([]);
        }
    }

    internal static Guid AddVoiceSample(AppServices services, Guid personId, Guid recordingId, DateTimeOffset created)
    {
        var chunk = new SqliteRepository(services.Paths).GetChunks(recordingId).Single();
        var id = Guid.NewGuid();
        var name = id.ToString("N") + ".wav";
        var path = Path.Combine(services.Paths.VoiceSamplesDirectory, name);
        WriteSilentWave(path);
        using var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = services.Paths.VoiceDatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        database.Open();
        using var command = database.CreateCommand();
        command.CommandText = """
            INSERT INTO voice_samples(id,person_id,recording_id,chunk_id,file_name,source_path,ranges_json,model_version,
                preprocessing_version,created_at,quality_json,embedding,dimensions,source_hash,user_confirmed)
            VALUES($id,$person,$recording,$chunk,$name,$source,$ranges,'silent-test-only','pcm16-mono',$at,'{}',zeroblob(4),1,$hash,1)
            """;
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$person", personId.ToString());
        command.Parameters.AddWithValue("$recording", recordingId.ToString());
        command.Parameters.AddWithValue("$chunk", chunk.Id.ToString());
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$source", chunk.WavPath);
        command.Parameters.AddWithValue("$ranges", """[{"StartMs":0,"EndMs":36000}]""");
        command.Parameters.AddWithValue("$at", created.ToString("O"));
        command.Parameters.AddWithValue("$hash", chunk.Sha256);
        command.ExecuteNonQuery();
        return id;
    }

    private static void WriteSilentWave(string path)
    {
        const int sampleBytes = Rate * Duration * sizeof(short);
        using var writer = new BinaryWriter(File.Open(path, FileMode.CreateNew, FileAccess.Write), Encoding.ASCII);
        writer.Write("RIFF"u8);
        writer.Write(36 + sampleBytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(Rate);
        writer.Write(Rate * sizeof(short));
        writer.Write((short)sizeof(short));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(sampleBytes);
        writer.Write(new byte[sampleBytes]);
    }
}
