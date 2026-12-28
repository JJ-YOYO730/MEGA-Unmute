using System.Runtime.InteropServices;
using System.Text.Json;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Tests;

public sealed partial class DingTalkSpeakerAlignmentTests
{
    private static byte[] Audio(int level, int seconds = 12)
    {
        var samples = new short[seconds * 16000];
        for (int i = 0; i < samples.Length; i++) samples[i] = (short)(i % 2 == 0 ? level : -level);
        return MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
    }

    private static (Recording R, Chunk C, Utterance A, Utterance B) NoisyTurns(
        Func<DingTalkSpeakerSample, DingTalkSpeakerSample>? change = null)
    {
        var (r, c, a, b) = WeComTurns(change: f =>
        {
            var sample = f.AtMs switch
            {
                < 2000 => f with { Available = false, Name = null, ReliableName = false },
                >= 4800 and < 6000 => f with { Name = "测试中间人" },
                >= 6000 and < 7200 => f with { Available = false, Name = null, ReliableName = false },
                _ => f
            };
            return change?.Invoke(sample) ?? sample;
        });
        return (r with { ChannelLayout = CaptureChannelLayout.LeftMicrophoneRightComputer },
            c with { DingTalkLaneSilence = new([], []), MeetingStereoActivity = MeetingStereo.Measure(Audio(170), Audio(1400)) }, a, b);
    }

    [Fact]
    public void Repeated_mid_turn_names_can_label_remote_speech_but_never_enrol()
    {
        var (r, c, a, b) = NoisyTurns();
        var stored = JsonSerializer.Deserialize<Chunk>(JsonSerializer.Serialize(c))!;
        Assert.Equal(c.MeetingStereoActivity, stored.MeetingStereoActivity);
        Assert.Empty(Preview(r, stored with { MeetingStereoActivity = null }, a, b));
        var labels = Preview(r, stored, a, b);
        Assert.Equal(2, labels.Count);
        var shown = labels[a.Id].Apply(a);
        Assert.Equal(DisplayName, shown.MeetingPageSpeakerName);
        Assert.Equal(MeetingNameConfidence.Medium, shown.MeetingPageConfidence);
        Assert.True(shown.MeetingPageStereoSupported);
        Assert.Null(shown.PersonId);
        Assert.False(shown.MeetingPageSpeakerReliable);
        Assert.Empty(DingTalkSpeakerAlignment.AlignDetailed(r, [c], [a,b], learning: true, includeSuggestions: true));
        Assert.Empty(Preview(r with { Capture = r.Capture! with { MeetingPageSpeakerLabelsRevoked = true } }, c, a,b));
        Assert.Empty(DingTalkSpeakerAlignment.AlignDetailed(r, [c], [a,b], _ => false, includeSuggestions: true));
        Assert.Empty(Preview(r with { SegmentRecordingIds = [r.Id] }, c,a,b));
        Assert.Empty(Preview(r with { ChannelLayout = CaptureChannelLayout.Unknown }, c,a,b));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(100, 115)]
    [InlineData(500, 600)]
    [InlineData(2000, 140)]
    public void Silence_and_competing_audio_do_not_gain_names(int mic, int output)
    {
        var (r, c, a, b) = NoisyTurns();
        Assert.Empty(Preview(r, c with { MeetingStereoActivity = MeetingStereo.Measure(Audio(mic), Audio(output)) }, a,b));
    }

    [Fact]
    public void Stale_share_initial_name_or_a_single_change_frame_is_not_an_anchor()
    {
        foreach (var change in new Func<DingTalkSpeakerSample,DingTalkSpeakerSample>[]
        {
            s => s with { Name = s.Name == null ? null : DisplayName, LaneHint = AudioChannel.Computer },
            s => s with { Name = s.Name == null || s.AtMs == 5200 ? s.Name : DisplayName },
            s => s with { Name = s.Name == DisplayName ? "测试甲的屏幕共享" : s.Name },
            s => s with { LaneHint = AudioChannel.Microphone },
            s => s.AtMs == 2400 ? s with { Name = "不同的人" } : s
        })
        {
            var (r, c, a, b) = NoisyTurns(change);
            Assert.Empty(Preview(r, c,a,b));
        }
    }

