using System.Diagnostics;
using System.Text.Json;
using MeetingAudioAgent.Core.Settings;
using Xunit;

namespace MeetingAudioAgent.Voice.Tests;

public sealed class RealModelFactAttribute : FactAttribute
{
    public RealModelFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_MODEL")))
            Skip = "Set MEETING_AUDIO_AGENT_TEST_MODEL to explicitly select the verified local model.";
    }
}
public sealed class RealAudioFactAttribute : FactAttribute
{
    public RealAudioFactAttribute()
    {
        if (new[] { "MEETING_AUDIO_AGENT_TEST_MODEL","MEETING_AUDIO_AGENT_TEST_WAV","MEETING_AUDIO_AGENT_TEST_START_MS","MEETING_AUDIO_AGENT_TEST_END_MS" }.Any(x => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(x))))
            Skip = "Explicitly select local model, audio and reliable single-speaker range for this integration test.";
    }
}
public class RealModelSmokeTests
{
    [RealModelFact] public void MissingNativeModelReturnsControlledErrorInsteadOfDereferencingNull()
    {
        var path = Path.Combine(Path.GetTempPath(),"不存在的模型_"+Guid.NewGuid().ToString("N")+".onnx");
        var error = Assert.Throws<InvalidOperationException>(() => new CampPlusExtractor(path));
        Assert.Contains("未创建",error.Message);
    }
    [RealModelFact]
    public async Task Idle_cpu_model_is_released_and_reloads_without_touching_people()
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingAudioAgent-IdleSmoke", Guid.NewGuid().ToString("N"));
        using var service = new LocalVoiceService(new AppPaths(root),
            new AppSettings { VoiceModelPath = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_MODEL") },
            TimeSpan.FromMilliseconds(300));
        var person = await service.CreatePersonAsync("本地测试");
        Assert.True((await service.GetStatusAsync()).Available);
        Assert.True(service.IsModelLoaded);
        var timeout = Stopwatch.StartNew();
        while (service.IsModelLoaded && timeout.Elapsed < TimeSpan.FromSeconds(10))
        {
            Assert.Equal(person.Id, Assert.Single(await service.GetPersonsAsync()).Id);
            await Task.Delay(35);
        }
        Assert.False(service.IsModelLoaded);
        var statuses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => service.GetStatusAsync()));
        Assert.All(statuses, status => Assert.True(status.Available));
        Assert.Equal(person.Id, Assert.Single(await service.GetPersonsAsync()).Id);
        service.Dispose();
        Assert.False(service.IsModelLoaded);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.GetStatusAsync());
    }

    [RealModelFact] public async Task PinnedModelLoadsWithRealNativeCpuRuntime()
    {
        var root = Path.Combine(Path.GetTempPath(),"MeetingAudioAgent-ModelSmoke",Guid.NewGuid().ToString("N"));
        using var service = new LocalVoiceService(new AppPaths(root),new AppSettings { VoiceModelPath = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_MODEL") });
        var status = await service.GetStatusAsync(); Assert.True(status.Available,status.Message); Assert.Equal(ModelManifest.Version,status.ModelVersion);
    }

    [RealAudioFact] public void PinnedModelExtractsFiniteUnitEmbeddingFromExplicitlySelectedAudio()
    {
        var model = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_MODEL")!;
        var path = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_WAV")!;
        var start = long.Parse(Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_START_MS")!);
        var end = long.Parse(Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_END_MS")!);
        Assert.True(ModelManifest.Verify(model));
        var selected = VoiceQuality.Select(VoiceQuality.ReadWave(path),[new(start,end)]);
        var timer = Stopwatch.StartNew(); using var extractor = new CampPlusExtractor(model); var loadMs = timer.ElapsedMilliseconds;
        timer.Restart(); var vector = extractor.Extract(selected.Samples); var extractionMs = timer.ElapsedMilliseconds;
        Assert.Equal(extractor.Dimensions,vector.Length); Assert.All(vector,x => Assert.True(float.IsFinite(x)));
        Assert.InRange(vector.Sum(x => x*(double)x),.9999,1.0001);
        var output = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_REPORT");
        if (!string.IsNullOrWhiteSpace(output))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
            File.WriteAllText(output,JsonSerializer.Serialize(new { ModelVersion=ModelManifest.Version,ModelSha256=ModelManifest.Sha256,RuntimeVersion="2.0.1",Provider="cpu",Dimensions=vector.Length,LoadMs=loadMs,ExtractionMs=extractionMs,StartMs=start,EndMs=end,selected.Rms,selected.EffectiveVoiceMs,selected.ClippedRatio,VectorNorm=Math.Sqrt(vector.Sum(x => x*(double)x)),Scope="Technical embedding smoke; no identity accuracy claim and no production registration." },new JsonSerializerOptions { WriteIndented=true }));
        }
    }

    [RealAudioFact] public async Task RealAnonymousSamplesPersistBackupMergeAndDeleteWithHeldOutComparisons()
    {
        // These are anonymous ASR groups in an explicitly authorized technical fixture.
        // They are not a claim of a human-confirmed real-world identity or accuracy.
        var model = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_MODEL")!;
        var wave = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_WAV")!;
        var root = Path.Combine(Path.GetTempPath(),"MeetingAudioAgent-RealVoice",Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root); var settings = new AppSettings { VoiceModelPath=model };
        var comparisons = new List<object>(); var recordingId = Guid.NewGuid(); var chunkId = Guid.NewGuid();
        Guid a; Guid b; string aAudio; string bAudio; Guid sampleA;
        try
        {
            using (var service = new LocalVoiceService(paths,settings))
            {
                a = (await service.CreatePersonAsync("技术对照A")).Id;
                b = (await service.CreatePersonAsync("技术对照B")).Id;
                var sa = await service.RegisterSampleAsync(new(a,recordingId,chunkId,wave,[new(16400,20560)],true));
                var sb = await service.RegisterSampleAsync(new(b,recordingId,chunkId,wave,[new(8320,12560)],true));
                aAudio=sa.AudioPath; bAudio=sb.AudioPath; sampleA=sa.Id;
                Assert.True(File.Exists(sa.AudioPath)); Assert.True(File.Exists(sb.AudioPath));
                Assert.Equal(recordingId,sa.RecordingId); Assert.Contains(VoiceQuality.Version,sa.PreprocessingVersion);
                var tests = new[] { (Group:"A",Start:28000L,End:31440L,Expected:a),(Group:"A",Start:70560L,End:78560L,Expected:a),
                    (Group:"A",Start:100480L,End:104880L,Expected:a),(Group:"B",Start:13200L,End:16400L,Expected:b),
                    (Group:"B",Start:81920L,End:85120L,Expected:b),(Group:"B",Start:200880L,End:204720L,Expected:b) };
                foreach (var test in tests)
                {
                    var timer=Stopwatch.StartNew();
                    var result=await service.MatchAsync(new(recordingId,chunkId,wave,"fixture/"+test.Group,[new(test.Start,test.End)]));
                    comparisons.Add(new { AnonymousAsrGroup=test.Group,StartMs=test.Start,EndMs=test.End,Predicted=result.PersonId==a?"A":result.PersonId==b?"B":"unknown",MatchesAnonymousAsrGroup=result.PersonId==test.Expected,result.BestScore,result.SecondScore,result.Reason,ElapsedMs=timer.ElapsedMilliseconds });
                }
                var zip = Path.Combine(root,"voices.zip"); await service.BackupAsync(zip);
                using var archive=System.IO.Compression.ZipFile.OpenRead(zip);
                foreach(var info in new[] { sa,sb })
                {
                    var entry=archive.GetEntry("voice-samples/"+Path.GetFileName(info.AudioPath)); Assert.NotNull(entry);
                    using var source=entry.Open(); using var buffer=new MemoryStream(); await source.CopyToAsync(buffer);
                    Assert.Equal(await File.ReadAllBytesAsync(info.AudioPath),buffer.ToArray());
                }
            }
            using(var service=new LocalVoiceService(paths,settings))
            {
                Assert.Equal(2,(await service.GetPersonsAsync()).Count);
                Assert.Single(await service.GetSamplesAsync(a)); Assert.Single(await service.GetSamplesAsync(b));
                await service.RemoveSampleAsync(sampleA); Assert.False(File.Exists(aAudio));
                Assert.Empty(await service.GetSamplesAsync(a));
                // B is now the only registered profile. This measures the unregistered A case;
                // it remains a technical result and does not assert the operating threshold is calibrated.
                var unknown=await service.MatchAsync(new(recordingId,chunkId,wave,"fixture/unregistered-A",[new(28000,31440)]));
                comparisons.Add(new { AnonymousAsrGroup="unregistered A",StartMs=28000,EndMs=31440,Predicted=unknown.PersonId==b?"B":"unknown",unknown.BestScore,unknown.SecondScore,unknown.Reason });
                await service.MergePersonsAsync(b,a); Assert.Single(await service.GetPersonsAsync());
                Assert.Equal(a,(await service.GetSamplesAsync(a)).Single().PersonId);
                await service.DeletePersonAsync(a); Assert.False(File.Exists(bAudio)); Assert.Empty(await service.GetPersonsAsync());
            }
            var report=Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_REPORT");
            if(!string.IsNullOrWhiteSpace(report)) File.WriteAllText(Path.ChangeExtension(report,"comparison.json"),JsonSerializer.Serialize(new { Scope="Anonymous ASR group technical comparison; no human listening labels; no real identity accuracy claim.",Model=ModelManifest.Version,Threshold=settings.VoiceMatchThreshold,Margin=settings.VoiceMatchMargin,ThresholdStatus="Uncalibrated configurable engineering defaults",Train=new[] { new { Group="A",StartMs=16400,EndMs=20560 },new { Group="B",StartMs=8320,EndMs=12560 } },Comparisons=comparisons,PersistenceAndBackupAndDeletionPassed=true },new JsonSerializerOptions { WriteIndented=true }));
        }
        finally { if(Directory.Exists(root))Directory.Delete(root,true); }
    }
}
