using System.Net;
using System.Text.Json;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
namespace MeetingAudioAgent.Tests;
public sealed class AsrPolicyTests
{
    [Fact] public async Task Native_request_uses_nonstreaming_mono_wav_and_runtime_credential()
    {
        var root=Path.Combine(Path.GetTempPath(),"http-test-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try{var paths=AppPaths.CreateDefault(root);var service=new SettingsService(paths);service.SaveApiKey("fake-key-only");var file=Path.Combine(root,"fixture.wav");WavePcm.Write(file,new(16000,1,16,new byte[3200]));
        var handler=new Handler(async request=>{Assert.Equal("asr.invalid",request.RequestUri!.Host);Assert.EndsWith("/api/v1/services/aigc/multimodal-generation/generation",request.RequestUri.AbsolutePath);Assert.Equal("fake-key-only",request.Headers.Authorization!.Parameter);Assert.Equal("disable",request.Headers.GetValues("X-DashScope-SSE").Single());using var json=JsonDocument.Parse(await request.Content!.ReadAsStringAsync());Assert.True(json.RootElement.GetProperty("parameters").GetProperty("speaker_diarization_enabled").GetBoolean());Assert.Equal("wav",json.RootElement.GetProperty("parameters").GetProperty("format").GetString());Assert.StartsWith("data:audio/wav;base64,",json.RootElement.GetProperty("input").GetProperty("messages")[0].GetProperty("content")[0].GetProperty("input_audio").GetProperty("data").GetString());return new(HttpStatusCode.TooManyRequests){Content=new StringContent("{\"code\":\"Throttled\"}"),Headers={RetryAfter=new(TimeSpan.FromSeconds(7))}};});
        var client=new DashScopeClient(new(){ApiBaseUrl="https://asr.invalid"},service,new HttpClient(handler));var response=await client.TranscribeAsync(new(new(Guid.NewGuid(),Guid.NewGuid(),0,"cfg",file,0,1600,16000,"hash")));Assert.Equal(429,response.StatusCode);Assert.Equal(TimeSpan.FromSeconds(7),response.RetryAfter);
        }finally{Directory.Delete(root,true);}
    }
    [Fact] public async Task Reflected_credentials_and_audio_payload_are_redacted_before_persistence_or_export()
    {
        var root=Path.Combine(Path.GetTempPath(),"redact-test-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try
        {
            const string key="fake-reflected-secret-987";var paths=AppPaths.CreateDefault(root);var service=new SettingsService(paths);service.SaveApiKey(key);var wav=Path.Combine(root,"fixture.wav");WavePcm.Write(wav,new(16000,1,16,new byte[3200]));
            var handler=new Handler(_=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("{\"output\":{\"text\":\"fixture "+key+"\",\"audio\":\"data:audio/wav;base64,QUFBQUFBQUFB\"}}") }));
            var client=new DashScopeClient(new(){ApiBaseUrl="https://asr.invalid"},service,new HttpClient(handler));var chunk=new Chunk(Guid.NewGuid(),Guid.NewGuid(),0,"cfg",wav,0,1600,16000,"hash");var result=await client.TranscribeAsync(new(chunk));
            Assert.DoesNotContain(key,result.RawJson);Assert.DoesNotContain("QUFBQUFBQUFB",result.RawJson);
            var raw=Path.Combine(root,"saved-response.json");MeetingAudioAgent.Core.AtomicFile.WriteAllText(raw,result.RawJson);var parsed=AsrResponseParser.Parse(result.RawJson,chunk);var document=new TranscriptDocument(new(chunk.RecordingId,"fixture",RecordingState.Completed,null,null,null,1,1,null),[],parsed.Utterances,new Dictionary<Guid,string>());
            var exported=MeetingAudioAgent.Core.Export.ExportService.Export(document,ExportFormat.Json,Path.Combine(root,"export.json"));Assert.DoesNotContain(key,File.ReadAllText(raw));Assert.DoesNotContain(key,File.ReadAllText(exported.Path));Assert.Contains("REDACTED",result.RawJson);
        }
        finally{Directory.Delete(root,true);}
    }
    internal sealed class Handler(Func<HttpRequestMessage,Task<HttpResponseMessage>> send):HttpMessageHandler { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)=>send(request); }
}
