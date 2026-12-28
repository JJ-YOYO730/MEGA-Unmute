using System.IO;
using System.Text;
using System.Text.Json;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.App.Views;

public partial class RecordingDetailView
{
    private Guid? _samplesFor;
    private readonly Dictionary<Guid, VoiceSampleInfo> _reviewSamples = [];

    private static HashSet<Guid> ReviewIds(JsonElement args, string key) =>
        args.GetProperty(key).EnumerateArray().Select(e => e.GetGuid()).ToHashSet();

    private async Task<object> AssignWebAsync(TranscriptDocument doc, JsonElement args)
    {
        var id = doc.Recording.Id;
        var person = args.GetProperty("personId").ValueKind == JsonValueKind.Null ? (Guid?)null : args.GetProperty("personId").GetGuid();
        var newName = args.GetProperty("newName").GetString()?.Trim();
        var locked = args.GetProperty("locked").GetBoolean();
        var expected = ReviewIds(args, "ids");
        var learn = ReviewIds(args, "learnIds");
        var seed = ReviewLine(doc, args.GetProperty("seed").GetGuid());
        var scope = args.GetProperty("scope").GetString() switch
        {
            "group" => TranscriptAssignmentScope.MeetingSpeaker,
            "one" when expected.Count == 1 && expected.Contains(seed.Id) => TranscriptAssignmentScope.SelectedLines,
            "manual" when expected.Count > 1 => TranscriptAssignmentScope.SelectedLines,
            _ => throw new InvalidOperationException("请重新选择发言。")
        };
        var seeds = scope == TranscriptAssignmentScope.MeetingSpeaker ? new HashSet<Guid> { seed.Id } : expected;
        var targets = TranscriptAssignmentTargets.Resolve(doc.Utterances, seeds, scope, person ?? Guid.Empty);
        if (expected.Count == 0 || targets.Warning is not null || !expected.SetEquals(targets.Ids) ||
            !learn.IsSubsetOf(expected) || doc.Utterances.Any(l => learn.Contains(l.Id) && LearningReason(l, doc) is not null))
            throw new InvalidOperationException(targets.Warning ?? "归属或学习范围有变化，请重新核对。");
        if (person is null)
        {
            if (string.IsNullOrWhiteSpace(newName) || newName.Length > 80)
                throw new InvalidOperationException("请填写人物姓名。");
            if ((await _vm.Voice.GetPersonsAsync()).Any(p => string.Equals(p.Name.Trim(), newName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("人物已存在，请直接选择此人。");
            person = (await _vm.Voice.CreatePersonAsync(newName)).Id;
        }
        var result = await _vm.Engine.ConfirmTranscriptReviewAsync(id, seeds, scope, expected, person,
            locked, learn, expectedLines: doc.Utterances);
        _reviewUndo = result.UndoToken is { } token ? (id, token) : null;
        _samplesFor = null;
        var message = $"已标记 {result.AssignedCount} 句" + (locked ? "并锁定。" : "。");
        if (learn.Count > 0)
        {
            message += $"新增 {result.SampleCount} 份声纹样本，复用 {result.ReusedCount} 份。";
            if (result.SkippedLearningCount > 0) message += $"{result.SkippedLearningCount} 句未学习。";
        }
        if (!string.IsNullOrWhiteSpace(result.VoiceWarning)) message += result.VoiceWarning;
        return new { message };
    }

    private async Task<object> ReadReviewSamplesAsync(TranscriptDocument doc)
    {
        var serial = _pageSerial;
        var samples = await Task.Run(async () =>
        {
            var all = new List<VoiceSampleInfo>();
            foreach (var person in await _vm.Voice.GetPersonsAsync())
                all.AddRange((await _vm.Voice.GetSamplesAsync(person.Id)).Where(x => x.RecordingId == doc.Recording.Id));
            return all.OrderByDescending(s => s.CreatedAt).ToList();
        });
        if (serial != _pageSerial) throw new InvalidOperationException("转写已更新，请重新查看。");
        _samplesFor = doc.Recording.Id;
        _reviewSamples.Clear();
        foreach (var s in samples) _reviewSamples[s.Id] = s;
        return new { samples = samples.Select(s => new
        {
            s.Id, s.PersonId, name = doc.PersonNames.GetValueOrDefault(s.PersonId, "未命名"), paused = s.IsPaused,
            durationMs = s.Ranges.Sum(x => Math.Max(0, (x.EndMs - x.StartMs) ?? 0)),
            description = $"{s.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm} · {s.Ranges.Count} 个片段" +
                          (s.IsPaused && !string.IsNullOrWhiteSpace(s.ReviewReason) ? $" · {s.ReviewReason}" : "")
        }).ToArray() };
    }

    private VoiceSampleInfo CheckedSample(Guid recording, Guid sample) =>
        _samplesFor == recording && _reviewSamples.TryGetValue(sample, out var s) && s.RecordingId == recording
            ? s : throw new InvalidOperationException("请重新打开本场声纹样本。");

    private string QuoteText(TranscriptDocument doc, Utterance l)
    {
        var wall = Timed(l) ? MeetingTime.AtOffset(doc.MeetingStartUtc, l.StartMs, doc.MeetingTimeZoneId) : null;
        var stamp = wall?.ToString("HH:mm:ss") ?? (Timed(l) ? TimeSpan.FromMilliseconds(l.StartMs!.Value).ToString(@"hh\:mm\:ss") : "时间待核对");
        // A combined source hint is for the review panel only, including when copying one quote.
        if (l.MeetingPageSuggestion?.Kind == MeetingPageSuggestionKind.MergedSegment)
            l = l with { MeetingPageSuggestion = null };
        return $"[{stamp}] {TranscriptSpeakerName(doc, l, _readSelfPersonId())}　{l.DisplayText}";
    }

    private string ReviewQuote(TranscriptDocument doc, Guid id) => doc.Recording.Name + Environment.NewLine + QuoteText(doc, ReviewLine(doc, id));

    private async Task ExportReviewAsync(TranscriptDocument doc, JsonElement args)
    {
        var ids = ReviewIds(args, "ids");
        if (!doc.Utterances.Any(l => ids.Contains(l.Id))) throw new InvalidOperationException("当前没有可导出的发言。");
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "文本文件 (*.txt)|*.txt",
            FileName = Path.GetFileNameWithoutExtension(doc.Recording.Name) + "-转写.txt" };
        if (dialog.ShowDialog(System.Windows.Window.GetWindow(this)) != true) return;
        var content = new[] { doc.Recording.Name, "" }.Concat(doc.Utterances.Where(l => ids.Contains(l.Id)).Select(l => QuoteText(doc, l))).ToArray();
        await File.WriteAllLinesAsync(dialog.FileName, content, Encoding.UTF8);
    }
}
