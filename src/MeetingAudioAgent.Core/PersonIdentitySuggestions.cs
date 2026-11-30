using System.Text;
using System.Text.RegularExpressions;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core;

public enum IdentityClueKind { SelfIntroduction, AddressAndReply, ConfirmedInRecording, RelatedResponsibility, NameMention, ConfirmedAttendance, Conflict }

public sealed record IdentityClue(IdentityClueKind Kind, Guid RecordingId, string RecordingName, Guid UtteranceId,
    string Text, long? StartMs, long? EndMs);

public sealed record IdentityCandidate(Guid PersonId, string Name, bool CanSelect, IReadOnlyList<IdentityClue> Evidence);

public sealed record IdentityReview(Guid UtteranceId, IReadOnlyList<IdentityCandidate> Candidates, bool HasConflicts);

public sealed record IdentityHistorySession(Guid RecordingId, string RecordingName, IReadOnlyList<Utterance> ConfirmedLines);

/// <summary>Reviews transcript evidence without writing person assignments or consulting voice profiles.</summary>
public static partial class PersonIdentitySuggestions
{
    public static bool IsUnnamed(Utterance line) => line.PersonId is null && line.IdentitySource != IdentitySource.Manual
        && !line.IsLocked && !line.ExplicitlyClearedIdentity;