    [Fact]
    public void Respect_manual_decisions_exclusions_and_group_conflicts()
    {
        var (r,c,a,b) = NoisyTurns();
        foreach (var invalid in new[] { a with { IsLocked = true }, a with { ExplicitlyClearedIdentity = true },
            a with { IsOverlapping = true }, a with { ManualPersonId = Guid.NewGuid() }, a with { VoiceRecheckPending = true },
            a with { MeetingSpeakerKey = "other" }, a with { RawSpeakerId = "other" }, a with { TimingWarning = "bad" },
            a with { RejectedVoicePersonIds = [Guid.NewGuid()] }, a with { PossibleStereoEchoOfUtteranceId = Guid.NewGuid() } })
            Assert.Empty(Preview(r, c, invalid, b));
        var person = Guid.NewGuid();
        var conflict = MakeLine(c, 4900, 5400) with { MeetingSpeakerKey = a.MeetingSpeakerKey, ManualPersonId = person };
        Assert.Empty(DingTalkSpeakerAlignment.AlignDetailed(r, [c], [a,b,conflict],
            people: new Dictionary<Guid,string> { [person] = "其他人" }));
    }

    [Fact]
    public void Agreement_with_voice_is_reviewable_and_name_conflicts_are_rejected()
    {
        var (r,c,a,_) = NoisyTurns();
        var person = Guid.NewGuid();
        var line = a with { AdvisoryPersonId = person };
        var names = new Dictionary<Guid,string> { [person] = DisplayName };
        var hint = DingTalkSpeakerAlignment.AlignDetailed(r,[c],[line],includeSuggestions:true, people:names)[line.Id];
        Assert.Equal(MeetingPageSuggestionKind.StereoVoice, hint.Suggestion);
        Assert.Null(hint.Apply(line).MeetingPageSpeakerName);
        Assert.Empty(DingTalkSpeakerAlignment.AlignDetailed(r,[c],[line],people:names));
        names.Add(Guid.NewGuid(), DisplayName);
        Assert.Empty(DingTalkSpeakerAlignment.AlignDetailed(r,[c],[line],includeSuggestions:true, people:names));
        names[person] = "其他人";
        Assert.Empty(DingTalkSpeakerAlignment.AlignDetailed(r,[c],[line],includeSuggestions:true, people:names));
    }

    [Theory]
    [InlineData(MeetingPageProvider.Feishu)]
    [InlineData(MeetingPageProvider.WeCom)]
    public void Group_hint_must_be_local_to_one_cluster_and_never_enters_minutes(MeetingPageProvider provider)
    {
        var (r,c,a,b) = NoisyTurns(s => s with { Provider = provider, Name = s.AtMs >= 10000 ? null : s.Name });
        var extra = MakeLine(c, 10200, 11900) with { MeetingSpeakerKey = a.MeetingSpeakerKey };
        Assert.Equal(MeetingPageSuggestionKind.StereoGroup, Preview(r,c,a,b,extra)[extra.Id].Suggestion);
        Assert.DoesNotContain(extra.Id, DingTalkSpeakerAlignment.AlignDetailed(r,[c],[a,b,extra]).Keys);
        Assert.DoesNotContain(extra.Id, Preview(r,c,a,b,extra with { MeetingSpeakerKey = "different" }).Keys);
    }

