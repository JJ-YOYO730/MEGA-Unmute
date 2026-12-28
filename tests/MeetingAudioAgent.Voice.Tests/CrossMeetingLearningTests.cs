using System.Security.Cryptography;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Voice;
using Xunit;

namespace MeetingAudioAgent.Voice.Tests;

public sealed class CrossMeetingLearningTests
{
    // The recordings are different windows from synthetic voice fixtures, never user recordings.
    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("meeting-learning-");
        public readonly AppPaths Paths;
        public LocalVoiceService Service;
        private readonly AppSettings settings = new() { VoiceModelPath = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_MODEL")! };
        public Fixture()
        {
            Paths = AppPaths.CreateDefault(folder.FullName);
            Service = new LocalVoiceService(Paths, settings);
        }
        public void Reopen()
        {
            Service.Dispose();
            Service = new LocalVoiceService(Paths, settings);
        }
        public void Dispose()
        {
            Service.Dispose();
            folder.Delete(true);
        }
        public MeetingLearningRequest Meeting(int index, bool write = true, bool other = false)
        {
            var input = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_PAGE_VOICES")!;
            var recording = Guid.NewGuid();
            var chunk = Guid.NewGuid();
            var path = Path.Combine(folder.FullName, recording + ".wav");
            short[] Clip(string stem, int offset) => VoiceQuality.ReadWave(Path.Combine(input, stem + ".wav"))
                .AsSpan(offset * 16, 9 * 16000).ToArray();
            var first = other ? Clip("other", 0) : Clip("first", index * 950);
            var second = other ? Clip("other", 1000) : Clip("second", index * 970);
            // Model a change of capture device with a different frequency response.
            if (index is 1 or 2) (first, second) = (second, first);
            if (index == 3)
                for (var i = 1; i < first.Length; i++)
                    first[i] = (short)(.86 * first[i-1] + .14 * first[i]);
            VoiceQuality.WriteWave(path, [.. first, .. new short[16000], .. second]);
            var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
            VoiceEnrollmentRequest Turn(long start) => new(Guid.Empty, recording, chunk, path, [new(start, start+9000)], false)
            {
                FromAssignment = true, ExpectedSourceSha256 = hash,
                Components = [new(Guid.NewGuid(), recording, "Mixed", 0, start, start+9000, start, start+9000,
                    index % 2 == 0 ? "meeting-page:DingTalk" : "meeting-page:WeCom", false)]
            };
            var time = DateTimeOffset.UnixEpoch.AddDays(index);
            return new("测试甲", Turn(0), Turn(10000), null, time, time.AddMinutes(1), write);
        }
        public Task<bool> Learn(MeetingLearningRequest request) => Service.EvaluateMeetingPageAsync(request, default);
        public async Task<string> Decision() => (await Service.LearningEventsAsync())[0].Result;
        public async Task<Guid?> Match(MeetingLearningRequest example, Guid meeting) =>
            (await Service.MatchAsync(new(meeting, example.Primary.ChunkId, example.Primary.WavPath, "speaker", example.Primary.Ranges))).PersonId;
    }

