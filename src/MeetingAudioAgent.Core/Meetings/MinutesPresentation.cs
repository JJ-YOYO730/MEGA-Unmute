using System.Text.Json;
using System.Text.Json.Nodes;

namespace MeetingAudioAgent.Core.Meetings;

internal static class MinutesPresentation
{
    internal const string UnmergedTopic = "分段讨论记录";
    internal static bool IsStandaloneReviewSection(string title) =>
        title.Trim().TrimEnd('：', ':') is "待确认事项" or "待确认" or "待核对事项" or "待核对";

    internal static bool IsHistoricalFallback(MinutesVersion version)
    {
        if (version.TemplateVersion != MinutesGenerator.SegmentedFactsTemplateVersion) return false;
        try
        {
            var data = ApprovedMinutesTemplate.ParseData(version.Artifact.DataJson);
            return Summary(data) == "" && ApprovedMinutesTemplate.A(data, "decisions").Count == 0
                && ApprovedMinutesTemplate.A(data, "actions").Count == 0
                && ApprovedMinutesTemplate.A(data, "topics") is [JsonObject topic]
                && Text(topic, "title") == UnmergedTopic;
        }
        catch (Exception exception) when (exception is JsonException or FormatException) { return false; }
    }

    internal static JsonObject BuildLocal(MeetingTranscript source, MinutesSpeakerLabels speakers, JsonObject facts)
    {
        var lead = Text(facts, "overview").Trim();
        var data = EmptyData(Text(facts, "title"), lead);
        var items = ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(facts, "items")).ToArray();
        data["topics"] = new JsonArray(FactTopics(facts).Select(topic => PresentTopic(topic, facts))
            .Where(topic => ApprovedMinutesTemplate.A(ApprovedMinutesTemplate.A(topic, "groups")[0]!.AsObject(), "items").Count > 0).ToArray());
        data["decisions"] = RenderDecisions(facts);
        data["actions"] = RenderActions(facts);
        if (lead.Length == 0)
        {
            var subject = FactTopics(facts).Select(topic => Text(topic, "title"))
                .Where(value => value.Length > 0 && value != UnmergedTopic).Take(2).ToArray();
            if (subject.Length > 0)
                data["lead"] = $"本次讨论涉及{string.Join("、", subject)}，记录了 {ApprovedMinutesTemplate.A(data, "decisions").Count} 项结论和 {ApprovedMinutesTemplate.A(data, "actions").Count} 项后续行动。";
        }

