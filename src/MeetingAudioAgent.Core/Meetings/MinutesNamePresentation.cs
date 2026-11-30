using System.Text.Json.Nodes;
using MeetingAudioAgent.Core.Contracts;

namespace MeetingAudioAgent.Core.Meetings;

internal static class MinutesNamePresentation
{
    private sealed record ActionText(string Task, string Owner, string Due);
    private sealed record LinkedAction(MeetingActionEvidence Source, MeetingActionEvidence Display,
        IReadOnlyList<PersonNameLink> TaskLinks, IReadOnlyList<PersonNameLink> OwnerLinks);

    internal static MinutesVersion Apply(MinutesVersion version, MeetingTranscript current, MeetingTranscript? frozen,
        MeetingPersonNames names)
    {
        var artifact = version.Artifact;
        var data = ApprovedMinutesTemplate.ParseData(artifact.DataJson);
        var original = MinutesSourceEvidence.OriginalSource(current, version, frozen);
        var originalLines = original?.Lines.ToDictionary(line => line.Id, StringComparer.Ordinal);
        var evidence = originalLines is null ? new Dictionary<string, MeetingLine>() : current.Lines
            .Where(line => originalLines.TryGetValue(line.Id, out var old) && MinutesSourceEvidence.IsCurrentQuote(old, line))
            .ToDictionary(line => line.Id, StringComparer.Ordinal);
        var actions = artifact.Auxiliary.ActionEvidence?.Select(action => ProjectAction(action, evidence, names)).ToArray();
        var actionByText = (actions ?? []).ToLookup(action => Compare(action.Source));
        var links = new Dictionary<string, IReadOnlyList<PersonNameLink>>(StringComparer.Ordinal);
        VisitObject(data, "");

        if (links.Count == 0 && (actions is null || actions.All(action => action.Source == action.Display))) return version;
        var displayed = links.Count == 0 ? artifact.DataJson : data.ToJsonString();
        var auxiliary = artifact.Auxiliary;
        return version with
        {
            Artifact = artifact with
            {
                DataJson = displayed,
                Html = links.Count == 0 ? artifact.Html : ApprovedMinutesTemplate.RenderHtml(displayed),
                PlainText = links.Count == 0 ? artifact.PlainText : ApprovedMinutesTemplate.RenderPlainText(displayed),
                Auxiliary = auxiliary with
                {
                    Title = ApprovedMinutesTemplate.S(data, "title"),
                    Summary = names.PresentText(auxiliary.Summary).Text,
                    ActionEvidence = actions?.Select(action => action.Display).ToArray(),
                    DecisionEvidence = auxiliary.DecisionEvidence?.Select(ProjectPoint).ToArray(),
                    Highlights = auxiliary.Highlights.Select(ProjectPoint).ToArray(),
                    Questions = auxiliary.Questions.Select(ProjectPoint).ToArray()
                },
                NameLinks = links.Count == 0 ? null : links
            }
        };

        EvidencePoint ProjectPoint(EvidencePoint point) => point with { Text = names.PresentText(point.Text).Text };

        void VisitObject(JsonObject item, string path)
        {
            if (path.StartsWith("actions/", StringComparison.Ordinal) && item["owner"] is JsonValue
                && actionByText[new(ApprovedMinutesTemplate.S(item, "task"), ApprovedMinutesTemplate.S(item, "owner"),
                    ApprovedMinutesTemplate.S(item, "due"))].Take(2).ToArray() is [var linked])
            {
                var text = Compare(linked.Display);
                Write(item, "task", path + "task", new(text.Task, linked.TaskLinks));
                Write(item, "owner", path + "owner", new(text.Owner, linked.OwnerLinks));
                return;
            }

            foreach (var (field, child) in item.ToArray())
            {
                // Source quotations and metadata remain suitable for evidence playback and raw transcript jumps.
                if (field is "quotes" or "date" or "meta" or "at" or "due" or "label") continue;
                var location = path + field;
                if (child is JsonValue value && value.TryGetValue<string>(out var text))
                    Write(item, field, location, field == "owner" ? names.PresentRole(text) : names.PresentText(text));
                else Visit(child, location + "/");
            }
        }

        void Visit(JsonNode? node, string path)
        {
            if (node is JsonObject item) VisitObject(item, path);
            else if (node is JsonArray list)
                for (var index = 0; index < list.Count; index++)
                {
                    var location = path + index;
                    if (list[index] is JsonValue scalar && scalar.TryGetValue<string>(out var text))
                    {
                        var shown = names.PresentText(text);
                        if (shown.Links.Count == 0) continue;
                        links.Add(location, shown.Links);
                        list[index] = shown.Text;
                    }
                    else Visit(list[index], location + "/");
                }
        }

        void Write(JsonObject item, string field, string path, MeetingPersonNames.Presentation shown)
        {
            if (shown.Links.Count == 0) return;
            links.Add(path, shown.Links);
            item[field] = shown.Text;
        }
    }

    private static LinkedAction ProjectAction(MeetingActionEvidence action, IReadOnlyDictionary<string, MeetingLine> evidence,
        MeetingPersonNames names)
    {
        var witnesses = action.LineIds.Where(evidence.ContainsKey).Select(id => evidence[id].Text).ToArray();
        var verifiedOwner = names.ResolveRole(action.Owner, witnesses, NameRole.Owner);
        var verifiedRecipient = names.ResolveRole(action.Recipient, witnesses, NameRole.Recipient);
        var owner = Optional(action.Owner, text => names.PresentRole(text, action.OwnerIdentity, verifiedOwner?.Spoken));
        var recipient = Optional(action.Recipient, text => names.PresentRole(text, action.RecipientIdentity, verifiedRecipient?.Spoken));
        var requested = Optional(action.RequestedFrom, text => names.PresentRole(text));
        var title = names.PresentText(action.Action);
        var condition = Optional(action.Condition, names.PresentText);
        var display = action with
        {
            Action = title.Text,
            Owner = owner?.Text,
            RequestedFrom = requested?.Text,
            Recipient = recipient?.Text,
            Condition = condition?.Text,
            OwnerSourceSpelling = verifiedOwner?.Spoken != owner?.Text ? verifiedOwner?.Spoken : action.OwnerSourceSpelling,
            OwnerIdentity = action.OwnerIdentity ?? PersonIdentity(verifiedOwner),
            RecipientIdentity = action.RecipientIdentity ?? PersonIdentity(verifiedRecipient)
        };
        var task = Compare(display).Task;
        var prefix = action.Assignment == "requested" ? "待落实 · ".Length : 0;
        var taskLinks = title.Links.Select(link => link with { Start = link.Start + prefix });
        if (condition is { } extra)
            taskLinks = taskLinks.Concat(extra.Links.Select(link => link with { Start = link.Start + task.Length - extra.Text.Length }));
        return new(action, display, taskLinks.ToArray(), owner?.Links ?? []);
    }

    private static MeetingPersonNames.Presentation? Optional(string? text, Func<string, MeetingPersonNames.Presentation> project) =>
        text is null ? null : project(text);

    private static string? PersonIdentity(MeetingPersonNames.EvidencedName? match) =>
        match is null ? null : "person:" + match.Person.PersonId.ToString("N");

    private static ActionText Compare(MeetingActionEvidence action) => new(
        MinutesPresentation.PresentAction(action.Action, action.Assignment, action.Condition), action.Owner ?? "", action.DueRaw ?? "");
}
