using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App;

// 人物页「声音整理」: voices that recur unnamed across meetings, and sentences the matcher thinks are someone.
public partial class MainWindow
{
    private IReadOnlyList<UnnamedVoiceGroup> _voiceGroups = [];
    private IReadOnlyList<VoiceAdvisory> _voiceAdvisories = [];
    private static readonly TimeSpan AdvisoryWindow = TimeSpan.FromDays(120);

    private string IgnoredVoiceGroupsPath => Path.Combine(_services.Paths.DataRoot, "voice-ignored-groups.json");

    private HashSet<string> ReadIgnoredVoiceGroups()
    {
        try
        {
            return File.Exists(IgnoredVoiceGroupsPath)
                ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(IgnoredVoiceGroupsPath)) ?? []
                : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private string MeetingLabel(Guid recordingId, string fallback)
    {
        var meeting = ViewModel.Recordings.FirstOrDefault(row => row.Id == recordingId)?.Meeting;
        var title = string.IsNullOrWhiteSpace(meeting?.Title) ? Path.GetFileNameWithoutExtension(fallback) : meeting.Title;
        return meeting?.StartUtc is { } start ? $"{start.ToLocalTime():M月d日} {title}" : title;
    }

    private async Task<object?> HandleVoiceTidyAsync(string method, JsonElement args)
    {
        string? Arg(string key) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        switch (method)
        {
            case "voice-tidy":
                return await ReadVoiceTidyAsync();
            case "voice-tidy-open" when Guid.TryParse(Arg("recording"), out var recording) && Guid.TryParse(Arg("line"), out var line):
                await OpenTranscriptAtAsync(recording, line.ToString("N"));
                Detail.Sentences.SelectedItems.Clear();
                Detail.SelectUtterance(line);
                return null;
        }

        if (_services.IsReviewOnly) throw new InvalidOperationException("离线预览中不能修改。");
        if (_personActionRunning) return null;
        _personActionRunning = true;
        try
        {
            string message;
            switch (method)
            {
                case "voice-tidy-name" when _voiceGroups.FirstOrDefault(group => group.Key == Arg("group")) is { } group:
                {
                    Guid personId;
                    if (Guid.TryParse(Arg("person"), out var chosen) && ViewModel.Persons.Any(person => person.Id == chosen))
                        personId = chosen;
                    else
                    {
                        await Dispatcher.Yield(DispatcherPriority.Background);
                        if (PromptPersonName("给这个声音起名") is not { } name) return null;
                        personId = (await Persons.CreatePersonRecordAsync(name)).Id;
                    }
                    var count = await _services.Engine.NameUnnamedVoiceGroupAsync(group, personId);
                    message = count == 0 ? "这些发言已经有名字了。" : $"已在 {group.MeetingCount} 场会议中命名 {count} 句。";
                    break;
                }
                case "voice-tidy-ignore" when Arg("group") is { Length: > 0 } key:
                {
                    var ignored = ReadIgnoredVoiceGroups();
                    ignored.Add(key);
                    Directory.CreateDirectory(_services.Paths.DataRoot);
                    await File.WriteAllTextAsync(IgnoredVoiceGroupsPath, JsonSerializer.Serialize(ignored.Order(StringComparer.Ordinal)));
                    message = "以后不再提示这组声音。";
                    break;
                }
                case "voice-tidy-advice" when Guid.TryParse(Arg("line"), out var lineId) && Guid.TryParse(Arg("person"), out var personId):
                {
                    var accept = Arg("answer") == "yes";
                    var item = _voiceAdvisories.FirstOrDefault(advice => advice.UtteranceId == lineId && advice.PersonId == personId)
                        ?? throw new InvalidOperationException("这条提示已更新，请刷新。");
                    var done = await _services.Engine.ResolveVoiceAdvisoryAsync(item.RecordingId, item.UtteranceId, item.PersonId, accept);
                    message = !done ? "这条提示已更新，请刷新。" : accept ? $"已确认是{item.PersonName}。" : "已记下不是这个人。";
                    break;
                }
                case "voice-tidy-advice-all" when Guid.TryParse(Arg("person"), out var everyone):
                {
                    var confirmed = 0;
                    foreach (var item in _voiceAdvisories.Where(advice => advice.PersonId == everyone).ToArray())
                        if (await _services.Engine.ResolveVoiceAdvisoryAsync(item.RecordingId, item.UtteranceId, item.PersonId, accept: true))
                            confirmed++;
                    message = $"已确认 {confirmed} 段。";
                    break;
                }
                default:
                    return null;
            }
            await Persons.ReloadAsync();
            return new { message, tidy = await ReadVoiceTidyAsync() };
        }
        finally { _personActionRunning = false; }
    }

    private async Task<object> ReadVoiceTidyAsync()
    {
        var ignored = ReadIgnoredVoiceGroups();
        _voiceGroups = (await _services.Engine.GetUnnamedVoiceGroupsAsync()).Where(group => !ignored.Contains(group.Key)).Take(20).ToArray();
        _voiceAdvisories = await _services.Engine.GetRecentVoiceAdvisoriesAsync(DateTimeOffset.Now - AdvisoryWindow);
        return new
        {
            persons = ViewModel.Persons.OrderBy(person => person.Name, StringComparer.CurrentCulture)
                .Select(person => new { id = person.Id, name = person.Name }).ToArray(),
            groups = _voiceGroups.Select(group => new
            {
                key = group.Key,
                meetings = group.MeetingCount,
                minutes = Math.Max(1, (int)Math.Round(group.SpeechMs / 60_000d)),
                appearances = group.Appearances.Take(4).Select(item => new
                {
                    recording = item.RecordingId, line = item.SampleUtteranceId,
                    meeting = MeetingLabel(item.RecordingId, item.RecordingName), text = item.SampleText
                }).ToArray()
            }).ToArray(),
            advice = _voiceAdvisories.GroupBy(item => (item.PersonId, item.PersonName)).OrderByDescending(group => group.Count())
                .Select(group => new
                {
                    person = group.Key.PersonId, name = group.Key.PersonName,
                    items = group.Select(item => new
                    {
                        recording = item.RecordingId, line = item.UtteranceId,
                        meeting = MeetingLabel(item.RecordingId, item.RecordingName), text = item.Text
                    }).ToArray()
                }).ToArray()
        };
    }
}
