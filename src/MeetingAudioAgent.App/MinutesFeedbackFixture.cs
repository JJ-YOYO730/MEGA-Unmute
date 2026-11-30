using System.Text.Json;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.App;

/// <summary>Synthetic transcript and local minutes results for the adaptive reader checks.</summary>
internal static class MinutesFeedbackFixture
{
    internal const string RecordingMarker = "纪要排版验收";
    internal const string OriginalName = "明宣";
    internal const string SelfName = "顾明轩";
    internal const string ColleagueName = "顾轻帆";
    internal const string AliasTask = "提交安装包校验清单";
    internal const string FirstLead = "本次确认发布包的校验步骤、便携包复核和验收截图的归档时间。";
    internal const string UpdatedLead = "更新后的纪要包含安装包和便携包的校验步骤，以及三组窗口的验收安排。";
    private const string PackageTopic = "安装包与便携包";
    private const string ScreenshotsTopic = "界面验收与归档";
    private const string Counterexample = "明宣传感器的接口输出保持原样。";
    private const string FirstDecision = "安装包和便携包统一在隔离目录验证。";
    private const string SecondDecision = "验收截图归档后只保留可复查的合成资料。";
    private const string ColleagueTask = "复核便携包解压记录";
    private const string ScreenshotTask = "归档三组窗口的验收截图";
    private const int SampleRate = 8000;
    private const int DurationSeconds = 120;

    internal static Guid Seed(AppServices services, PersonProfile self, PersonProfile colleague)
    {
        var id = Guid.NewGuid();
        var chunk = Guid.NewGuid();
        var basename = $"20260108_093000_{RecordingMarker}";
        var path = Path.Combine(services.Paths.DataRoot, "minutes-feedback-fixture", id.ToString("N"), basename + ".wav");
        WavePcm.Write(path, new(SampleRate, 1, 16, new byte[SampleRate * DurationSeconds * sizeof(short)]));
        var store = new SqliteRepository(services.Paths);
        store.SaveRecording(new(id, basename + ".wav", id.ToString("N"), path, RecordingMarker,
            RecordingState.Completed, DurationMs: DurationSeconds * 1000));
        store.SaveChunk(new(chunk, id, 0, RecordingMarker, path, 0, SampleRate * DurationSeconds,
            SampleRate, id.ToString("N"), ChunkState.Completed));

        var statements = new (string Text, PersonProfile Speaker, long Start)[]
        {
            (FirstDecision, colleague, 2700),
            ($"{OriginalName}下周二前负责{AliasTask}。", colleague, 9000),
            (Counterexample, colleague, 14000),
            ($"我会在周四{ColleagueTask}。", colleague, 20000),
            (SecondDecision, self, 48000),
            ($"我来{ScreenshotTask}，周五前完成。", self, 57000)
        };
        store.SaveUtterances(statements.Select((statement, index) => new Utterance(Guid.NewGuid(), id, chunk, index,
            statement.Text, null, statement.Speaker.Id == self.Id ? "1" : "2", statement.Start, statement.Start + 2400,
            statement.Start, statement.Start + 2400, ManualPersonId: statement.Speaker.Id,
            IdentitySource: IdentitySource.Manual, IsLocked: true)));
        return id;
    }

    internal static MinutesArtifact Generate(MeetingTranscript source, int run)
    {
        var lines = source.Lines;
        var lead = run == 1 ? FirstLead : UpdatedLead;
        var title = "发布核对与回归安排";
        var decisions = new EvidencePoint[]
        {
            new("verified-release", FirstDecision, [lines[0].Id]),
            new("archive-screenshots", SecondDecision, [lines[4].Id])
        };
        var actions = new MeetingActionEvidence[]
        {
            new(AliasTask, OriginalName, null, null, null, "下周二前", null, "deadline", "assigned", [lines[1].Id]),
            new(ColleagueTask, ColleagueName, null, null, null, "周四前", null, "deadline", "assigned", [lines[3].Id])
                { OwnerIdentity = lines[3].SpeakerIdentity },
            new(ScreenshotTask, SelfName, null, null, null, "周五前", null, "deadline", "assigned", [lines[5].Id])
                { OwnerIdentity = lines[5].SpeakerIdentity }
        };
        var data = JsonSerializer.Serialize(new
        {
            title,
            date = "",
            meta = "",
            lead,
            board = new { title = "", summary = Array.Empty<string>(), cardsTitle = "", cards = Array.Empty<object>(),
                tableTitle = "", columns = Array.Empty<string>(), rows = Array.Empty<object>() },
            decisions = decisions.Select(point => new { outcome = point.Text, problem = "", options = Array.Empty<string>(), basis = "" }),
            actions = actions.Select(action => new { task = action.Action, owner = action.Owner, due = action.DueRaw }),
            topics = new[]
            {
                Topic(PackageTopic, "发布验证", [("决策", FirstDecision), ("安排", lines[1].Text), ("现状", Counterexample)]),
                Topic(ScreenshotsTopic, "截图归档", [("决策", SecondDecision), ("承诺", lines[5].Text)])
            },
            flow = (object?)null,
            chapters = new[]
            {
                new { at = "00:02", title = PackageTopic, text = FirstDecision },
                new { at = "00:48", title = ScreenshotsTopic, text = SecondDecision }
            },
            quotes = new[] { new { text = lines[1].Text, speaker = lines[1].Speaker, why = AliasTask } }
        });
        return ApprovedMinutesTemplate.Rebuild(data, source,
            new MeetingAuxiliary(title, lead, [new("archive-plan", lines[5].Text, [lines[5].Id])], [])
                { ActionEvidence = actions, DecisionEvidence = decisions });

        static object Topic(string title, string group, (string Label, string Text)[] items) => new
        {
            title, groups = new[] { new { title = group, items = items.Select(item => new { label = item.Label, text = item.Text }) } }
        };
    }
}
