using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Voice;
using Xunit;

namespace MeetingAudioAgent.Voice.Tests;
public class ModelAvailabilityTests
{
    [Fact] public async Task ExplicitMissingModelIsUnavailableAndDoesNotProduceMatch()
    {
        var root = Path.Combine(Path.GetTempPath(),"MeetingAudioAgent-VoiceTests",Guid.NewGuid().ToString("N"));
        using var service = new LocalVoiceService(new(root),new() { VoiceModelPath = Path.Combine(root,"missing.onnx") });
        var status = await service.GetStatusAsync();
        Assert.False(status.Available); Assert.Contains("未安装",status.Message);
        var result = await service.MatchAsync(new(Guid.NewGuid(),Guid.NewGuid(),"missing.wav","scope",[new(0,5000)]));
        Assert.Null(result.PersonId); Assert.Null(result.BestScore); Assert.Contains("未安装",result.Reason);
    }
    [Fact] public async Task CorruptedModelIsRejectedBeforeNativeLoading()
    {
        var root = Path.Combine(Path.GetTempPath(),"MeetingAudioAgent-VoiceTests",Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var path = Path.Combine(root,"broken.onnx"); await File.WriteAllTextAsync(path,"not an ONNX model");
        using var service = new LocalVoiceService(new(root),new() { VoiceModelPath = path });
        var status = await service.GetStatusAsync();
        Assert.False(status.Available); Assert.Contains("校验",status.Message);
    }
    [Fact] public void QualityRejectsUnknownOverlapTooShortAndSilentRanges()
    {
        var pcm = new short[16000*6];
        Assert.Throws<VoiceQualityException>(() => VoiceQuality.Select(pcm,[new(null,1000)]));
        Assert.Throws<VoiceQualityException>(() => VoiceQuality.Select(pcm,[new(0,4000,true)]));
        Assert.Throws<VoiceQualityException>(() => VoiceQuality.Select(pcm,[new(0,4000),new(3000,5000)]));
        Assert.Throws<VoiceQualityException>(() => VoiceQuality.Select(pcm,[new(0,100)]));
        Assert.Throws<VoiceQualityException>(() => VoiceQuality.Select(pcm,[new(0,5000)]));
    }
}
