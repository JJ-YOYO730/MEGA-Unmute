using System.Text;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

public sealed record PersonalFocusItem(string Label, string Text, string? LineId, string? Due = null);

public sealed partial class PersonalMinutesFocus
{
    private readonly Guid? personId;
    private readonly ProfileSources sources;
    private readonly string[] topics;

    private PersonalMinutesFocus(Guid? personId, ProfileSources sources, string[] topics) =>
        (this.personId, this.sources, this.topics) = (personId, sources, topics);

    public static PersonalMinutesFocus Empty { get; } = new(null, ProfileSources.None, []);

    internal static PersonalMinutesFocus FromProfile(ProfileOverview profile)
    {
        var allowed = profile.Sources & (ProfileSources.Minutes | ProfileSources.Transcript | ProfileSources.Manual);
        if (allowed == ProfileSources.None || profile.PersonId is not { } self) return Empty;
        var work = profile.Entries.Where(entry => entry.Section is ProfileSection.Work or ProfileSection.Project);
        var candidates = work.SelectMany(entry => TopicNames(entry.Text).Select(term => (Term: term, Entry: entry)));
        var terms = candidates.GroupBy(candidate => candidate.Term, StringComparer.OrdinalIgnoreCase)
            .Select(group => (Term: group.Key, Priority: WorkEvidencePriority(group.Select(candidate => candidate.Entry))))
            .Where(candidate => candidate.Priority > 0)
            .OrderByDescending(candidate => candidate.Priority).ThenByDescending(candidate => candidate.Term.Length)
            .Select(candidate => candidate.Term).Take(32).ToArray();
        return new(self, allowed, terms);
    }

    public bool MatchesWork(string value)
    {
        if (topics.Length == 0 || string.IsNullOrWhiteSpace(value)) return false;
        var text = Normalize(value);
        return topics.Any(topic => ContainsTopic(text, topic));
    }

    public bool OwnsAction(MeetingActionEvidence action) => personId is { } self && sources.HasFlag(ProfileSources.Minutes)
        && action.Assignment == "assigned" && IsPerson(action.OwnerIdentity, self);

    public IReadOnlyList<PersonalFocusItem> ForMeeting(MeetingDetail detail)
    {
        if (personId is not { } self || detail.CurrentVersion is not { } version
            || version.Artifact.IsProvisional || version.InputVersion != detail.Source.InputVersion
            || version.SourceSpeakerExclusionVersion != detail.Source.SpeakerExclusionVersion) return [];
        var lines = detail.Source.Lines.ToDictionary(line => line.Id, StringComparer.Ordinal);
        var items = new List<PersonalFocusItem>();
        var auxiliary = version.Artifact.Auxiliary;
        if (sources.HasFlag(ProfileSources.Minutes))
        {
            foreach (var action in auxiliary.ActionEvidence ?? [])
                if (OwnsAction(action) && HasEvidence(action.LineIds))
                    Add("我负责", action.Action, action.LineIds[0], action.DueRaw);
        }

        var points = (auxiliary.DecisionEvidence ?? []).Concat(auxiliary.Highlights)
            .Where(point => HasEvidence(point.LineIds)).ToArray();
        if (sources.HasFlag(ProfileSources.Transcript))
        {
            foreach (var point in points)
            {
                var ownLine = point.LineIds.Select(id => lines[id]).FirstOrDefault(line => MinutesSpeakerLabels.IsConfirmed(line)
                    && IsPerson(line.SpeakerIdentity, self) && line.RecognitionWarning is null && line.Text.Trim().Length >= 6);
                if (ownLine is not null) Add("我参与的讨论", point.Text, ownLine.Id);
            }
        }

        foreach (var point in points.Where(point => MatchesWork(point.Text)))
            Add("职责相关", point.Text, point.LineIds[0]);
        foreach (var action in (auxiliary.ActionEvidence ?? []).Where(action => HasEvidence(action.LineIds) && MatchesWork(action.Action)))
            Add("职责相关", action.Action, action.LineIds[0], action.DueRaw);
        return items.DistinctBy(item => Normalize(item.Text), StringComparer.OrdinalIgnoreCase).Take(3).ToArray();

        bool HasEvidence(IReadOnlyList<string> ids) => ids.Count > 0 && ids.All(lines.ContainsKey);
        void Add(string label, string text, string? lineId, string? due = null)
        {
            var clean = MinutesIdentityText.Clean(text).Trim();
            if (clean.Length > 0) items.Add(new(label, clean, lineId, due));
        }
    }