        var originals = source.Lines.ToDictionary(line => line.Id, StringComparer.Ordinal);
        var chapters = FactTopics(facts).Where(topic => Text(topic, "title") != UnmergedTopic).Select(topic =>
        {
            var title = Text(topic, "title");
            var topicId = Text(topic, "id");
            var timing = ApprovedMinutesTemplate.A(topic, "refs").Select(node => originals[node!.GetValue<string>()])
                .Where(line => line.ReliableTiming && line.StartMs >= 0).Select(line => line.StartMs).Min();
            var notes = items.Where(item => Text(item, "topic_id") == topicId).Select(item => Text(item, "text")).Take(2);
            return (Timing: timing, Title: title, Text: string.Join(" ", notes));
        }).Where(chapter => chapter.Title.Length > 0 && chapter.Text.Length > 0).OrderBy(chapter => chapter.Timing ?? long.MaxValue);
        data["chapters"] = new JsonArray(chapters.Select(chapter => new JsonObject
        {
            ["title"] = chapter.Title, ["text"] = chapter.Text,
            ["at"] = chapter.Timing is { } offset ? ApprovedMinutesTemplate.FormatTime(offset) : ""
        }).ToArray());
        var original = Path.GetFileNameWithoutExtension(source.RecordingName);
        data["title"] = MeetingTitles.TitleFromData(data, original, source.RecordingName) ?? original;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var quotes = items.OrderBy(item => Text(item, "kind") == "decision" ? 0 : 1)
            .SelectMany(item => ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(item, "evidence"))
                .Select(evidence => (Evidence: evidence, Context: Text(item, "text"))));
        foreach (var (evidence, context) in quotes)
        {
            var reference = Text(evidence, "ref");
            var quote = Text(evidence, "quote");
            if (quote.Length > 160 || !seen.Add(reference) || !originals.TryGetValue(reference, out var line)) continue;
            var speaker = speakers.Display(line);
            if (!ApprovedMinutesTemplate.IsSourceQuote(source, speakers, speaker, quote)) continue;
            ApprovedMinutesTemplate.A(data, "quotes").Add(new JsonObject { ["text"] = quote, ["speaker"] = speaker, ["why"] = context });
            if (ApprovedMinutesTemplate.A(data, "quotes").Count == 3) break;
        }
        return data;
    }

    private static JsonArray RenderDecisions(JsonObject facts) => new(
        ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(facts, "items")).Where(item => Text(item, "kind") == "decision")
            .Select(item => new JsonObject
            {
                ["outcome"] = Text(item, "text"), ["problem"] = "", ["options"] = new JsonArray(), ["basis"] = ""
            }).ToArray());

    internal static string DescribeTask(JsonObject task)
    {
        var text = TaskAction(task);
        var owner = Text(task, "owner");
        var due = Text(ApprovedMinutesTemplate.O(task, "due"), "raw");
        if (owner.Length > 0) text += "；执行人：" + owner;
        if (due.Length > 0) text += "；期限：" + due;
        return text;
    }

    private static string TaskAction(JsonObject task)
    {
        return WithCondition(Text(task, "action"), Text(task, "condition"));
    }

    private static string WithCondition(string action, string? condition) =>
        string.IsNullOrEmpty(condition) ? action : action.TrimEnd('。', ';', '；') + "；条件：" + condition;

    internal static string PresentAction(string action, string assignment, string? condition) =>
        (assignment == "requested" ? "待落实 · " : "") + WithCondition(action, condition);

    private static JsonArray RenderActions(JsonObject facts) => new(
        ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(facts, "tasks"))
            .Select(task => new JsonObject
            {
                ["task"] = PresentAction(Text(task, "action"), Text(task, "assignment"), Text(task, "condition")),
                ["owner"] = Text(task, "owner"),
                ["due"] = Text(ApprovedMinutesTemplate.O(task, "due"), "raw")
            }).ToArray());

    internal static MinutesArtifact KeepUnchangedEvidence(MinutesArtifact before, MinutesArtifact edited)
    {
        var data = ApprovedMinutesTemplate.ParseData(edited.DataJson);
        var decisions = ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(data, "decisions"))
            .Select(row => Text(row, "outcome")).ToHashSet(StringComparer.Ordinal);
        var actions = ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(data, "actions"))
            .Select(row => (Text(row, "task"), Text(row, "owner"), Text(row, "due"))).ToHashSet();
        var evidence = before.Auxiliary;
        return edited with
        {
            IsProvisional = before.IsProvisional,
            Auxiliary = edited.Auxiliary with
            {
                DecisionEvidence = evidence.DecisionEvidence?.Where(point => decisions.Contains(point.Text)).ToArray(),
                ActionEvidence = evidence.ActionEvidence?.Where(action => actions.Contains((
                    PresentAction(action.Action, action.Assignment, action.Condition), action.Owner ?? "", action.DueRaw ?? ""))).ToArray()
            }
        };
    }

    private static IEnumerable<JsonObject> FactTopics(JsonObject facts) => ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(facts, "topics"));
    private static JsonObject PresentTopic(JsonObject topic, JsonObject facts) =>
        Topic(Text(topic, "title"), DiscussedItems(topic, facts));

    private static IEnumerable<JsonObject> DiscussedItems(JsonObject topic, JsonObject facts)
    {
        var id = Text(topic, "id");
        var tasks = ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(facts, "tasks"))
            .Where(task => Text(task, "topic_id") == id)
            .Select(task => (Action: Text(task, "action").TrimEnd('。', '.', '；'), Refs: EvidenceRefs(task))).ToArray();
        return ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(facts, "items"))
            .Where(item => Text(item, "topic_id") == id)
            .Where(item => Text(item, "kind") is not ("report" or "open")
                || !tasks.Any(task => task.Action.Length > 0 && Text(item, "text").TrimEnd('。', '.', '；') == task.Action
                    && EvidenceRefs(item).Any(task.Refs.Contains)))
            .Select(item => Item(Text(item, "kind") switch
            {
                "decision" => "决策", "proposal" => "提议", "risk" => "风险", "objection" => "异议", "commitment" => "承诺",
                "open" when Text(topic, "title") != UnmergedTopic => "未决", _ => ""
            }, Text(item, "text"))).DistinctBy(item => Text(item, "text"), StringComparer.Ordinal);
    }

    private static HashSet<string> EvidenceRefs(JsonObject item) =>
        ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(item, "evidence"))
            .Select(proof => Text(proof, "ref")).ToHashSet(StringComparer.Ordinal);

    private static JsonObject Topic(string title, IEnumerable<JsonObject> items) => new()
    {
        ["title"] = title,
        ["groups"] = new JsonArray(new JsonObject { ["title"] = "", ["items"] = new JsonArray(items.ToArray()) })
    };
    private static JsonObject Item(string label, string text) => new() { ["label"] = label, ["text"] = text };

    private static JsonObject EmptyData(string title, string lead) => new()
    {
        ["title"] = title, ["date"] = "", ["meta"] = "", ["lead"] = lead, ["board"] = EmptyBoard(),
        ["topics"] = new JsonArray(), ["flow"] = null, ["chapters"] = new JsonArray(), ["decisions"] = new JsonArray(),
        ["actions"] = new JsonArray(), ["quotes"] = new JsonArray()
    };
    private static JsonObject EmptyBoard() => new()
    {
        ["title"] = "", ["summary"] = new JsonArray(), ["cardsTitle"] = "", ["cards"] = new JsonArray(),
        ["tableTitle"] = "", ["columns"] = new JsonArray(), ["rows"] = new JsonArray()
    };
    private static string Text(JsonObject node, string key) => node[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
    private static string Summary(JsonObject data) => Text(data, "lead").Trim();
}
