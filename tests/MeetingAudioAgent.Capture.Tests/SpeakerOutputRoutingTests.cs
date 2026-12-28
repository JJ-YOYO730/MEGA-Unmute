using System.Text.Json;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Export;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class SpeakerOutputRoutingTests
{
    private const int Rate = CaptureTimeline.SampleRate;
    private const string Speaker = "模拟甲";

    [Theory]
    [InlineData(MeetingPageProvider.WeCom)]
    [InlineData(MeetingPageProvider.Feishu)]
    [InlineData(MeetingPageProvider.DingTalk)]
    public void A_wrong_route_is_still_a_veto_when_all_observed_names_were_discarded(MeetingPageProvider provider)
    {
        var activity = new WeComSpeechActivity(provider == MeetingPageProvider.WeCom);
        var id = Guid.NewGuid();
        var person = Guid.NewGuid();
        var chunk = new Chunk(Guid.NewGuid(), id, 0, "fixture", "fixture", 0, 5000 * 16, 16000, "fixture", ChunkState.Completed);
        var anchor = new Utterance(Guid.NewGuid(), id, chunk.Id, 0, "已核对", null, "a", 500, 1700, 500, 1700,
            ManualPersonId: person, IdentitySource: IdentitySource.Manual, IsLocked: true) { MeetingSpeakerKey = "m" };
        var target = new Utterance(Guid.NewGuid(), id, chunk.Id, 1, "待核对", null, "a", 2200, 3900, 2200, 3900)
            { MeetingSpeakerKey = "m" };
        Recording RecordingWith(IReadOnlyList<DingTalkSpeakerSample>? frames) =>
            new(id, "fixture", null, null, "fixture", RecordingState.Completed, DurationMs: 5000)
            {
                Capture = new("fixture", "fixture", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(5), false)
                {
                    DingTalkSpeakerSamples = DingTalkSpeakerAlignment.Normalize(frames, 5000)
                }
            };
        SpeakerReviewSummary Review(Recording r) => SpeakerReviewSummary.Build(r, [chunk], [anchor, target],
            new Dictionary<Guid,string> { [person] = "已确认人物" }, new HashSet<Guid>(), true, true, null);
        Assert.Null(activity.Filter(null));
        Assert.Equal(person, Assert.Single(Review(RecordingWith(null)).Matches).Value.PersonId);

        activity.ExcludeOutput(2 * Rate, 4 * Rate);
        DingTalkSpeakerSample Poll(long ms) => new(ms, true, "不应留下的姓名") { Provider = provider, ReliableName = true };
        var filtered = activity.Filter([Poll(2400), Poll(2800)]);
        Assert.Equal(filtered, activity.Filter(null));
        var recording = JsonSerializer.Deserialize<Recording>(JsonSerializer.Serialize(RecordingWith(filtered)))!;
        Assert.Empty(Review(recording).Matches);
        Assert.False(recording.Capture!.HasPageNames);
        Assert.Contains("输出设备不匹配", Review(recording).Evidence);
        Assert.Equal(new DingTalkSpeakerSample(2000, false, null) { WrongOutputUntilMs = 4000 },
            Assert.Single(recording.Capture!.DingTalkSpeakerSamples!));
        Assert.Empty(DingTalkSpeakerAlignment.AlignDetailed(recording, [chunk], [anchor, target], learning: true));
    }

    [Fact]
    public void A_route_change_between_polls_is_not_a_legacy_unreadable_window()
    {
        var activity = new WeComSpeechActivity(trackLevels: false);
        activity.ExcludeOutput(Rate / 2, Rate / 2 + 1);
        DingTalkSpeakerSample Frame(int t) => new(t, true, Speaker) { Provider = MeetingPageProvider.Feishu };
        var gap = new DingTalkSpeakerSample(600, false, null);
        var legacy = JsonSerializer.Serialize(gap);
        Assert.DoesNotContain(nameof(gap.WrongOutputUntilMs), legacy);
        var filtered = activity.Filter([Frame(0), Frame(400), gap, Frame(800)])!;
        var observations = filtered.Append(Frame(500)).ToArray(); // duplicate poll must not erase the boundary
        var samples = DingTalkSpeakerAlignment.Normalize(observations, 900)!;
        var boundary = Assert.Single(samples, s => s.AtMs == 500);
        Assert.False(boundary.Available);
        Assert.Null(boundary.Name);
        Assert.Equal(520, boundary.WrongOutputUntilMs);
        Assert.Equal(gap, samples.Single(s => s.AtMs == 600));
        Assert.Equal(samples, DingTalkSpeakerAlignment.Normalize(samples, 900));
        Utterance Line(long start, long end) => new(Guid.NewGuid(), Guid.Empty, Guid.Empty, 0, "测试",
            null, null, start, end, start, end);
        var left = Line(300, 500);
        var tiny = Line(503, 510);
        var right = Line(520, 800);
        Assert.Equal(tiny.Id, Assert.Single(DingTalkSpeakerAlignment.WrongOutputLines(samples, [left, tiny, right])));
        Assert.Empty(DingTalkSpeakerAlignment.WrongOutputLines([new(500, false, null), gap], [left, tiny, right]));
    }

    [Theory]
    [InlineData(MeetingPageProvider.Feishu)]
    [InlineData(MeetingPageProvider.WeCom)]
    public void Wrong_route_blocks_only_affected_turns_in_stereo_matching_and_export(MeetingPageProvider provider)
    {
        const int duration = 18000;
        var activity = new WeComSpeechActivity(provider == MeetingPageProvider.WeCom);
        for (int ms = 0; ms < duration; ms += 20)
            activity.Record(ms * Rate / 1000, Rate / 50, 0, 1400);
        // Add intervals out of order, including one after the final poll.
        void Exclude(int from, int until) => activity.ExcludeOutput(from * Rate / 1000, until * Rate / 1000);
        Exclude(15800, duration);
        Exclude(13800, 14600);
        Exclude(9200, 11000);
        Exclude(8400, 9600);
        var samples = Enumerable.Range(0, 39).Select(i =>
        {
            var ms = i * 400;
            var name = ms switch
            {
                < 3200 or >= 5200 and < 8400 or >= 11200 and < 14000 => Speaker,
                < 5200 => "模拟乙",
                >= 8400 and < 11000 => "无关声音",
                _ => null
            };
            return new DingTalkSpeakerSample(ms, true, name)
            {
                Provider = provider, ReliableName = name != null, LaneHint = AudioChannel.Computer
            };
        }).ToArray();
        var filtered = activity.Filter(samples)!;
        var journal = JsonSerializer.Serialize(filtered);
        var saved = JsonSerializer.Deserialize<DingTalkSpeakerSample[]>(journal)!;
        Assert.DoesNotContain(saved, s => s.Name == "无关声音");
        Assert.Equal([(8400L, 11000L), (13800L, 14600L), (15800L, 18000L)],
            saved.Where(s => s.WrongOutputUntilMs > 0).Select(s => (s.AtMs, s.WrongOutputUntilMs)).ToArray());
        var normalized = DingTalkSpeakerAlignment.Normalize(saved, duration);
        var id = Guid.NewGuid();
        var recording = new Recording(id, "fixture", null, null, "fixture", RecordingState.Completed, DurationMs: duration)
        {
            ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer,
            Capture = new("fixture", "fixture", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMilliseconds(duration), false)
            {
                DingTalkSpeakerSamples = normalized
            }
        };
        recording = JsonSerializer.Deserialize<Recording>(JsonSerializer.Serialize(recording))!;
        // The recorder preserves the PCM. Even strong remote energy must not override a device mismatch.
        var loud = new short[duration * 16];
        Array.Fill(loud, (short)1400);
        var chunk = new Chunk(Guid.NewGuid(), id, 0, "fixture", "fixture", 0, loud.Length, 16000, "fixture", ChunkState.Completed)
        {
            MeetingStereoActivity = MeetingStereo.Measure(new byte[loud.Length * 2],
                System.Runtime.InteropServices.MemoryMarshal.AsBytes(loud.AsSpan()))
        };
        Utterance Line(int index, int start, int end) => new(Guid.NewGuid(), id, chunk.Id, index, $"合成发言{index}",
            null, "remote", start, end, start, end) { MeetingSpeakerKey = "group" };
        var first = Line(0, 0, 3200);
        var second = Line(1, 5200, 8400);    // ends exactly at the route change
        var inside = Line(2, 8500, 10600);   // no valid name inside this interval
        var crosses = Line(3, 11000, 14600); // strong early cue, bad tail
        var trailing = Line(4, 16000, 17800);
        var lines = new[] { first, second, inside, crosses, trailing };
        var oldSamples = recording.Capture!.DingTalkSpeakerSamples!.Select(s => s with { WrongOutputUntilMs = 0 }).ToArray();
        var legacy = recording with { Capture = recording.Capture with { DingTalkSpeakerSamples = oldSamples } };
        var previous = DingTalkSpeakerAlignment.AlignDetailed(legacy, [chunk], lines, includeSuggestions: true);
        Assert.Equal(MeetingPageSuggestionKind.StereoGroup, previous[inside.Id].Suggestion);
        Assert.Null(previous[crosses.Id].Suggestion);
        Assert.Equal(MeetingPageSuggestionKind.StereoGroup, previous[trailing.Id].Suggestion);

        var labels = DingTalkSpeakerAlignment.AlignDetailed(recording, [chunk], lines, includeSuggestions: true);
        Assert.Equal(Speaker, labels[first.Id].Name);
        Assert.Equal(Speaker, labels[second.Id].Name);
        Assert.Null(labels[second.Id].Suggestion);
        var document = new TranscriptDocument(new(id, "fixture", RecordingState.Completed, null, null, duration, 1, 1, null),
            [], lines.Select(l => labels.TryGetValue(l.Id, out var label) ? label.Apply(l) : l).ToArray(),
            new Dictionary<Guid, string>());
        string text = "";
        ExportService.Export(document, ExportFormat.Json, "fixture.json", (_, json) => text = json);
        using var exported = JsonDocument.Parse(text);
        var rows = exported.RootElement.GetProperty("Utterances").EnumerateArray().ToDictionary(l => l.GetProperty("Id").GetGuid());
        Assert.Equal(Speaker, rows[second.Id].GetProperty("MeetingPageSpeakerName").GetString());
        Assert.All(new[] { inside, crosses, trailing }, line =>
        {
            Assert.Null(rows[line.Id].GetProperty("MeetingPageSpeakerName").GetString());
            Assert.Equal(JsonValueKind.Null, rows[line.Id].GetProperty("MeetingPageSuggestion").ValueKind);
            Assert.DoesNotContain(line.Id, labels.Keys);
        });
        Assert.DoesNotContain(crosses.Id, DingTalkSpeakerAlignment.AlignDetailed(recording, [chunk], lines).Keys);
    }
}
