using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MeetingAudioAgent.Core.Meetings;

internal sealed partial class MinutesSpeakerNames
{
    private sealed record Speaker(string Identity, string Name, string OriginalName, bool IsConfirmed);
    private const string ConfirmedIdentityNotice = "已人工确认发言人：";

    private readonly Dictionary<string, Speaker> speakers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> literalCodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> ambiguousNames = new(StringComparer.Ordinal);
    private readonly string? recordingTitle;

    private MinutesSpeakerNames() { }

    internal MinutesSpeakerNames(MeetingTranscript frozen, MeetingTranscript? current = null, bool confirmedOnly = false)
    {
        var labels = new MinutesSpeakerLabels(frozen.Lines);
        recordingTitle = Path.GetFileNameWithoutExtension(frozen.RecordingName);
        var latestLines = current?.Lines.ToDictionary(line => line.Id, StringComparer.Ordinal);
        foreach (var group in frozen.Lines.GroupBy(line => labels.Code(line)))
        {
            if (group.Key is not { } code) continue;
            var original = group.First();
            var latest = latestLines is null ? [] : group.Select(line => latestLines.GetValueOrDefault(line.Id)).ToArray();
            var named = Named(original) ? original : null;
            if (latest.FirstOrDefault() is { } first && Named(first)
                && latest.All(line => line is not null && line.SpeakerIdentity == first.SpeakerIdentity && line.Speaker == first.Speaker
                    && (first.SpeakerIdentity == original.SpeakerIdentity || line.Identity == "Manual")))
            {
                // A later assignment can name an old code only if every line of that code was confirmed together.
                named = first;
            }
            else if (latest.Any(line => line is { Identity: "Manual" } && line.SpeakerIdentity != original.SpeakerIdentity))
                named = null;
            if (named is null) continue;
            IEnumerable<MeetingLine?> matchingLines = latestLines is null ? group : latest;
            var confirmed = matchingLines.All(line => line is { Identity: "Manual" }
                && line.SpeakerIdentity == named.SpeakerIdentity && line.Speaker == named.Speaker);
            if (confirmedOnly && !confirmed) continue;
            speakers.Add(code, new(named.SpeakerIdentity!, named.Speaker, original.Speaker, confirmed));
        }
        MarkAmbiguousNames();

        // A literal code such as an internal signal name may also appear in the source.
        foreach (var line in frozen.Lines)
            foreach (Match token in CodeTokens().Matches(line.Text))
                literalCodes.Add(token.Value);
    }

    private static bool Named(MeetingLine line) => line.SpeakerIdentity?.StartsWith("person:", StringComparison.Ordinal) == true
        && !string.IsNullOrWhiteSpace(line.Speaker) && line.Speaker != "未知说话人"
        && !IsFragmentLabel(line.Speaker);

    internal static MinutesSpeakerNames ForSharedSources(IEnumerable<MinutesSpeakerNames?> sources)
    {
        var all = sources.ToArray();
        var result = new MinutesSpeakerNames();
        foreach (var names in all.OfType<MinutesSpeakerNames>()) result.literalCodes.UnionWith(names.literalCodes);
        if (all.Length == 0 || all.Any(names => names is null)) return result;
        foreach (var (code, speaker) in all[0]!.speakers)
        {
            if (!all.All(names => names!.speakers.TryGetValue(code, out var item)
                && item.Identity == speaker.Identity && item.Name == speaker.Name)) continue;
            result.speakers.Add(code, speaker with
            {
                IsConfirmed = all.All(names => names!.speakers[code].IsConfirmed),
                OriginalName = all.All(names => names!.speakers[code].OriginalName == speaker.OriginalName) ? speaker.OriginalName : ""
            });
        }
        result.MarkAmbiguousNames();
        return result;
    }

    private void MarkAmbiguousNames()
    {
        foreach (var group in speakers.Values.GroupBy(speaker => speaker.Name, StringComparer.Ordinal))
            if (group.Select(speaker => speaker.Identity).Distinct(StringComparer.Ordinal).Skip(1).Any()) ambiguousNames.Add(group.Key);
    }

