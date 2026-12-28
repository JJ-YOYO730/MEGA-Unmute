using System.Text.Json;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Export;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Tests;

public sealed partial class DingTalkSpeakerAlignmentTests
{
    [Theory]
    [InlineData("测试甲的屏幕共享")]
    [InlineData("测试甲的 屏 幕 共 享（我）")]
    [InlineData("正在讲话：测试乙的屏幕共享; ")]
    [InlineData("正在共享屏幕")]
    [InlineData("会议共享")]
    [InlineData("共享窗口")]
    [InlineData("Alex’s screen")]
    [InlineData("SCREEN SHARING: Alex")]
    [InlineData("Alex is sharing their screen")]
    [InlineData("Screen-share")]
    public void WeCom_share_titles_cannot_name_a_turn_or_teach_a_voice(string title)
    {
        Assert.True(DingTalkSpeakerAlignment.IsWeComShareText(title));
        var (r, c, a, b) = WeComTurns(change: s => s.Name is null ? s : s with { Name = title });
        Assert.Null(DingTalkSpeakerAlignment.Normalize(r.Capture!.DingTalkSpeakerSamples, r.DurationMs!.Value));
        Assert.Empty(Preview(r, c, a, b));
        Assert.Empty(DingTalkSpeakerAlignment.AlignDetailed(r, [c], [a, b], learning: true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("测试甲")]
    [InlineData("李共享")]
    [InlineData("Sharon Screen")]
    [InlineData("Shareen")]
    public void WeCom_keeps_ordinary_names(string? name) =>
        Assert.False(DingTalkSpeakerAlignment.IsWeComShareText(name));

    [Fact]
    public void Sharing_is_an_unavailable_gap_and_cannot_create_a_speaker_transition()
    {
        var (r, c, a, b) = WeComTurns(change: s => s.AtMs == 800
            ? s with { Name = "测试乙的屏幕共享", ReliableName = true, LaneHint = AudioChannel.Computer,
                NameEvidence = MeetingNameEvidence.OcrWithDirectName }
            : s);
        var original = r.Capture!.DingTalkSpeakerSamples!;
        var normalized = Assert.IsAssignableFrom<IReadOnlyList<DingTalkSpeakerSample>>(
            DingTalkSpeakerAlignment.Normalize(original, r.DurationMs!.Value));
        Assert.Equal(original.Count, normalized.Count);
        Assert.Equal(new DingTalkSpeakerSample(800, false, null), normalized[2]);
        Assert.Equal(original[3], normalized[3]);
        Assert.Empty(Preview(r, c, a, b));
        Assert.Empty(Preview(r with { Capture = r.Capture with { DingTalkSpeakerSamples = normalized } }, c, a, b));
        Assert.Empty(DingTalkSpeakerAlignment.AlignDetailed(r, [c], [a, b], learning: true));
        Assert.Equal("测试乙的屏幕共享", original[2].Name);
    }

    [Theory]
    [InlineData(MeetingPageProvider.DingTalk)]
    [InlineData(MeetingPageProvider.Feishu)]
    public void WeCom_share_filter_does_not_change_other_providers(MeetingPageProvider provider)
    {
        var (r, c, a, b) = WeComTurns(change: s => s with
        {
            Provider = provider, Name = s.Name is null ? null : "测试甲的屏幕共享"
        });
        var normalized = DingTalkSpeakerAlignment.Normalize(r.Capture!.DingTalkSpeakerSamples, r.DurationMs!.Value);
        Assert.Equal("测试甲的屏幕共享", normalized![3].Name);
        Assert.Equal("测试甲的屏幕共享", Preview(r, c, a, b)[a.Id].Name);
    }

    // Synthetic names and times only. Two distinct utterances share a visible name.
    private static (Recording Recording, Chunk Chunk, Utterance First, Utterance Later) WeComTurns(
        bool late = false, Func<DingTalkSpeakerSample, DingTalkSpeakerSample>? change = null)
    {
        var (recording, chunk, first, later) = TwoTurns(MeetingPageProvider.WeCom,
            MeetingNameEvidence.None, MeetingNameEvidence.None);
        var samples = Enumerable.Range(0, 31).Select(i =>
        {
            var available = !late || i >= 3;
            var named = i >= (late ? 5 : 3);
            var frame = new DingTalkSpeakerSample(i * 400, available, named ? DisplayName : null)
            {
                Provider = MeetingPageProvider.WeCom, ReliableName = named
            };
            return change?.Invoke(frame) ?? frame;
        }).ToArray();
        return (recording with { Capture = recording.Capture! with { DingTalkSpeakerSamples = samples } },
            chunk, first with { MeetingSpeakerKey = "speaker" }, later with { MeetingSpeakerKey = "speaker" });
    }

    private static IReadOnlyDictionary<Guid, MeetingPageSpeakerLabel> Preview(Recording recording, Chunk chunk,
        params Utterance[] lines) => DingTalkSpeakerAlignment.AlignDetailed(recording, [chunk], lines, includeSuggestions: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Stable_name_needs_a_separate_anchor_and_never_teaches_another_turn(bool late)
    {
        var (r, c, a, b) = WeComTurns(late);
        var labels = Preview(r, c, a, b);
        Assert.Equal(2, labels.Count);
        Assert.Equal(late ? MeetingPageSuggestionKind.RecoveredStart : null, labels[a.Id].Suggestion);
        Assert.Equal(late ? MeetingPageSuggestionKind.NeedsReview : MeetingPageSuggestionKind.Continuous, labels[b.Id].Suggestion);
        var shown = labels[b.Id].Apply(b);
        Assert.Null(shown.MeetingPageSpeakerName);
        Assert.Null(shown.PersonId);
        Assert.False(shown.MeetingPageSpeakerReliable);
        Assert.Equal(IdentitySource.Unknown, shown.IdentitySource);
        Assert.Equal(DisplayName, shown.MeetingPageSuggestion!.Name);
        Assert.DoesNotContain(DisplayName, JsonSerializer.Serialize(shown));
        Assert.Empty(Preview(r, c, b));
        Assert.Equal(late ? 0 : 1, DingTalkSpeakerAlignment.AlignDetailed(r, [c], [a, b],
            learning: true, includeSuggestions: true).Count);
        Assert.Empty(DingTalkSpeakerAlignment.AlignDetailed(r, [c], [a, b], _ => false, includeSuggestions: true));
        Assert.Empty(Preview(r with { Capture = r.Capture! with { MeetingPageSpeakerLabelsRevoked = true } }, c, a, b));
    }

    [Fact]
    public void Never_overwrite_an_identity_or_reuse_a_different_speaker_or_lane()
    {
        var (r, c, a, b) = WeComTurns();
        foreach (var invalid in new[] { b with { IsLocked = true }, b with { ExplicitlyClearedIdentity = true },
            b with { ManualPersonId = Guid.NewGuid() }, b with { SuggestedPersonId = Guid.NewGuid() },
            b with { AdvisoryPersonId = Guid.NewGuid() }, b with { VoiceRecheckPending = true },
            b with { IsOverlapping = true }, b with { PossibleStereoEchoOfUtteranceId = Guid.NewGuid() },
            b with { RecognitionWarning = "noise" }, b with { TimingWarning = "time" },
            b with { MeetingSpeakerKey = "other" }, b with { RawSpeakerId = "other" }, b with { MeetingSpeakerKey = null } })
            Assert.DoesNotContain(b.Id, Preview(r, c, a, invalid).Keys);
        var stereo = c with { DingTalkLaneSilence = new([new(0, 5100, AudioNonSpeechKind.NearSilence)],
            [new(6000, 12000, AudioNonSpeechKind.NearSilence)]) };
        Assert.DoesNotContain(b.Id, Preview(r, stereo, a, b).Keys);
        var other = MakeLine(c, 5300, 6300, "new");
        Assert.DoesNotContain(b.Id, Preview(r, c, a, other, b).Keys);
        Assert.DoesNotContain(b.Id, Preview(r, c, a, b, MakeLine(c, 8500, 11000, "new")).Keys);
    }

    [Theory]
    [InlineData("one-gap", true)]
    [InlineData("long-gap", false)]
    [InlineData("first-gap", false)]
    [InlineData("last-gap", false)]
    [InlineData("blank", false)]
    [InlineData("other-name", false)]
    [InlineData("delayed-change", false)]
    [InlineData("lane-conflict", false)]
    [InlineData("ocr", false)]
    [InlineData("other-platform", false)]
    public void Only_stable_direct_readings_can_fill_a_continuous_name(string scenario, bool allowed)
    {
        var (r, c, a, b) = WeComTurns(change: s => scenario switch
        {
            "one-gap" when s.AtMs == 8400 => new(s.AtMs, false, null),
            "long-gap" when s.AtMs is 8400 or 8800 => new(s.AtMs, false, null),
            "first-gap" when s.AtMs == 6800 => new(s.AtMs, false, null),
            "last-gap" when s.AtMs == 9600 => new(s.AtMs, false, null),
            "blank" when s.AtMs == 7600 => s with { Name = null, ReliableName = false },
            "other-name" when s.AtMs == 8800 => s with { Name = "另一人" },
            "delayed-change" when s.AtMs == 10800 => s with { Name = "另一人" },
            "lane-conflict" when s.AtMs == 8400 => s with { LaneHint = AudioChannel.Microphone },
            "ocr" when s.AtMs == 8400 => s with { ReliableName = false },
            "other-platform" => s with { Provider = MeetingPageProvider.Feishu },
            _ => s
        });
        Assert.Equal(allowed, Preview(r, c, a, b).ContainsKey(b.Id));
        Assert.DoesNotContain(b.Id, DingTalkSpeakerAlignment.AlignDetailed(r, [c], [a, b], learning: true).Keys);
    }

    [Theory]
    [InlineData("late")]
    [InlineData("first-frame")]
    [InlineData("unreliable")]
    [InlineData("no-blank")]
    public void Reject_weak_recovery_and_all_dependent_names(string reason)
    {
        var (r, c, a, b) = WeComTurns(true, s => reason switch
        {
            "late" when s.AtMs == 1200 => new(s.AtMs, false, null),
            "first-frame" when s.AtMs is 1200 or 1600 => s with { Name = DisplayName, ReliableName = true },
            "unreliable" when s.AtMs == 2400 => s with { ReliableName = false },
            "no-blank" when s.AtMs == 1200 => s with { Name = DisplayName, ReliableName = true },
            _ => s
        });
        Assert.Empty(Preview(r, c, a, b));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Page_suggestions_are_exported_separately_and_remain_reviewable(bool late)
    {
        var root = Directory.CreateTempSubdirectory("wecom-suggestions-");
        try
        {
            var paths = AppPaths.CreateDefault(root.FullName);
            paths.EnsureDirectories();
            var store = new SqliteRepository(paths);
            store.Initialize();
            var settings = new AppSettings { AutoProcessNewRecordings = false, OutputDirectory = root.FullName };
            var voice = new PageVoice();
            await using var engine = new AgentEngine(paths, settings, store, new AudioService(paths, settings), new NoAsr(), voice);
            var (r, c, a, b) = WeComTurns(late);
            r = r with { Capture = r.Capture! with { ArchiveRoot = root.FullName } };
            store.SaveRecording(r);
            store.SaveChunk(c);
            store.SaveUtterances([a, b]);
            engine.SetMeetingPageSpeakerLabelsEnabled(true);
            engine.SetMeetingPageSpeakerLearningEnabled(true);
            var document = await engine.GetTranscriptAsync(r.Id);
            var second = document.Utterances.Single(x => x.Id == b.Id);
            var candidate = Assert.IsType<MeetingPageSuggestion>(second.MeetingPageSuggestion);
            Assert.Equal(late ? "待核对" : "推测", candidate.Status);
            var source = Assert.Single(await engine.GetMeetingSourceSnapshotsAsync());
            Assert.All(source.Recording.Utterances, line => Assert.Null(line.MeetingPageSuggestion));
            Assert.Null(source.Recording.Utterances.Single(x => x.Id == b.Id).MeetingPageSpeakerName);
            Assert.All(store.GetUtterances(r.Id), line => Assert.Null(line.MeetingPageSuggestion));
            await engine.TryEnrollMeetingPageVoicesAsync(r.Id, default);
            Assert.DoesNotContain(voice.Pairs, p => p.Witness is not null);
            if (late) Assert.Empty(voice.Pairs);

            foreach (var format in new[] { ExportFormat.Txt, ExportFormat.Markdown, ExportFormat.Srt })
            {
                var file = ExportService.Export(document, format, Path.Combine(root.FullName, format.ToString()));
                Assert.Contains($"{candidate.DisplayName}（企业微信会议·{candidate.Status}）", File.ReadAllText(file.Path));
            }
            foreach (var format in new[] { ExportFormat.Json, ExportFormat.ShareJson })
            {
                var file = ExportService.Export(document, format, Path.Combine(root.FullName, format.ToString()));
                using var json = JsonDocument.Parse(File.ReadAllText(file.Path));
                var line = json.RootElement.GetProperty("Utterances")[1];
                Assert.Equal(JsonValueKind.Null, line.GetProperty("MeetingPageSpeakerName").ValueKind);
                Assert.Equal(JsonValueKind.Null, line.GetProperty("PersonId").ValueKind);
                Assert.Equal(candidate.Status, line.GetProperty("MeetingPageSuggestion").GetProperty("Status").GetString());
            }
            Assert.Equal(2, await engine.RevokeMeetingPageSpeakerLabelsAsync(r.Id));
            Assert.All((await engine.GetTranscriptAsync(r.Id)).Utterances, x => Assert.Null(x.MeetingPageSuggestion));
        }
        finally { root.Delete(true); }
    }
}