    public static IdentityReview Review(TranscriptDocument recording, Guid utteranceId, IReadOnlyDictionary<Guid, string> people,
        IReadOnlyList<IdentityHistorySession>? history = null)
    {
        var target = recording.Utterances.FirstOrDefault(line => line.Id == utteranceId);
        if (target is null || !IsUnnamed(target) || target.IsOverlapping || people.Count == 0) return new(utteranceId, [], false);

        var spelling = people.ToDictionary(person => person.Key, person => Normalize(person.Value));
        var sharedNames = spelling.GroupBy(person => person.Value, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).SelectMany(group => group).Select(person => person.Key).ToHashSet();
        var group = recording.Utterances.Where(line => line.Id == utteranceId || (line.ChunkId == target.ChunkId
            && !string.IsNullOrWhiteSpace(target.RawSpeakerId) && line.RawSpeakerId == target.RawSpeakerId)).ToArray();
        var unambiguous = group.Where(line => !line.IsOverlapping && !string.IsNullOrWhiteSpace(line.DisplayText)).ToArray();
        var groupIds = unambiguous.Select(line => line.Id).ToHashSet();
        var selectedRecording = recording.Recording;
        var evidence = people.Keys.ToDictionary(id => id, _ => new List<IdentityClue>());
        var direct = new HashSet<Guid>();
        var corrections = group.Where(line => line.IdentitySource == IdentitySource.Manual || line.IsLocked || line.ExplicitlyClearedIdentity).ToArray();
        var confirmed = corrections.Where(line => line.ManualPersonId.HasValue).Select(line => line.ManualPersonId!.Value).ToHashSet();
        var conflicts = corrections.Any(line => line.ManualPersonId is null) || confirmed.Count > 1;
        var callers = new Dictionary<Guid, HashSet<Guid>>();

        void Current(Guid person, IdentityClueKind kind, Utterance line)
        {
            if (evidence.TryGetValue(person, out var clues)) clues.Add(Clue(kind, selectedRecording.Id, selectedRecording.Name, line));
        }

        foreach (var line in unambiguous)
        {
            var body = Normalize(line.DisplayText);
            foreach (var mention in PersonNameMentions.Find(body, people))
            {
                var name = spelling[mention.PersonId];
                if (mention.IsExact && IsIntroduction(body, name))
                {
                    Current(mention.PersonId, IdentityClueKind.SelfIntroduction, line);
                    direct.Add(mention.PersonId);
                }
                else if (mention.IsExact && MatchesName(NegativeIntroduction().Match(body), name))
                    Current(mention.PersonId, IdentityClueKind.Conflict, line);
                else Current(mention.PersonId, IdentityClueKind.NameMention, line);
            }
        }

        var turns = recording.Utterances.Where(line => line.ChunkId == target.ChunkId && !string.IsNullOrWhiteSpace(line.DisplayText))
            .OrderBy(line => line.Index).ToArray();
        for (var index = 1; index < turns.Length; index++)
        {
            var address = turns[index - 1];
            var reply = turns[index];
            if (!groupIds.Contains(reply.Id) || groupIds.Contains(address.Id) || address.IsOverlapping
                || address.IdentitySource != IdentitySource.Manual || address.ManualPersonId is not { } caller
                || !IsImmediateReply(address, reply)) continue;

            var addressText = Normalize(address.DisplayText);
            if (IsReportedOrHypothetical(addressText)) continue;
            var addressed = spelling.Where(person => person.Key != caller && IsDirectAddress(addressText, person.Value)).ToArray();
            if (addressed.Length != 1 || PersonNameMentions.Find(addressText, people).Any(mention => mention.IsExact
                && mention.PersonId != addressed[0].Key)) continue;
            var personId = addressed[0].Key;
            Current(personId, IdentityClueKind.AddressAndReply, address);
            Current(personId, IdentityClueKind.AddressAndReply, reply);
            direct.Add(personId);
            if (!callers.TryGetValue(personId, out var distinctCallers)) callers[personId] = distinctCallers = [];
            distinctCallers.Add(caller);
        }

        foreach (var line in recording.Utterances.Where(line => !line.IsOverlapping && line.IdentitySource == IdentitySource.Manual
            && line.ManualPersonId.HasValue).DistinctBy(line => (line.ManualPersonId, groupIds.Contains(line.Id))))
            Current(line.ManualPersonId!.Value, groupIds.Contains(line.Id) ? IdentityClueKind.ConfirmedInRecording : IdentityClueKind.ConfirmedAttendance, line);

        var supportedByHistory = new HashSet<Guid>();
        if (history is { Count: > 0 })
        {
            var responsibilities = unambiguous.Select(line => (Line: line, Topic: ResponsibilityTopic(line.DisplayText)))
                .Where(item => item.Topic is not null).DistinctBy(item => item.Topic, StringComparer.OrdinalIgnoreCase).ToArray();
            if (responsibilities.Length > 0)
            {
                var previous = history.Where(session => session.RecordingId != selectedRecording.Id && session.RecordingId != Guid.Empty)
                    .SelectMany(session => session.ConfirmedLines.Where(line => line.RecordingId == session.RecordingId
                        && !line.IsOverlapping && line.IdentitySource == IdentitySource.Manual && line.ManualPersonId.HasValue)
                        .Select(line => (Session: session, Line: line, Topic: ResponsibilityTopic(line.DisplayText))))
                    .Where(item => item.Topic is not null).ToLookup(item => item.Topic, StringComparer.OrdinalIgnoreCase);
                foreach (var (line, topic) in responsibilities)
                {
                    var matches = previous[topic].DistinctBy(item => item.Line.ManualPersonId).ToArray();
                    if (matches.Length != 1 || matches[0].Line.ManualPersonId is not { } person || !evidence.TryGetValue(person, out var clues)) continue;
                    Current(person, IdentityClueKind.RelatedResponsibility, line);
                    var match = matches[0];
                    clues.Add(Clue(IdentityClueKind.RelatedResponsibility, match.Session.RecordingId, match.Session.RecordingName, match.Line));
                    supportedByHistory.Add(person);
                }
            }
        }

        conflicts |= direct.Count > 1 || direct.Any(person => confirmed.Count > 0 && !confirmed.Contains(person))
            || direct.Any(person => evidence[person].Any(clue => clue.Kind == IdentityClueKind.Conflict))
            || direct.Any(sharedNames.Contains) || direct.Count > 0 && supportedByHistory.Any(person => !direct.Contains(person));
        var candidates = evidence.Where(person => person.Value.Count > 0).Select(person =>
        {
            var clues = person.Value.DistinctBy(clue => (clue.Kind, clue.RecordingId, clue.UtteranceId)).ToArray();
            var intros = clues.Where(clue => clue.Kind == IdentityClueKind.SelfIntroduction).Select(clue => clue.UtteranceId).ToHashSet();
            var addressed = clues.Where(clue => clue.Kind == IdentityClueKind.AddressAndReply).ToArray();
            var independent = intros.Count > 0 && addressed.Count(clue => !intros.Contains(clue.UtteranceId)) >= 2
                || callers.GetValueOrDefault(person.Key)?.Count >= 2
                || clues.Any(clue => clue.Kind == IdentityClueKind.ConfirmedInRecording
                    && !intros.Contains(clue.UtteranceId) && addressed.All(address => address.UtteranceId != clue.UtteranceId))
                || supportedByHistory.Contains(person.Key);
            return new IdentityCandidate(person.Key, people[person.Key], !conflicts && !sharedNames.Contains(person.Key)
                && direct.Contains(person.Key) && independent, clues);
        }).OrderByDescending(candidate => candidate.CanSelect).ThenByDescending(candidate => candidate.Evidence.Any(clue =>
            clue.Kind is IdentityClueKind.SelfIntroduction or IdentityClueKind.AddressAndReply or IdentityClueKind.ConfirmedInRecording))
            .ThenByDescending(candidate => candidate.Evidence.Any(clue => clue.Kind == IdentityClueKind.RelatedResponsibility))
            .ThenBy(candidate => candidate.Name, StringComparer.CurrentCulture).ToArray();
        return new(utteranceId, candidates, conflicts);
    }

    private static IdentityClue Clue(IdentityClueKind kind, Guid recordingId, string name, Utterance line) =>
        new(kind, recordingId, name, line.Id, line.DisplayText, line.TimingWarning is null && line.StartMs >= 0 && line.EndMs > line.StartMs ? line.StartMs : null,
            line.TimingWarning is null && line.StartMs >= 0 && line.EndMs > line.StartMs ? line.EndMs : null);

