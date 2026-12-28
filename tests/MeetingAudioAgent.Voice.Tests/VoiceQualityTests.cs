using MeetingAudioAgent.Core.Contracts;
using Xunit;

namespace MeetingAudioAgent.Voice.Tests;
public class VoiceQualityTests
{
    private static short[] Tone(int seconds) => Enumerable.Range(0,16000*seconds).Select(i => (short)(Math.Sin(i*2*Math.PI*220/16000)*9000)).ToArray();

    /// <summary>Quiet "speech": 1.5 s voiced bursts at the given amplitude, 0.5 s pauses with a faint hiss.</summary>
    private static short[] QuietSpeech(int seconds, double amplitude)
    {
        var random = new Random(7);
        return Enumerable.Range(0, 16000 * seconds).Select(i => i % 32000 < 24000
            ? (short)(Math.Sin(i * 2 * Math.PI * 220 / 16000) * amplitude)
            : (short)random.Next(-4, 5)).ToArray();
    }

    [Fact]
    public void Small_turn_allocates_for_its_own_samples_and_does_not_mutate_the_input()
    {
        var pcm = Tone(5);
        var original = pcm.ToArray();
        var ranges = new TimeRange[] { new(555, 3555) };
        _ = VoiceQuality.Select(pcm, ranges);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var selected = VoiceQuality.Select(pcm, ranges);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(bytes, 1, 600000);
        Assert.Equal(3 * VoiceQuality.SampleRate, selected.Pcm.Length);
        Assert.Equal(pcm.AsSpan(555 * 16, 3000 * 16).ToArray(), selected.Pcm);
        Assert.True(original.AsSpan().SequenceEqual(pcm));
    }

    [Fact]
    public void Selection_cap_keeps_source_offsets_and_unmodified_pcm_for_noncontiguous_audio()
    {
        var pcm = Tone(70);
        var selected = VoiceQuality.Select(pcm, [new(40000, 70000), new(111, 35333)]);
        Assert.Equal(new TimeRange[] { new(111, 35333), new(40000, 64778) }, selected.UsedRanges);
        Assert.Equal(60 * VoiceQuality.SampleRate, selected.Pcm.Length);
        Assert.True(selected.Pcm.AsSpan(0, 35222 * 16).SequenceEqual(pcm.AsSpan(111 * 16, 35222 * 16)));
        Assert.True(selected.Pcm.AsSpan(35222 * 16).SequenceEqual(pcm.AsSpan(40000 * 16, 24778 * 16)));
    }

    [Fact]
    public void Pcm_round_trip_keeps_little_endian_signed_values_and_rejects_truncation()
    {
        var root = Directory.CreateTempSubdirectory("quality-pcm-");
        try
        {
            var path = Path.Combine(root.FullName, "turn.wav");
            short[] samples = [short.MinValue, -1, 0, 1, 256, short.MaxValue];
            VoiceQuality.WriteWave(path, samples);
            Assert.Equal(new byte[] { 0, 128, 255, 255, 0, 0, 1, 0, 0, 1, 255, 127 }, File.ReadAllBytes(path)[44..]);
            Assert.Equal(samples, VoiceQuality.ReadWave(path));
            using (var stream = File.OpenWrite(path)) stream.SetLength(stream.Length - 1);
            Assert.Throws<VoiceQualityException>(() => VoiceQuality.ReadWave(path));
        }
        finally { root.Delete(true); }
    }

    [Fact] public void AudioThatAlreadyPassesIsNeverRescaled()
    {
        var original = Tone(4);
        var selected = VoiceQuality.Select(original, [new(0, 4000)]);
        Assert.Equal(1, selected.Gain);
        Assert.Equal(original, selected.Pcm);
    }

    [Fact] public void QuietSpeechIsLevelMatchedInsteadOfRejected()
    {
        var quiet = QuietSpeech(6, 100);   // about -50 dBFS: rejected before level matching
        var selected = VoiceQuality.Select(quiet, [new(0, 6000)], minimumDurationMs: 2500);
        Assert.InRange(selected.Gain, 10, VoiceQuality.MaximumQuietGain);
        Assert.True(selected.Rms >= .005);
    }