    private string DisplayName(string code, Speaker speaker) => ambiguousNames.Contains(speaker.Name)
        ? $"{speaker.Name}（{code.ToUpperInvariant()}）" : speaker.Name;

    internal string ResolveText(string text, bool attribution = false)
    {
        if (speakers.Count == 0) return text;
        if (ResolveIdentityNotice(text) is { } notice) return notice;
        if (attribution && ResolveNamedAttribution(text) is { } name) return name;
        StringBuilder? result = null;
        var copiedTo = 0;
        foreach (Match match in ActorMentions().Matches(text))
        {
            var code = match.Groups["code"];
            if (!code.Success || !speakers.TryGetValue(code.Value, out var speaker)) continue;
            var start = match.Index;
            if (start < copiedTo) continue;
            var end = start + match.Length;
            var explicitActor = match.Groups["role"].Success;
            if (start > copiedTo && end < text.Length && (text[start - 1], text[end]) is ('(', ')') or ('（', '）'))
            {
                // Collapse "姓名（S01）" to the name in a single pass, including a known old display name.
                foreach (var label in new[] { speaker.OriginalName, speaker.Name, "发言人", "说话人" })
                {
                    var opening = start - 1;
                    while (opening > copiedTo && char.IsWhiteSpace(text[opening - 1])) opening--;
                    var prefixStart = opening - label.Length;
                    if (label.Length == 0 || prefixStart < copiedTo
                        || !text.AsSpan(prefixStart, label.Length).SequenceEqual(label.AsSpan())) continue;
                    start = prefixStart;
                    end++;
                    explicitActor = true;
                    break;
                }
            }
            var suffixEnd = speaker.IsConfirmed ? UnconfirmedSuffixEnd(text, end, speaker) : end;
            if (suffixEnd > end)
            {
                end = suffixEnd;
                explicitActor = true;
            }
            if (!attribution && !explicitActor && literalCodes.Contains(code.Value)) continue;
            result ??= new StringBuilder(text.Length);
            result.Append(text.AsSpan(copiedTo, start - copiedTo)).Append(DisplayName(code.Value, speaker));
            copiedTo = end;
        }
        return result?.Append(text.AsSpan(copiedTo)).ToString() ?? text;
    }

    private string? ResolveNamedAttribution(string text)
    {
        var label = text.Trim();
        foreach (var (code, speaker) in speakers)
        {
            if (!ambiguousNames.Contains(speaker.Name) && (label == $"{speaker.Name}（{speaker.Name}，身份待确认）"
                || label == $"{speaker.Name}({speaker.Name}, 身份待确认)"))
                return speaker.IsConfirmed ? speaker.Name : speaker.Name + "（身份待确认）";
            if (!speaker.IsConfirmed) continue;
            if (IsFragmentLabel(speaker.OriginalName) && label.StartsWith(speaker.OriginalName, StringComparison.Ordinal)
                && UnconfirmedSuffixEnd(label, speaker.OriginalName.Length, speaker) == label.Length)
                return DisplayName(code, speaker);
            if (!ambiguousNames.Contains(speaker.Name) && label.Length > speaker.Name.Length
                && label.StartsWith(speaker.Name, StringComparison.Ordinal)
                && UnconfirmedSuffixEnd(label, speaker.Name.Length, speaker) == label.Length)
                return speaker.Name;
        }
        return null;
    }

    private static bool IsFragmentLabel(string name) =>
        name.StartsWith("片段", StringComparison.Ordinal) && name.Contains("说话人", StringComparison.Ordinal);

    private static int UnconfirmedSuffixEnd(string text, int start, Speaker speaker)
    {
        if (start >= text.Length) return start;
        var match = UnconfirmedSuffix().Match(text, start);
        if (!match.Success) return start;
        var fragment = match.Groups["fragment"].Value;
        if (fragment.Length > 0 && IsFragmentLabel(speaker.OriginalName)
            && fragment.Replace(" ", "", StringComparison.Ordinal).Replace("\t", "", StringComparison.Ordinal) != speaker.OriginalName)
            return start;
        return match.Index + match.Length;
    }

