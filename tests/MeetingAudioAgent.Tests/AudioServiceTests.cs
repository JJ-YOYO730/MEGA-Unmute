using MeetingAudioAgent.Core.Audio;
namespace MeetingAudioAgent.Tests;
public sealed class AudioServiceTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "pcm-tests-" + Guid.NewGuid());
    [Theory][InlineData(1,1)][InlineData(3840000,1)][InlineData(3840001,2)][InlineData(8000123,3)]
    public void Split_preserves_every_sample_without_rounding(long samples, int count)
    {
        Directory.CreateDirectory(root); var file = Path.Combine(root,"in.wav");
        var bytes = new byte[checked((int)samples * 2)]; new Random(11).NextBytes(bytes);
        WavePcm.Write(file, new(16000,1,16,bytes));
        var parts = WavePcm.Split(file,Path.Combine(root,"parts"));
        Assert.Equal(count,parts.Count); Assert.Equal(samples,parts.Sum(p=>p.SampleCount));
        Assert.All(parts,p=>Assert.InRange(p.SampleCount,1,3840000));
        Assert.Equal(bytes,parts.SelectMany(p=>WavePcm.Read(p.Path).Data).ToArray());
        for(var i=1;i<parts.Count;i++) Assert.Equal(parts[i-1].StartSample+parts[i-1].SampleCount,parts[i].StartSample);
    }
    [Fact] public void Empty_pcm_is_rejected() { Directory.CreateDirectory(root); Assert.Throws<InvalidDataException>(()=>WavePcm.Write(Path.Combine(root,"empty.wav"),new(16000,1,16,[]))); }
    [Fact] public async Task Prepared_pcm_uses_exact_copy_and_needs_no_ffmpeg()
    {
        Directory.CreateDirectory(root);var file=Path.Combine(root,"fixture.wav");var data=new byte[32000];new Random(17).NextBytes(data);WavePcm.Write(file,new(16000,1,16,data));
        var r=new MeetingAudioAgent.Core.Domain.Recording(Guid.NewGuid(),"fixture","hash",file,"cfg",MeetingAudioAgent.Core.Domain.RecordingState.Ready);
        var parts=await new AudioService(MeetingAudioAgent.Core.Settings.AppPaths.CreateDefault(Path.Combine(root,"data")),new()).PrepareAsync(r);Assert.Equal(data,WavePcm.Read(Assert.Single(parts).WavPath).Data);Assert.Equal(16000,parts[0].SampleCount);
    }
    public void Dispose() { if(Directory.Exists(root)) Directory.Delete(root,true); }
}
