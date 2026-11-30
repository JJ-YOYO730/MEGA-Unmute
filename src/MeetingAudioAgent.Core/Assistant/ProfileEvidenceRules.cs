using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Core.Assistant;

internal static partial class ProfileEvidenceRules
{
    internal static IEnumerable<ProfileEntry> FromMinutes(ProfileIdentity self, IEnumerable<ProfileMinutes> meetings)
    {
        foreach (var meeting in meetings)
        foreach (var action in meeting.Actions)
        {
            if (action.Assignment != "assigned" || !IsPerson(action.OwnerIdentity, self.PersonId)
                || string.IsNullOrWhiteSpace(action.Action) || action.LineIds.Count == 0) continue;
            var anchor = meeting.MeetingId.ToString("N") + ":" + string.Join(',', action.LineIds.Order(StringComparer.Ordinal));
            var text = action.Action.Trim();
            var section = ProjectCue().IsMatch(text) ? ProfileSection.Project : ProfileSection.Work;
            yield return Entry(StateKey("minutes", text), section, ProfileEntryStatus.RecordedAction, text,
                new(ProfileEvidenceType.Minutes, meeting.Title, text, meeting.StartsUtc, meeting.MeetingId) { Anchor = "minutes:" + anchor });
        }
    }

    internal static IEnumerable<ProfileEntry> FromTranscript(ProfileIdentity self, IEnumerable<ProfileTranscript> meetings)
    {
        var distinctNames = self.People.GroupBy(person => CanonicalName(person.Value), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).ToDictionary(group => group.First().Key, group => group.Key);
        var hasUniqueName = distinctNames.TryGetValue(self.PersonId, out var ownName);
        foreach (var meeting in meetings)
        foreach (var turn in meeting.Lines)
        {
            if (turn.RecordingId != meeting.MeetingId || turn.IsOverlapping || turn.IdentitySource != IdentitySource.Manual
                || turn.ManualPersonId is not { } speaker || string.IsNullOrWhiteSpace(turn.DisplayText)) continue;
            var text = Text(turn.DisplayText);
            if (ContextHazard().IsMatch(text) || text.Contains('?')) continue;
            var reliability = turn.TimingWarning is null && turn.StartMs is >= 0 && turn.EndMs > turn.StartMs;
            var at = reliability ? AsUtc(meeting.StartsUtc, turn.StartMs) : null;
            var source = new ProfileEvidence(ProfileEvidenceType.Transcript, meeting.Title, turn.DisplayText, at ?? meeting.StartsUtc,
                meeting.MeetingId, turn.Id, reliability ? turn.StartMs : null, reliability ? turn.EndMs : null)
                { Anchor = "transcript:" + meeting.MeetingId.ToString("N") + ":" + turn.Id.ToString("N") };

            var subject = speaker == self.PersonId ? FirstPerson().Match(text)
                : hasUniqueName && NamedSubject(text, ownName!) is { } remainder ? FirstPerson().Match("我" + remainder) : Match.Empty;
            if (subject.Success)
            {
                var clause = subject.Groups["clause"].Value.Trim();
                var ownership = Ownership().Match(clause);
                if (ownership.Success && ownership.Groups["work"].Value is { Length: >= 3 and <= 120 } work
                    && !UnclearOwnership().IsMatch(work) && !Collaboration().IsMatch(clause))
                {
                    var section = ProjectCue().IsMatch(work) ? ProfileSection.Project : ProfileSection.Work;
                    var display = ownership.Groups["verb"].Value.Trim() + " " + work;
                    yield return Entry(StateKey(section.ToString(), display), section, ProfileEntryStatus.Statement, display, source);
                }

                var routine = Routine().Match(clause);
                if (at.HasValue && routine.Success && routine.Groups["habit"].Value is { Length: >= 4 and <= 120 } habit
                    && !UnclearOwnership().IsMatch(habit))
                {
                    var frequency = routine.Groups["frequency"].Value;
                    var display = frequency.StartsWith('每') ? frequency + habit : "通常" + habit;
                    yield return Entry(StateKey("habit", display), ProfileSection.Habit, ProfileEntryStatus.Statement, display, source);
                }
            }

            var firstPerson = FirstPerson().Match(text);
            if (!firstPerson.Success) continue;
            var relationText = firstPerson.Groups["clause"].Value.Trim();
            var relation = Collaboration().Match(relationText);
            if (!relation.Success) continue;
            var otherName = CanonicalName(relation.Groups["person"].Value);
            var other = distinctNames.SingleOrDefault(person => string.Equals(person.Value, otherName, StringComparison.OrdinalIgnoreCase));
            if (other.Key == Guid.Empty || other.Key == speaker || speaker != self.PersonId && other.Key != self.PersonId
                || !self.People.ContainsKey(speaker)) continue;
            var collaborator = speaker == self.PersonId ? other.Key : speaker;
            var details = relation.Groups["work"].Value.Trim();
            if (UnclearOwnership().IsMatch(details)) continue;
            var label = "与" + self.People[collaborator] + "协作" + (details.Length > 0 ? " · " + details : "");
            yield return Entry(StateKey("collaboration", collaborator.ToString("N")), ProfileSection.Collaboration, ProfileEntryStatus.Statement, label, source);
        }
    }