    [Fact]
    public void Mic_owner_and_principal_overlap_cannot_become_direct_remote_identities()
    {
        var (r,c,a,b) = NoisyTurns();
        var p = Guid.NewGuid();
        var names = new Dictionary<Guid,string> { [p] = DisplayName };
        Assert.Empty(DingTalkSpeakerAlignment.AlignDetailed(r,[c with { MicrophoneSelfPersonId = p }],[a,b],
            includeSuggestions:true,people:names));
        var principal = a with { IsOverlapping = true, AdvisoryPersonId = p,
            PrincipalSpeakerRanges = [new(1100, 4400)] };
        var labels = DingTalkSpeakerAlignment.AlignDetailed(r,[c],[principal,b],includeSuggestions:true,people:names);
        Assert.Equal(MeetingPageSuggestionKind.StereoVoice,labels[a.Id].Suggestion);
        Assert.Empty(DingTalkSpeakerAlignment.AlignDetailed(r,[c],[principal,b],people:names));
        Assert.Empty(DingTalkSpeakerAlignment.AlignDetailed(r,[c],[principal,MakeLine(c,2000,2300)],includeSuggestions:true,people:names));
    }

    [Fact]
    public async Task Wrong_output_anchors_cannot_qualify_other_turns_or_leak_to_minutes_and_exports()
    {
        await using var h = new MergedFixture();
        var (r, c, a, b) = NoisyTurns();
        var samples = r.Capture!.DingTalkSpeakerSamples!.Append(new DingTalkSpeakerSample(4300, false, null)
            { WrongOutputUntilMs = 4320 }).ToArray();
        var frames = DingTalkSpeakerAlignment.Normalize(samples, 12000)!;
        var recording = h.Store.SaveRecording(r with { Capture = r.Capture with { DingTalkSpeakerSamples = frames } });
        h.Store.SaveChunk(c);
        h.Store.SaveUtterances([a, b]);
        var review = await h.Engine.GetReviewTranscriptAsync(recording.Id);
        var minutes = Assert.Single(await h.Engine.GetMeetingSourceSnapshotsAsync()).Recording;
        Assert.Null(minutes.Recording.Capture!.DingTalkSpeakerSamples);
        Assert.All(review.Utterances.Concat(minutes.Utterances), l =>
        {
            Assert.Null(l.MeetingPageSpeakerName);
            Assert.Null(l.MeetingPageSuggestion);
        });
        var path = Path.Combine(h.Directory.FullName, "review-export.json");
        await h.Engine.ExportAsync(recording.Id, ExportFormat.Json, path);
        var json = await File.ReadAllTextAsync(path);
        Assert.DoesNotContain(nameof(DingTalkSpeakerSample.WrongOutputUntilMs), json);
        using var data = JsonDocument.Parse(json);
        var lines = data.RootElement.GetProperty("Utterances");
        Assert.Equal(2, lines.GetArrayLength());
        foreach (var l in lines.EnumerateArray())
            Assert.Equal(JsonValueKind.Null, l.GetProperty("MeetingPageSpeakerName").ValueKind);
    }

    [Fact]
    public async Task Real_prepare_preserves_channel_evidence_without_modifying_mixed_audio()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var (r,_,_,_) = NoisyTurns();
            var file = Path.Combine(root.FullName, "two.wav");
            var pcm = new short[12*16000*2];
            for (int i=0; i<pcm.Length; i+=2)
            {
                var sign = i%4 == 0 ? 1 : -1;
                pcm[i] = (short)(sign*170);
                pcm[i+1] = (short)(sign*1400);
            }
            WavePcm.Write(file, new(16000, 2, 16, MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray()));
            var paths = new AppPaths(root.FullName);
            paths.EnsureDirectories();
            var service = new AudioService(paths,new AppSettings());
            var chunk = Assert.Single(await service.PrepareAsync(r with { SnapshotPath=file }));
            Assert.Empty(chunk.DingTalkLaneSilence!.Microphone);
            Assert.True(MeetingStereo.RemoteDominates(chunk.MeetingStereoActivity!,0,12000));
            var clean = Assert.Single(await service.PrepareAsync(r with { SnapshotPath=file, Capture=null, Id=Guid.NewGuid() }));
            Assert.Null(clean.MeetingStereoActivity);
            Assert.Equal(clean.Sha256, chunk.Sha256);
        }
        finally { root.Delete(true); }
    }
}
