using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Export;
namespace MeetingAudioAgent.Tests;
public sealed class ExportServiceTests
{
    [Fact]
    public void Transcript_uses_local_clock_across_midnight_and_preserves_subtitle_offsets()
    {
        var root = Directory.CreateTempSubdirectory("export-clock-");
        try
        {
            var id = Guid.NewGuid();
            var chunk = Guid.NewGuid();
            var document = new TranscriptDocument(new(id, "fixture", RecordingState.Completed, null, null, null, 1, 1, null), [],
                [new(Guid.NewGuid(), id, chunk, 0, "核对时间。", null, "0", 2500, 3500, 2500, 3500),
                 new(Guid.NewGuid(), id, chunk, 1, "待核对。", null, "0", 4000, 5000, 4000, 5000, TimingWarning: "时间待核对")],
                new Dictionary<Guid, string>())
            {
                MeetingStartUtc = new DateTimeOffset(2026, 11, 17, 15, 59, 58, TimeSpan.Zero),
                MeetingTimeZoneId = "Asia/Shanghai"
            };
            var text = ExportService.Export(document, ExportFormat.Txt, Path.Combine(root.FullName, "clock.txt"));
            Assert.Contains("会议开始 2026-11-17 23:59:58 +08:00", File.ReadAllText(text.Path));
            Assert.Contains("[2026-11-18 00:00:00.500 +08:00]", File.ReadAllText(text.Path));
            Assert.Contains("[+00:00:04]", File.ReadAllText(text.Path));
            var srt = ExportService.Export(document, ExportFormat.Srt, Path.Combine(root.FullName, "clock.srt"));
            Assert.Contains("00:00:02,500 --> 00:00:03,500", File.ReadAllText(srt.Path));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact] public void Srt_formats_hours_and_skips_unknown_alignment_while_json_preserves_edits()
    {
        var root=Path.Combine(Path.GetTempPath(),"export-test-"+Guid.NewGuid());Directory.CreateDirectory(root);
        try{var id=Guid.NewGuid();var person=Guid.NewGuid();var utterances=new Utterance[]{new(Guid.NewGuid(),id,Guid.NewGuid(),0,"original","edited","0",3661000,3662000,1000,2000,ManualPersonId:person,IdentitySource:IdentitySource.Manual,IsLocked:true),new(Guid.NewGuid(),id,Guid.NewGuid(),1,"unaligned",null,null,null,null,null,null)};
        var document=new TranscriptDocument(new(id,"fixture",RecordingState.Partial,null,null,null,1,2,null),[],utterances,new Dictionary<Guid,string>{{person,"fixture person"}});
        var srt=ExportService.Export(document,ExportFormat.Srt,Path.Combine(root,"result.srt"));Assert.Equal(1,srt.WrittenUtterances);Assert.Single(srt.Warnings);var text=File.ReadAllText(srt.Path);Assert.Contains("01:01:01,000 --> 01:01:02,000",text);Assert.Contains("fixture person",text);Assert.Contains("edited",text);Assert.DoesNotContain("unaligned",text);
        var json=ExportService.Export(document,ExportFormat.Json,Path.Combine(root,"result.json"));text=File.ReadAllText(json.Path);Assert.Contains("original",text);Assert.Contains("edited",text);Assert.Contains("Manual",text);Assert.Contains("unaligned",text);
        }finally{Directory.Delete(root,true);}
    }
}