    [PageVoicesFact]
    public async Task Rejected_segments_report_safe_specific_reasons_without_changing_the_voice_library()
    {
        using var f = new Fixture();
        var original = f.Meeting(0);
        var path = original.Primary.WavPath;
        const string first = "第 1 段（主样本）";

        async Task Reject(MeetingLearningRequest input, string reason)
        {
            Assert.False(await f.Learn(input));
            var entry = (await f.Service.LearningEventsAsync())[0];
            Assert.Equal(first + reason, entry.Result);
            Assert.Null(entry.PairScore);
        }

        MeetingLearningRequest ReplaceAudio(short[] samples)
        {
            VoiceQuality.WriteWave(path, samples);
            var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
            return original with
            {
                Primary = original.Primary with { ExpectedSourceSha256 = hash },
                Witness = original.Witness! with { ExpectedSourceSha256 = hash }
            };
        }

        var pcm = new short[19 * VoiceQuality.SampleRate];
        var silent = ReplaceAudio(pcm);
        await Reject(original, "的音频与转写时不一致");
        await Reject(silent, "未通过音频片段检查，请核对时间范围和录音质量");

        // 149 active 20 ms frames pass the clip checks but fall just short of 3 seconds.
        for (var i = 0; i < 2980 * 16; i++)
            pcm[i] = (short)(9000 * Math.Sin(i * 2 * Math.PI * 220 / VoiceQuality.SampleRate));
        await Reject(ReplaceAudio(pcm), "的有效人声共 2.98 秒，至少需要 3 秒");

        // Enough total sound across separate bursts must still fail continuous speech.
        Array.Copy(pcm, 0, pcm, 5000 * 16, 1600 * 16);
        var bursts = ReplaceAudio(pcm);
        var continuous = LocalRecordingSpeechDetector.MeasureContinuousSpeech(pcm, original.Primary.Ranges[0], default);
        Assert.InRange(continuous, 0L, 2999L);
        await Reject(bursts, FormattableString.Invariant($"的最长连续人声为 {continuous / 1000d:0.###} 秒，至少需要 3 秒"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            f.Service.EvaluateMeetingPageAsync(bursts, new CancellationToken(canceled: true)));
        File.Delete(path);
        await Assert.ThrowsAsync<FileNotFoundException>(() => f.Learn(bursts));
        Assert.Equal(4, (await f.Service.LearningEventsAsync()).Count);
        Assert.Empty(await f.Service.GetPersonsAsync());
        Assert.Empty(Directory.GetFiles(f.Paths.VoiceSamplesDirectory));
    }

    [PageVoicesFact]
    public async Task Preview_runs_cross_meeting_checks_without_writing_or_affecting_matches()
    {
        using var f = new Fixture();
        var first = f.Meeting(0, false);
        var second = f.Meeting(1, false);
        Assert.False(await f.Learn(first));
        Assert.Contains("候选", await f.Decision());
        Assert.False(await f.Learn(second));
        Assert.Contains("验证通过", await f.Decision());
        Assert.False(await f.Learn(f.Meeting(2, false)));
        Assert.Contains("补充", await f.Decision());
        Assert.Empty(await f.Service.GetPersonsAsync());
        Assert.Empty(Directory.GetFiles(f.Paths.VoiceSamplesDirectory));
        Assert.Null(await f.Match(first, Guid.NewGuid()));
        Assert.All(await f.Service.LearningEventsAsync(), e => Assert.True(e.Preview));
        Assert.True(await f.Learn(first with { WriteEnabled = true }));
        Assert.True(Assert.Single(await f.Service.GetSamplesAsync((await f.Service.GetPersonsAsync()).Single().Id)).IsMeetingCandidate);
        f.Reopen();
        Assert.Empty(await f.Service.LearningEventsAsync());
    }

    [PageVoicesFact]
    public async Task Candidate_needs_independent_proof_and_undo_disables_every_dependent_sample()
    {
        using var f = new Fixture();
        var first = f.Meeting(0);
        var second = f.Meeting(1);
        Assert.True(await f.Learn(first));
        var person = Assert.Single(await f.Service.GetPersonsAsync());
        Assert.Null(await f.Match(first, Guid.NewGuid()));
        f.Reopen();
        Assert.False(await f.Learn(first));
        Assert.False(await f.Learn(first with { Started = second.Started, Ended = second.Ended }));
        var replay = f.Meeting(0) with { Started = second.Started, Ended = second.Ended };
        Assert.False(await f.Learn(replay));
        Assert.Contains("重复", await f.Decision());
        Assert.False(await f.Learn(second with { Started = first.Started, Ended = first.Ended }));
        Assert.False(await f.Learn(second with { ExpectedPerson = Guid.NewGuid() }));
        Assert.True(await f.Learn(second), await f.Decision());
        Assert.Null(await f.Match(first, first.Primary.RecordingId));
        Assert.Null(await f.Match(first, second.Primary.RecordingId));
        Assert.Equal(person.Id, await f.Match(first, Guid.NewGuid()));
        Assert.Single(await f.Service.GetSamplesAsync(person.Id));
        var third = f.Meeting(2);
        Assert.True(await f.Learn(third with { ExpectedPerson = person.Id }), await f.Decision());
        Assert.False(await f.Learn(third));
        Assert.True(await f.Learn(f.Meeting(3)), await f.Decision());
        Assert.False(await f.Learn(f.Meeting(4)));
        Assert.Contains("上限", await f.Decision());
        f.Reopen();
        var samples = await f.Service.GetSamplesAsync(person.Id);
        Assert.Equal(3, samples.Count);
        Assert.Equal(second.Primary.RecordingId, samples[0].LearningProof!.VerifiedBy);
        Assert.All(samples.Skip(1), s => Assert.Equal(samples[0].Id, Assert.Single(s.LearningProof!.ReferenceSamples)));
        Assert.Null(await f.Match(first, second.Primary.RecordingId));
        Assert.Equal(1, await f.Service.RevokeMeetingPageSamplesAsync(second.Primary.RecordingId, default));
        Assert.Equal(0, await f.Service.RevokeMeetingPageSamplesAsync(second.Primary.RecordingId, default));
        Assert.All(await f.Service.GetSamplesAsync(person.Id), s => Assert.True(s.IsPaused));
        Assert.Null(await f.Match(first, Guid.NewGuid()));
    }

    [PageVoicesFact]
    public async Task Manual_assignment_can_enable_a_candidate_and_removing_the_reference_disables_its_supplement()
    {
        using var f = new Fixture();
        var first = f.Meeting(0);
        Assert.True(await f.Learn(first));
        var owner = Assert.Single(await f.Service.GetPersonsAsync());
        var confirmation = await f.Service.RegisterConfirmedSampleAsync(first.Primary with
        {
            PersonId = owner.Id, UserConfirmed = true,
            Components = first.Primary.Components.Select(c => c with { ConfirmationBasis = "manual-lines" }).ToArray()
        });
        Assert.False(confirmation.Added);
        Assert.False(confirmation.Sample.FromAutomaticMeetingPage);
        Assert.False(confirmation.Sample.IsPaused);
        Assert.True(await f.Learn(f.Meeting(1)), await f.Decision());
        await f.Service.RemoveSampleAsync(confirmation.Sample.Id);
        Assert.True(Assert.Single(await f.Service.GetSamplesAsync(owner.Id)).IsPaused);
        Assert.Null(await f.Match(first, Guid.NewGuid()));
    }

    [PageVoicesFact]
    public async Task A_close_runner_up_vetoes_both_automatic_learning_and_naming_by_alias()
    {
        using var f = new Fixture();
        var first = f.Meeting(0);
        foreach (var name in new[] { first.Name, "相似参会者" })
        {
            var person = await f.Service.CreatePersonAsync(name);
            var sample = name == first.Name ? first.Primary : first.Witness!;
            await f.Service.RegisterConfirmedSampleAsync(sample with { PersonId = person.Id, UserConfirmed = true });
        }
        Assert.False(await f.Learn(f.Meeting(2)));
        var log = (await f.Service.LearningEventsAsync())[0];
        Assert.Contains("分差", log.Result);
        Assert.True(log.Margin < .10f);
        Assert.All(await f.Service.GetPersonsAsync(), p => Assert.Equal(1, p.SampleCount));
    }

    [PageVoicesFact]
    public async Task Confirmed_sample_has_priority_pause_and_conflicts_cannot_modify_it()
    {
        using var f = new Fixture();
        var first = f.Meeting(0);
        Assert.True(await f.Learn(first));
        var person = Assert.Single(await f.Service.GetPersonsAsync());
        var seed = Assert.Single(await f.Service.GetSamplesAsync(person.Id));
        await f.Service.ReviewSampleAsync(seed, person.Id, false, "已试听确认");
        Assert.Equal(0, await f.Service.RevokeMeetingPageSamplesAsync(first.Primary.RecordingId, default));
        var second = f.Meeting(1);
        await f.Service.PauseLearningAsync(person.Id, true);
        f.Reopen();
        Assert.False(await f.Learn(second));
        Assert.True(Assert.Single(await f.Service.GetPersonsAsync()).PageLearningPaused);
        await f.Service.PauseLearningAsync(person.Id, false);
        var duplicate = await f.Service.CreatePersonAsync("测试乙");
        await f.Service.SetPersonAliasesAsync(duplicate.Id, [person.Name]);
        Assert.False(await f.Learn(second));
        Assert.Contains("多个人", await f.Decision());
        await f.Service.DeletePersonAsync(duplicate.Id);
        Assert.True(await f.Learn(second), await f.Decision());
        var samples = await f.Service.GetSamplesAsync(person.Id);
        Assert.False(samples[0].FromAutomaticMeetingPage);
        Assert.True(samples[1].LearningProof!.IsSupplement);
        Assert.False(await f.Learn(f.Meeting(2, other:true)));
        Assert.Contains("冲突", await f.Decision());
        Assert.True(Assert.Single(await f.Service.GetPersonsAsync()).PageLearningPaused);
        Assert.Equal(1, await f.Service.RevokeMeetingPageSamplesAsync(second.Primary.RecordingId, default));
        Assert.False((await f.Service.GetSamplesAsync(person.Id))[0].IsPaused);
        Assert.Equal(person.Id, await f.Match(first, Guid.NewGuid()));
    }

    [PageVoicesFact]
    public async Task Permanent_delete_removes_the_source_wave_and_disables_dependent_supplements_once()
    {
        using var f = new Fixture();
        var seed = f.Meeting(0);
        Assert.True(await f.Learn(seed));
        Assert.True(await f.Learn(f.Meeting(1)));
        Assert.True(await f.Learn(f.Meeting(2)));
        var person = Assert.Single(await f.Service.GetPersonsAsync());
        var first = (await f.Service.GetSamplesAsync(person.Id)).Single(s => s.RecordingId == seed.Primary.RecordingId);
        Assert.True(File.Exists(first.AudioPath));
        Assert.Equal(1, await f.Service.PurgeMeetingPageSamplesAsync(seed.Primary.RecordingId, default));
        Assert.Equal(0, await f.Service.PurgeMeetingPageSamplesAsync(seed.Primary.RecordingId, default));
        f.Reopen();
        Assert.False(File.Exists(first.AudioPath));
        Assert.True(Assert.Single(await f.Service.GetSamplesAsync(person.Id)).IsPaused);
        Assert.Null(await f.Match(seed, Guid.NewGuid()));
    }

    [PageVoicesFact]
    public async Task Deleting_verification_disables_its_chain_and_human_confirmation_survives_source_purge()
    {
        using var f = new Fixture();
        var seed = f.Meeting(0);
        var verification = f.Meeting(1);
        Assert.True(await f.Learn(seed));
        Assert.True(await f.Learn(verification));
        Assert.True(await f.Learn(f.Meeting(2)));
        var person = Assert.Single(await f.Service.GetPersonsAsync());
        Assert.Equal(1, await f.Service.PurgeMeetingPageSamplesAsync(verification.Primary.RecordingId, default));
        f.Reopen();
        var samples = await f.Service.GetSamplesAsync(person.Id);
        Assert.Equal(2, samples.Count);
        Assert.All(samples, sample => Assert.True(sample.IsPaused));
        var original = samples.Single(s => s.RecordingId == seed.Primary.RecordingId);
        await f.Service.ReviewSampleAsync(original, person.Id, false, "人工核实来源");
        Assert.Equal(0, await f.Service.PurgeMeetingPageSamplesAsync(seed.Primary.RecordingId, default));
        f.Reopen();
        var reviewed = (await f.Service.GetSamplesAsync(person.Id)).Single(s => s.Id == original.Id);
        Assert.True(File.Exists(reviewed.AudioPath));
        Assert.False(reviewed.FromAutomaticMeetingPage);
        Assert.False(reviewed.IsPaused);
    }

    [PageVoicesFact]
    public async Task Resetting_one_simulated_conflict_restarts_verification_without_persisting_any_voice()
    {
        using var f = new Fixture();
        var initial = f.Meeting(0, write: false);
        var other = f.Meeting(1, write: false, other: true);
        var repeat = f.Meeting(1, write: false);
        Assert.False(await f.Learn(initial));
        Assert.False(await f.Learn(other));
        Assert.Contains("冲突", await f.Decision());
        Assert.False(await f.Learn(repeat));
        Assert.Contains("重置", await f.Decision());
        Assert.False(await f.Learn(other with { Name = "测试乙" }));
        Assert.Contains("候选", await f.Decision());
        await f.Service.ResetMeetingPagePreviewAsync(" 测试甲 ");
        Assert.Equal("测试乙", Assert.Single(await f.Service.LearningEventsAsync()).Name);
        Assert.False(await f.Learn(repeat));
        Assert.Contains("候选", await f.Decision());
        Assert.False(await f.Learn(initial));
        Assert.Contains("验证通过", await f.Decision());
        await f.Service.ResetMeetingPagePreviewAsync(null);
        Assert.Empty(await f.Service.LearningEventsAsync());
        Assert.Empty(await f.Service.GetPersonsAsync());
        Assert.Empty(Directory.GetFiles(f.Paths.VoiceSamplesDirectory));
    }

    [PageVoicesFact]
    public async Task Preview_purge_drops_verification_and_supplements_without_reusing_the_old_identity()
    {
        using var f = new Fixture();
        var seed = f.Meeting(0, false);
        var verifier = f.Meeting(1, false);
        Assert.False(await f.Learn(seed));
        Assert.False(await f.Learn(verifier));
        Assert.Contains("验证通过", await f.Decision());
        Assert.False(await f.Learn(f.Meeting(2, false)));
        Assert.Contains("补充", await f.Decision());
        Assert.Equal(0, await f.Service.PurgeMeetingPageSamplesAsync(verifier.Primary.RecordingId, default));
        Assert.Empty(await f.Service.LearningEventsAsync());
        Assert.False(await f.Learn(seed));
        Assert.Contains("候选", await f.Decision());
        Assert.Empty(Directory.GetFiles(f.Paths.VoiceSamplesDirectory));
    }
}