    private string? ResolveIdentityNotice(string text)
    {
        // A generated identity question can also mention other, still unconfirmed speakers.
        if (text.StartsWith(ConfirmedIdentityNotice, StringComparison.Ordinal)) return text;
        var match = UnconfirmedIdentityNotice().Match(text);
        if (!match.Success) return null;
        var confirmed = new List<string>();
        var pending = new List<string>();
        foreach (Match token in CodeTokens().Matches(match.Groups["codes"].Value))
        {
            if (speakers.TryGetValue(token.Value, out var speaker) && speaker.IsConfirmed)
                confirmed.Add(DisplayName(token.Value, speaker));
            else pending.Add(token.Value);
        }
        if (confirmed.Count == 0) return text;
        var suffix = text[match.Length..];
        const string attributionNotice = "任务责任人只能按发言身份键标注";
        var index = suffix.LastIndexOf(attributionNotice, StringComparison.Ordinal);
        if (index > 0 && suffix[index - 1] is '；' or ';'
            && suffix[(index + attributionNotice.Length)..].Trim('。', '.').Length == 0)
        {
            suffix = suffix[..index] + "未确认的责任人仍以发言人编号标注" + suffix[(index + attributionNotice.Length)..];
        }
        return ConfirmedIdentityNotice + string.Join("、", confirmed.Distinct(StringComparer.Ordinal))
            + (pending.Count > 0 ? $"，{string.Join("、", pending)}的姓名与身份均未确认" : "") + suffix;
    }

    internal bool MatchesQuote(MeetingTranscript source, MinutesSpeakerLabels labels, string name, string text) =>
        speakers.Any(pair => DisplayName(pair.Key, pair.Value) == name && ApprovedMinutesTemplate.IsSourceQuote(source, labels, pair.Key, text));

    internal string PresentText(string text) => MinutesIdentityText.OmitUnknownActors(ResolveText(MinutesIdentityText.Clean(text)), literalCodes);

    internal MinutesArtifact Apply(MinutesArtifact artifact)
    {
        var data = ApprovedMinutesTemplate.ParseData(artifact.DataJson);
        var auxiliary = artifact.Auxiliary;
        var title = PresentText(auxiliary.Title);
        if (title.Length == 0 && auxiliary.Title.Length > 0) title = recordingTitle ?? "";
        var summary = PresentText(auxiliary.Summary);
        var highlights = ResolvePoints(auxiliary.Highlights);
        var questions = ResolvePoints(auxiliary.Questions);
        var changed = ResolveFields(data, false);
        if (changed)
        {
            if (ApprovedMinutesTemplate.S(data, "title").Length == 0 && title.Length > 0) data["title"] = title;
            PruneEmptyStatements(data);
        }
        var resolvedData = changed ? data.ToJsonString(ApprovedMinutesTemplate.JsonOptions) : artifact.DataJson;
        return artifact with
        {
            DataJson = resolvedData,
            Html = resolvedData == artifact.DataJson ? artifact.Html : ApprovedMinutesTemplate.RenderHtml(resolvedData),
            PlainText = resolvedData == artifact.DataJson ? artifact.PlainText : ApprovedMinutesTemplate.RenderPlainText(resolvedData),
            Auxiliary = auxiliary with
            {
                Title = title, Summary = summary, Highlights = highlights, Questions = questions,
                DecisionEvidence = auxiliary.DecisionEvidence is { } decisions ? ResolvePoints(decisions) : null,
                ActionEvidence = auxiliary.ActionEvidence?.Select(action => action with
                {
                    Action = PresentText(action.Action),
                    Owner = ResolveRole(action.Owner),
                    RequestedFrom = ResolveRole(action.RequestedFrom),
                    Recipient = ResolveRole(action.Recipient),
                    Condition = action.Condition is null ? null : NonEmpty(PresentText(action.Condition))
                }).Where(action => !string.IsNullOrWhiteSpace(action.Action)).ToArray()
            }
        };
    }

    private string? ResolveRole(string? role)
    {
        if (role is null) return null;
        var resolved = ResolveText(role, attribution: true);
        return MinutesIdentityText.IsUnknownRole(resolved) ? null : NonEmpty(resolved);
    }

