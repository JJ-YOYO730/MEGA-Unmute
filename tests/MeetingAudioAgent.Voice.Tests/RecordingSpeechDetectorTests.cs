using System.Buffers.Binary;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Settings;
using Xunit;

namespace MeetingAudioAgent.Voice.Tests;

public sealed class RecordingSpeechDetectorTests
{
    [Fact]
    public async Task SteadyToneAndSilenceDoNotMeetTheSpeechThreshold()
    {
        var root = Path.Combine(Path.GetTempPath(), "Unmute-Vad-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(root, "synthetic-tone.wav");
        try
        {
            const int rate = 16_000;
            var samples = new byte[64 * rate * sizeof(short)];
            for (var index = 0; index < 20 * rate; index++)
                BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(index * 2),
                    (short)(4_000 * Math.Sin(2 * Math.PI * 180 * index / rate)));
            WavePcm.Write(file, new(rate, 1, 16, samples));
            var detector = new LocalRecordingSpeechDetector(new(root), new AppSettings());
            Assert.True(await detector.CountSpeechAsync(file, 10_000) < 10_000);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [RealAudioFact]
    public async Task SyntheticVoiceReachesMinimumOnAThirdChannel()
    {
        var input = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_WAV")!;
        var root = Path.Combine(Path.GetTempPath(), "Unmute-Vad-" + Guid.NewGuid().ToString("N"));
        var rightPath = Path.Combine(root, "synthetic-multichannel.wav");
        try
        {
            var mono = WavePcm.Read(input);
            Assert.Equal(1, mono.Channels);
            var channels = 3;
            var interleaved = new byte[mono.Data.Length * channels];
            for (var offset = 0; offset < mono.Data.Length; offset += sizeof(short))
                mono.Data.AsSpan(offset, sizeof(short)).CopyTo(interleaved.AsSpan(offset * channels + 2 * sizeof(short)));
            WavePcm.Write(rightPath, mono with { Data = interleaved, Channels = channels });
            var detector = new LocalRecordingSpeechDetector(new(root), new AppSettings());
            Assert.True(await detector.CountSpeechAsync(input, 10_000) >= 10_000);
            Assert.True(await detector.CountSpeechAsync(rightPath, 10_000) >= 10_000);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