    [Fact] public void SteadyQuietSoundWithoutSpeechContrastIsStillRejected()
    {
        var hum = Enumerable.Range(0, 16000 * 4).Select(i => (short)(Math.Sin(i * 2 * Math.PI * 220 / 16000) * 100)).ToArray();
        Assert.Throws<VoiceQualityException>(() => VoiceQuality.Select(hum, [new(0, 4000)]));
        var silence = new short[16000 * 4];
        Assert.Throws<VoiceQualityException>(() => VoiceQuality.Select(silence, [new(0, 4000)]));
    }
    [Fact] public void DisjointRangesAreJoinedExactlyAndMetadataKeepsSourceTime()
    {
        var original = Tone(10);
        var selected = VoiceQuality.Select(original,[new(1000,3000),new(6000,8000)]);
        Assert.Equal(original.Skip(16000).Take(32000).Concat(original.Skip(96000).Take(32000)),selected.Pcm);
        Assert.Equal(new TimeRange[] { new(1000,3000),new(6000,8000) },selected.UsedRanges);
        Assert.InRange(selected.Rms,.19,.20);
        Assert.Equal(4000,selected.EffectiveVoiceMs);
    }
    [Fact] public void ShortFragmentsDoNotAccumulateIntoAClearTurn()
    {
        var fragments = Enumerable.Range(0, 30).Select(index => new TimeRange(index * 300, index * 300 + 100)).ToArray();
        Assert.Throws<VoiceQualityException>(() => VoiceQuality.Select(Tone(10), fragments, minimumDurationMs: 2500));
    }

    [Fact]
    public void Clean_1200ms_is_only_accepted_for_meeting_clustering()
    {
        var pcm = Tone(3);
        Assert.Equal(1200, VoiceQuality.SelectForMeetingCluster(pcm, [new(100, 1300)]).EffectiveVoiceMs);
        Assert.Throws<VoiceQualityException>(() => VoiceQuality.SelectForMeetingCluster(pcm, [new(100, 1299)]));
        Assert.Throws<VoiceQualityException>(() => VoiceQuality.SelectForMeetingCluster(pcm, [new(100, 1300, true)]));
        Assert.Throws<VoiceQualityException>(() => VoiceQuality.SelectForMeetingCluster(pcm, [new(0, 600), new(800, 1400)]));
        Assert.Throws<VoiceQualityException>(() => VoiceQuality.SelectForMeetingCluster(new short[pcm.Length], [new(0, 1400)]));
        Assert.Throws<VoiceQualityException>(() => VoiceQuality.Select(pcm, [new(100, 1300)], minimumDurationMs: 2500));
    }

    [Fact] public void LongSilentSpanCannotTurnSeparatedBurstsIntoContinuousVoice()
    {
        var pcm = Tone(10);
        for (var frame = 0; frame < pcm.Length; frame++)
            if (frame % 8000 >= 1600) pcm[frame] = 0;
        Assert.Throws<VoiceQualityException>(() => VoiceQuality.Select(pcm, [new(0, 10_000)], minimumDurationMs: 2500));
    }

    [Fact] public void LongSelectionIsCappedAtSixtySecondsAndRangesDescribeOnlyCopiedSamples()
    {
        var selected = VoiceQuality.Select(Tone(80),[new(5000,75000)]);
        Assert.Equal(16000*60,selected.Pcm.Length); Assert.Equal(new TimeRange(5000,65000),selected.UsedRanges.Single());
    }
    [Fact] public void WaveRoundTripIsBitExactAndTruncatedFileIsRejected()
    {
        var path = Path.GetTempFileName();
        try
        {
            var pcm = Tone(4); VoiceQuality.WriteWave(path,pcm); Assert.Equal(pcm,VoiceQuality.ReadWave(path));
            using(var file = File.OpenWrite(path)) file.SetLength(50);
            Assert.Throws<VoiceQualityException>(() => VoiceQuality.ReadWave(path));
        }
        finally { File.Delete(path); }
    }
}