    private static int WorkEvidencePriority(IEnumerable<ProfileEntry> candidates)
    {
        var entries = candidates.ToArray();
        if (entries.Any(entry => entry.UserEdited || entry.Status == ProfileEntryStatus.UserProvided)) return 3;
        if (entries.Any(entry => entry.Status == ProfileEntryStatus.Statement)) return 2;
        // A project recurring in confirmed assignments is relevant without turning a single action into a permanent role.
        return entries.SelectMany(entry => entry.Evidence)
            .Where(evidence => evidence.Type == ProfileEvidenceType.Minutes && evidence.MeetingId.HasValue)
            .Select(evidence => evidence.MeetingId).Distinct().Take(2).Count() == 2 ? 1 : 0;
    }

    private static IEnumerable<string> TopicNames(string value)
    {
        foreach (var part in Clauses().Split(Normalize(value)))
        {
            var subject = WorkPrefix().Replace(part.Trim(), "").Trim();
            var topic = WorkSuffix().Replace(subject, "").Trim();
            if (topic.Length is >= 4 and <= 45 && !GenericTopic().IsMatch(topic)) yield return topic;
            foreach (Match name in ProjectIdentifiers().Matches(subject)) yield return name.Value;
        }
    }

    private static bool ContainsTopic(string text, string topic)
    {
        for (var offset = 0; offset <= text.Length - topic.Length;)
        {
            var index = text.IndexOf(topic, offset, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;
            var end = index + topic.Length;
            if ((index == 0 || !char.IsAsciiLetterOrDigit(topic[0]) || !char.IsAsciiLetterOrDigit(text[index - 1]))
                && (end == text.Length || !char.IsAsciiLetterOrDigit(topic[^1]) || !char.IsAsciiLetterOrDigit(text[end]))) return true;
            offset = index + 1;
        }
        return false;
    }

    private static bool IsPerson(string? identity, Guid id) => identity?.StartsWith("person:", StringComparison.Ordinal) == true
        && Guid.TryParse(identity.AsSpan("person:".Length), out var value) && value == id;

    private static string Normalize(string value) => Whitespace().Replace(value.Trim().Normalize(NormalizationForm.FormKC), " ");

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)] private static partial Regex Whitespace();
    [GeneratedRegex(@"[,、。;:/|]", RegexOptions.CultureInvariant)] private static partial Regex Clauses();
    [GeneratedRegex(@"^(?:我|本人)?(?:目前|当前|主要|现在)?(?:正在|在)?(?:负责|跟进|牵头|推进|对接|参与|维护|提交|交付|处理|完成)\s*", RegexOptions.CultureInvariant)]
    private static partial Regex WorkPrefix();
    [GeneratedRegex(@"(?:评审|跟进|更新|确认|核对|对齐|交付|输出|工作|项目)$", RegexOptions.CultureInvariant)] private static partial Regex WorkSuffix();
    [GeneratedRegex(@"^(?:相关.+|日常.+|会议纪要|会议总结|问题跟踪|项目进展|需求评审|详细设计|功能安全|测试验证|方案评审)$", RegexOptions.CultureInvariant)]
    private static partial Regex GenericTopic();
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:(?=[A-Za-z0-9._-]*[0-9])[A-Za-z][A-Za-z0-9._-]{2,}|[A-Z]{3,}|[A-Z]{2,}\s+[a-z]{3,})(?![A-Za-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectIdentifiers();
}