    private static string? NonEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private EvidencePoint[] ResolvePoints(IReadOnlyList<EvidencePoint> points) =>
        points.Select(point => point with { Text = PresentText(point.Text) }).Where(point => !string.IsNullOrWhiteSpace(point.Text)).ToArray();

    private static void PruneEmptyStatements(JsonObject data)
    {
        void RemoveEmpty(JsonObject parent, string arrayName, string key)
        {
            var entries = ApprovedMinutesTemplate.A(parent, arrayName);
            foreach (var item in ApprovedMinutesTemplate.Objects(entries).ToArray())
                if (string.IsNullOrWhiteSpace(ApprovedMinutesTemplate.S(item, key))) entries.Remove(item);
        }

        var topics = ApprovedMinutesTemplate.A(data, "topics");
        foreach (var topic in ApprovedMinutesTemplate.Objects(topics).ToArray())
        {
            var groups = ApprovedMinutesTemplate.A(topic, "groups");
            foreach (var group in ApprovedMinutesTemplate.Objects(groups).ToArray())
            {
                RemoveEmpty(group, "items", "text");
                if (ApprovedMinutesTemplate.A(group, "items").Count == 0) groups.Remove(group);
            }
            if (groups.Count == 0) topics.Remove(topic);
            else if (string.IsNullOrWhiteSpace(ApprovedMinutesTemplate.S(topic, "title"))) topic["title"] = "相关讨论";
        }
        RemoveEmpty(data, "chapters", "text");
        foreach (var chapter in ApprovedMinutesTemplate.Objects(ApprovedMinutesTemplate.A(data, "chapters")))
            if (string.IsNullOrWhiteSpace(ApprovedMinutesTemplate.S(chapter, "title"))) chapter["title"] = "相关讨论";
        RemoveEmpty(data, "actions", "task");
        RemoveEmpty(data, "decisions", "outcome");
    }

    private bool ResolveFields(JsonNode? node, bool insideQuotes)
    {
        var changed = false;
        if (node is JsonObject obj)
        {
            foreach (var (key, value) in obj.ToArray())
            {
                if (key is "date" or "meta" or "at" || insideQuotes && key == "text") continue;
                if (value is JsonValue leaf && leaf.TryGetValue<string>(out var text))
                {
                    var rewritten = key is "speaker" or "owner" ? ResolveRole(text) ?? "" : PresentText(text);
                    if (rewritten == text) continue;
                    obj[key] = rewritten;
                    changed = true;
                }
                else changed |= ResolveFields(value, insideQuotes || key == "quotes");
            }
        }
        else if (node is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                if (array[i] is JsonValue leaf && leaf.TryGetValue<string>(out var text))
                {
                    var rewritten = PresentText(text);
                    if (rewritten == text) continue;
                    array[i] = rewritten;
                    changed = true;
                }
                else changed |= ResolveFields(array[i], insideQuotes);
            }
        }
        return changed;
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9_])S[0-9]{2,}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeTokens();

    [GeneratedRegex(@"\G[ \t]*(?:(?:发言人|说话人)[ \t]*)?[（(][ \t]*(?:(?<fragment>片段[ \t]*[0-9]+[ \t]*说话人[ \t]*[0-9]+)[ \t]*[，,；;][ \t]*)?身份(?:待确认|未确认|尚未确认)[ \t]*[）)]",
        RegexOptions.CultureInvariant)]
    private static partial Regex UnconfirmedSuffix();

    [GeneratedRegex(@"^(?<codes>S[0-9]{2,}(?:[ \t]*[、，,][ \t]*S[0-9]{2,})*)[ \t]*的姓名与身份均未确认(?=[，,；;。.]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnconfirmedIdentityNotice();

    [GeneratedRegex("「[^」]*」|『[^』]*』|“[^”]*”|\"[^\"\\r\\n]*\"|(?<![A-Za-z0-9_])(?:(?<role>发言人|说话人)[ \\t]*)?(?<code>S[0-9]{2,})(?![A-Za-z0-9_])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ActorMentions();
}