    private static bool IsIntroduction(string text, string name) => !IsReportedOrHypothetical(text) && !text.Contains("我不是", StringComparison.Ordinal)
        && MatchesName(Introduction().Match(text), name) && !text.EndsWith('?');

    private static bool MatchesName(Match match, string name) => name.Length >= 2 && match.Success
        && string.Equals(match.Groups["name"].Value.Trim(), name, StringComparison.OrdinalIgnoreCase);

    private static bool IsDirectAddress(string text, string name)
    {
        if (name.Length < 2) return false;
        var match = Address().Match(text);
        return MatchesName(match, name) || MatchesName(PrefixAddress().Match(text), name);
    }

    private static bool IsImmediateReply(Utterance address, Utterance reply) => address.TimingWarning is null && reply.TimingWarning is null
        && address.StartMs is >= 0 && address.EndMs > address.StartMs && reply.EndMs > reply.StartMs
        && reply.StartMs >= address.EndMs && reply.StartMs - address.EndMs <= 8000
        && !IsReportedOrHypothetical(Normalize(reply.DisplayText)) && Reply().IsMatch(Normalize(reply.DisplayText));

    private static string? ResponsibilityTopic(string text)
    {
        text = Normalize(text);
        if (IsReportedOrHypothetical(text) || text.Contains('?')) return null;
        var clauses = text.Split([',', '。', ';', '!', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (clauses.Length == 0) return null;
        var firstBody = Introduction().IsMatch(text) || clauses[0] is "好的" or "收到" or "好" or "是我" ? 1 : 0;
        if (Introduction().IsMatch(text) && clauses[0] is "大家好" or "各位好" or "你好" or "您好") firstBody = 2;
        if (firstBody >= clauses.Length) return null;
        var topic = Responsibility().Match(clauses[firstBody]).Groups["topic"].Value.Trim();
        return topic.Length is >= 4 and <= 40 && !VagueTopic().IsMatch(topic) ? topic : null;
    }

    private static bool IsReportedOrHypothetical(string text) => ReportedOrHypothetical().IsMatch(text);
    private static string Normalize(string text) => text.Normalize(NormalizationForm.FormKC).Trim();

    [GeneratedRegex(@"^(?:(?:大家好|各位好|你好|您好)[,、:。!\s]*)?(?:我叫|我是|我的名字是|I am|I'm|my name is)\s*(?<name>[^,。.!?;:、\r\n]+)(?:[,。.!;:、]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Introduction();
    [GeneratedRegex(@"^(?:(?:不对|抱歉)[,、:。!\s]*)?我(?:其实|并)?不是\s*(?<name>[^,。.!?;:、\r\n]+)(?:[,。.!?;:、]|$)", RegexOptions.CultureInvariant)]
    private static partial Regex NegativeIntroduction();
    [GeneratedRegex(@"^(?<name>[^,。.!?;:、\r\n]+)[,、:]\s*(?:请|麻烦|能否|能不能|可以|你(?:来说|来讲|先讲|来汇报|来介绍|回答|补充|讲一下)|轮到你)", RegexOptions.CultureInvariant)]
    private static partial Regex Address();
    [GeneratedRegex(@"^(?:接下来请|有请|麻烦|请)\s*(?<name>[^,。.!?;:、\r\n]+?)[,、:\s]*(?:来(?:说|讲|回答|汇报|介绍|补充|确认|发言)|(?:说|讲|回答|汇报|介绍|补充|确认|发言)(?:一下|下|吧|[,。.!?;:、]|$))", RegexOptions.CultureInvariant)]
    private static partial Regex PrefixAddress();
    [GeneratedRegex(@"^(?:(?:好的|好|收到|可以|对|是的)[,\s]+)?(?:是我(?:[,。.!;]|$)|我(?:是|来|负责|补充|说|可以|确认|先|这边|这里|会))", RegexOptions.CultureInvariant)]
    private static partial Regex Reply();
    [GeneratedRegex(@"假设|假如|如果|假装|冒充|代替|替.{1,8}(?:回答|汇报|发言)|帮.{1,8}(?:回答|汇报|发言)|转述|引用|说过|跟我说|告诉我|[“”「」『』""<>]", RegexOptions.CultureInvariant)]
    private static partial Regex ReportedOrHypothetical();
    [GeneratedRegex(@"^(?:对|好的|是的|好|嗯)?[,\s]*我(?:当前|现在|目前|主要)?(?:在|是)?负责(?:的(?:项目|模块|工作)是)?\s*(?<topic>[^,。.!?;:、\r\n]+)(?:[,。.!;:、]|$)", RegexOptions.CultureInvariant)]
    private static partial Regex Responsibility();
    [GeneratedRegex(@"^(?:这|那|它|他|她|其他|其它|大家|相关|整个|后续|接下来)|(?:不是|以外|可能|暂时|还没|所有|就可以|我也|之类|什么|怎么样|有没有)|^(?:测试工作|开发工作|项目管理|会议纪要|研发工作|软件开发|日常工作|材料整理|进度跟踪|需求评审)$", RegexOptions.CultureInvariant)]
    private static partial Regex VagueTopic();
}
