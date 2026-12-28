using System.Security.Cryptography;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Voice;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MeetingAudioAgent.Voice.Tests;

// Use two different sentences by one synthetic voice and one by a second voice.
public sealed class PageVoicesFactAttribute : FactAttribute
{
    public PageVoicesFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_MODEL")) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_PAGE_VOICES")))
            Skip = "Select a model and a folder with first.wav, second.wav and other.wav (16 kHz mono, at least 9 s).";
    }
}

public sealed class MeetingPageEnrollmentTests
{
    [PageVoicesFact]
    public async Task Ocr_requires_two_independent_matching_voices_and_stores_only_the_primary_clip()
    {
        var root = Directory.CreateTempSubdirectory("unmute-ocr-voice-test-");
        try
        {
            var paths = AppPaths.CreateDefault(root.FullName);
            var model = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_MODEL")!;
            var input = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_PAGE_VOICES")!;
            var recording = Guid.NewGuid();
            var chunk = Guid.NewGuid();
            var wav = Path.Combine(root.FullName, "turns.wav");
            short[] Clip(string stem) => VoiceQuality.ReadWave(Path.Combine(input, stem + ".wav"))[..(9 * 16000)];
            VoiceQuality.WriteWave(wav, [.. Clip("first"), .. new short[16000], .. Clip("second"), .. new short[16000],
                .. Clip("other"), .. new short[16000], .. Clip("first")]);
            var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(wav)));
            VoiceEnrollmentRequest Turn(long start) => new(Guid.Empty, recording, chunk, wav, [new(start, start + 9000)], false)
            {
                FromAssignment = true, ExpectedSourceSha256 = hash,
                Components = [new(Guid.NewGuid(), recording, "Mixed", 0, start, start + 9000,
                    start, start + 9000, "meeting-page:DingTalk:corroborated-ocr", false)]
            };
            var first = Turn(0);
            var second = Turn(10000);
            var other = Turn(20000);
            using var service = new LocalVoiceService(paths, new() { VoiceModelPath = model });
            Task<bool> Check(VoiceEnrollmentRequest? witness) =>
                service.EvaluateMeetingPageAsync(new("页面测试", first, witness, null, DateTimeOffset.UnixEpoch,
                    DateTimeOffset.UnixEpoch.AddMinutes(1), true), default);
            Assert.False(await Check(null));
            Assert.False(await Check(first));
            Assert.False(await Check(Turn(500)));
            Assert.False(await Check(Turn(30000)));
            Assert.False(await Check(second with { ExpectedSourceSha256 = new string('0', 64) }));
            Assert.Equal("第 2 段（核验样本）的音频与转写时不一致", (await service.LearningEventsAsync())[0].Result);
            Assert.False(await Check(second with { RecordingId = Guid.NewGuid() }));
            Assert.False(await Check(other));
            Assert.Empty(await service.GetPersonsAsync());
            Assert.True(await Check(second));
            Assert.NotNull((await service.LearningEventsAsync())[0].PairScore);
            Assert.False(await service.EvaluateMeetingPageAsync(new("另一位", first, second, null,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(1), true), default));
            Assert.Equal("第 1 段（主样本）与已登记的声音样本区间重叠，不能重复使用", (await service.LearningEventsAsync())[0].Result);
            var person = Assert.Single(await service.GetPersonsAsync());
            var sample = Assert.Single(await service.GetSamplesAsync(person.Id));
            Assert.True(sample.IsMeetingCandidate);
            Assert.Equal(first.Components[0].UtteranceId, Assert.Single(sample.Components).UtteranceId);
            Assert.False(await Check(second));
            Assert.Equal(1, await service.RevokeMeetingPageSamplesAsync(recording, default));
            Assert.True(Assert.Single(await service.GetSamplesAsync(person.Id)).IsPaused);
        }
        finally { root.Delete(recursive: true); }
    }

    [PageVoicesFact]
    public async Task Automatic_sample_is_scoped_to_its_meeting_for_undo_and_cannot_verify_its_own_source()
    {
        var root = Directory.CreateTempSubdirectory("unmute-page-voice-test-");
        try
        {
            var paths = AppPaths.CreateDefault(root.FullName);
            var model = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_MODEL")!;
            var input = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_PAGE_VOICES")!;
            var wave = Path.Combine(root.FullName, "paired.wav");
            short[] Clip(string file) => VoiceQuality.ReadWave(Path.Combine(input, file + ".wav"))[..(9 * 16000)];
            VoiceQuality.WriteWave(wave, [.. Clip("first"), .. new short[16000], .. Clip("second")]);
            const long start = 0, end = 9000;
            var recording = Guid.NewGuid();
            var chunk = Guid.NewGuid();
            var coverage = new TimeRange(start, end);
            var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(wave)));
            var request = new VoiceEnrollmentRequest(Guid.Empty, recording, chunk, wave, [coverage], false)
            {
                FromAssignment = true,
                ExpectedSourceSha256 = hash,
                Components = [new(Guid.NewGuid(), recording, "Computer", 0, start, end, start, end, "meeting-page:Feishu", false)]
            };
            Guid autoPersonId;
            using (var voice = new LocalVoiceService(paths, new() { VoiceModelPath = model }))
            {
                var manual = await voice.CreatePersonAsync("人工档案");
                var other = request with
                {
                    Ranges = [new(end + 1000, end + 10000)],
                    Components = [new(Guid.NewGuid(), recording, "Computer", 0, end + 1000, end + 10000,
                        end + 1000, end + 10000, "meeting-page:Feishu", false)]
                };
                Task<bool> Learn(string name) => voice.EvaluateMeetingPageAsync(new(name, request, other, null,
                    DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(2), true), default);
                Assert.False(await Learn(manual.Name));
                Assert.True(await Learn("页面档案"));
                Assert.False(await Learn("页面档案"));
                var pagePerson = Assert.Single(await voice.GetPersonsAsync(), person => person.Id != manual.Id);
                autoPersonId = pagePerson.Id;
                var sample = Assert.Single(await voice.GetSamplesAsync(autoPersonId));
                Assert.True(sample.FromAutomaticMeetingPage);
                Assert.True(sample.IsMeetingCandidate);
                Assert.Equal("meeting-page:Feishu", Assert.Single(sample.Components).ConfirmationBasis);
                using (var legacyRead = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = paths.VoiceDatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
                {
                    legacyRead.Open();
                    using var command = legacyRead.CreateCommand();
                    command.CommandText = "SELECT COUNT(*) FROM voice_samples WHERE is_paused=0";
                    Assert.Equal(0L, command.ExecuteScalar());
                }
                var match = await voice.MatchAsync(new(recording, chunk, wave, "source", [coverage]));
                Assert.Null(match.PersonId);
                Assert.Null(match.AdvisoryPersonId);
                var otherMeetingMatch = await voice.MatchAsync(new(Guid.NewGuid(), chunk, wave, "future", [coverage]));
                Assert.Null(otherMeetingMatch.PersonId);
                Assert.Equal(0, await voice.RevokeMeetingPageSamplesAsync(Guid.NewGuid(), default));
                Assert.Equal(1, await voice.RevokeMeetingPageSamplesAsync(recording, default));
                Assert.Equal(0, await voice.RevokeMeetingPageSamplesAsync(recording, default));
                Assert.True(Assert.Single(await voice.GetSamplesAsync(autoPersonId)).IsPaused);
                Assert.True(File.Exists(sample.AudioPath));
                Assert.Contains(await voice.GetPersonsAsync(), person => person.Id == manual.Id);
                var correction = await voice.RegisterConfirmedSampleAsync(request with
                {
                    PersonId = manual.Id,
                    UserConfirmed = true,
                    Components = request.Components.Select(part => part with { ConfirmationBasis = "manual-lines" }).ToArray()
                });
                Assert.True(correction.Added);
                Assert.False(correction.Sample.FromAutomaticMeetingPage);
                Assert.False(correction.Sample.IsPaused);
            }
            using (var reopened = new LocalVoiceService(paths, new() { VoiceModelPath = model }))
                Assert.True(Assert.Single(await reopened.GetSamplesAsync(autoPersonId)).IsPaused);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = paths.VoiceDatabasePath, Pooling = false }.ToString());
            db.Open();
            using var version = db.CreateCommand();
            version.CommandText = "PRAGMA user_version";
            Assert.Equal(3L, version.ExecuteScalar());
            version.CommandText = "SELECT user_confirmed FROM voice_samples WHERE user_confirmed=0";
            Assert.Equal(0L, version.ExecuteScalar());
        }
        finally { root.Delete(recursive: true); }
    }
}