    internal static IEnumerable<ProfileEntry> FromCalendar(IEnumerable<ProfileCalendarEvent> schedules) => schedules.Select(eventInfo =>
        Entry(StateKey("calendar", eventInfo.Id), ProfileSection.Schedule, ProfileEntryStatus.Planned, eventInfo.Title,
            new(ProfileEvidenceType.Calendar, eventInfo.Source, eventInfo.Title, eventInfo.StartsUtc, AllDay: eventInfo.AllDay)
                { Anchor = "calendar:" + eventInfo.Id }));

    internal static IReadOnlyList<ProfileEntry> Reconcile(IEnumerable<ProfileEntry> entries, ProfileState state, string timeZoneId)
    {
        var corrections = state.Corrections.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var deletedAnchors = corrections.Values.Where(item => item.Text is null).SelectMany(item => item.Anchors).ToHashSet(StringComparer.Ordinal);
        var result = new List<ProfileEntry>();
        var applied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in entries.GroupBy(item => item.Id, StringComparer.Ordinal))
        {
            var latest = group.OrderByDescending(item => SortTime(item.Evidence[0])).First();
            var evidence = group.SelectMany(item => item.Evidence).DistinctBy(item => item.Anchor)
                .OrderByDescending(SortTime).ToArray();
            if (evidence.Any(item => deletedAnchors.Contains(AnchorFor(latest.Section, item)))) continue;
            if (latest.Section == ProfileSection.Habit && (evidence.Select(item => item.MeetingId).Distinct().Count() < 2
                || evidence.Select(item => MeetingTime.GetDay(item.TimeUtc, timeZoneId)).Where(day => day.HasValue).Distinct().Count() < 2)) continue;
            if (!corrections.TryGetValue(group.Key, out var correction))
                correction = corrections.Values.Where(item => item.Text is not null && evidence.Any(source =>
                    item.Anchors.Contains(AnchorFor(latest.Section, source), StringComparer.Ordinal))).MaxBy(item => item.UpdatedUtc);
            if (correction is null)
            {
                result.Add(latest with { Evidence = evidence });
                continue;
            }
            if (correction.Text is not null)
            {
                applied.Add(correction.Id);
                result.Add(latest with { Text = correction.Text, Evidence = [ManualEvidence(correction, "我的修正"), .. evidence], UserEdited = true });
            }
        }
        if (state.Sources.HasFlag(ProfileSources.Manual))
            result.AddRange(corrections.Values.Where(item => item.Section != ProfileSection.Schedule && item.Text is not null && !applied.Contains(item.Id))
                .Select(item => new ProfileEntry(item.Id, item.Section, ProfileEntryStatus.UserProvided, item.Text!,
                    [ManualEvidence(item, item.Id.StartsWith("manual:", StringComparison.Ordinal) ? "我的补充" : "我的修正")], true)));
        return result.OrderBy(row => row.Section).ThenByDescending(row => row.UserEdited)
            .ThenByDescending(row => row.Evidence.Max(SortTime)).ThenBy(row => row.Text, StringComparer.CurrentCulture).ToArray();
    }

    private static DateTimeOffset? SortTime(ProfileEvidence evidence) => evidence.TimeUtc ?? (evidence.AllDay is { } day
        ? new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)) : null);
    private static ProfileEvidence ManualEvidence(ProfileCorrection change, string source) =>
        new(ProfileEvidenceType.Manual, source, change.Text!, change.UpdatedUtc);
    internal static string AnchorFor(ProfileSection section, ProfileEvidence evidence) => section + ":" + evidence.Anchor;

    private static ProfileEntry Entry(string id, ProfileSection section, ProfileEntryStatus status, string text, ProfileEvidence evidence) =>
        new(id, section, status, text, [evidence]);

    private static string StateKey(string kind, string value) => kind + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        Whitespace().Replace(Text(value), "").ToUpperInvariant())));

    private static bool IsPerson(string? identity, Guid id) => identity?.StartsWith("person:", StringComparison.Ordinal) == true
        && Guid.TryParse(identity.AsSpan("person:".Length), out var value) && value == id;

    private static string Text(string value) => value.Trim().Normalize(NormalizationForm.FormKC);
    private static string CanonicalName(string value) => Whitespace().Replace(Text(value), " ");
    private static string? NamedSubject(string text, string name)
    {
        if (!text.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return null;
        var remainder = text[name.Length..].TrimStart(' ', '\t');
        return Ownership().IsMatch(remainder) || Routine().IsMatch(remainder) ? remainder : null;
    }

    private static DateTimeOffset? AsUtc(DateTimeOffset? startUtc, long? startMs)
    {
        if (startUtc is null || startMs is null) return null;
        try { return startUtc.Value.AddMilliseconds(startMs.Value).ToUniversalTime(); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)] private static partial Regex Whitespace();
    [GeneratedRegex(@"假设|假如|如果|或许|也许|可能|据说|听说|举例|转述|引用|替他|替她|[“”「」『』""<>]", RegexOptions.CultureInvariant)]
    private static partial Regex ContextHazard();
    [GeneratedRegex(@"^(?:对|是的|好|好的|嗯)?[,\s]*我(?!们|的|觉得|认为|建议|看|知道|发现|希望|想|同事|朋友)(?<clause>[^,。.!?;:、\r\n]+)", RegexOptions.CultureInvariant)]
    private static partial Regex FirstPerson();
    [GeneratedRegex(@"^\s*(?<verb>(?:目前|当前|主要|现在)?(?:正在|在)?(?:负责|跟进|牵头|推进)|(?:已|已经)(?:完成|提交|交付|发布|解决))\s*(?<work>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex Ownership();
    [GeneratedRegex(@"(?:项目|课题|计划|专项|版本|平台)", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectCue();
    [GeneratedRegex(@"^\s*(?<frequency>通常|一般|习惯于|习惯|常常|经常|往往|每次|每天|每周[一二三四五六日天]?|每月)\s*(?<habit>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex Routine();
    [GeneratedRegex(@"^\s*(?:负责\s*)?(?:[与和跟]\s*(?<person>.+?)\s*(?:一起|共同)?(?:对接|协作|合作|配合|开发|跟进|推进|联调|评审)\s*(?<work>.*)|对接\s*(?<person>[^\s]+)\s*(?<work>.*))$", RegexOptions.CultureInvariant)]
    private static partial Regex Collaboration();
    [GeneratedRegex(@"^(?:这(?:个|些|件)|那(?:个|些|件)|它|他|她|大家|别人|相关事项|别人的)|不是|不负责|不再|不(?:会|用|需要|做|跟)|没(?:有|完成)|未(?:完成|提交)|以外|代替|接下来|计划要|打算|暂定|(?:吗|么)$", RegexOptions.CultureInvariant)]
    private static partial Regex UnclearOwnership();
}
