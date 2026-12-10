using System.Text.Json;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App;

internal static partial class VoiceIdentityFixture
{
    internal static MinutesArtifact Generate(MeetingTranscript source)
    {
        const string title = "离线交付记录复核（合成）";
        const string summary = "确认整理启动耗时、校验值和归档记录的安排。";
        var first = source.Lines.Single(line => line.Text == "请把结果汇总到同一张表。");
        var second = source.Lines.Single(line => line.Text == "会后我再发一份空白模板。");
        var decisions = new EvidencePoint[]
        {
            new("combine-results", "把复核结果汇总到同一张表。", [first.Id]),
            new("send-template", "会后发送空白模板。", [second.Id])
        };
        var data = JsonSerializer.Serialize(new
        {
            title,
            date = "",
            meta = "",
            lead = summary,
            board = new
            {
                title = "", summary = Array.Empty<string>(), cardsTitle = "", cards = Array.Empty<object>(),
                tableTitle = "", columns = Array.Empty<string>(), rows = Array.Empty<object>()
            },
            decisions = decisions.Select(point => new { outcome = point.Text, problem = "", options = Array.Empty<string>(), basis = "" }),
            actions = Array.Empty<object>(),
            topics = Array.Empty<object>(),
            flow = (object?)null,
            chapters = Array.Empty<object>(),
            quotes = new[]
            {
                new { text = first.Text, speaker = first.Speaker, why = decisions[0].Text },
                new { text = second.Text, speaker = second.Speaker, why = decisions[1].Text }
            }
        });
        return ApprovedMinutesTemplate.Rebuild(data, source,
            new MeetingAuxiliary(title, summary, [], []) { DecisionEvidence = decisions });
    }
}
