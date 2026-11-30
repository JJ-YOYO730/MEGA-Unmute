using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Domain;
namespace MeetingAudioAgent.Tests;
public sealed class RecordingIntakeTests : IDisposable
{
    readonly string root=Path.Combine(Path.GetTempPath(),"intake-test-"+Guid.NewGuid());
    string Make(string name="one.wav") { Directory.CreateDirectory(root); var p=Path.Combine(root,name);File.WriteAllBytes(p,[1,2,3,4]);return p; }
    [Fact] public void Stable_window_is_reset_by_growth_and_writer_is_rejected()
    {
        var file=Make(); var clock=new Clock();var intake=new RecordingIntake(AppPaths.CreateDefault(Path.Combine(root,"cache")),new(){StableSeconds=120},clock);
        Assert.Equal(RecordingState.WaitingStable,intake.Inspect(file).State); clock.Now+=TimeSpan.FromSeconds(119); Assert.Equal(RecordingState.WaitingStable,intake.Inspect(file).State);
        File.AppendAllText(file,"growth");clock.Now+=TimeSpan.FromSeconds(2);Assert.Equal(RecordingState.WaitingStable,intake.Inspect(file).State);
        clock.Now+=TimeSpan.FromSeconds(120);Assert.Equal(RecordingState.Ready,intake.Inspect(file).State);
        using var writer=new FileStream(file,FileMode.Open,FileAccess.Write,FileShare.Read);Assert.NotEqual(RecordingState.Ready,intake.Inspect(file).State);
    }
    [Fact] public void Strict_signal_and_snapshot_bind_to_content_version()
    {
        var file=Make();var intake=new RecordingIntake(AppPaths.CreateDefault(Path.Combine(root,"data")),new(){CompletionPolicy=CompletionPolicy.Strict});
        Assert.Equal(RecordingState.WaitingConfirmation,intake.Inspect(file).State);
        var version=SourceSnapshot.CaptureVersion(file,true);Assert.Equal(RecordingState.Ready,intake.Inspect(file,v=>SourceSnapshot.SameVersion(v,version)).State);
        var copy=SourceSnapshot.Create(version,Path.Combine(root,"snapshot")); Assert.True(SourceSnapshot.Verify(copy.Version));
        File.AppendAllText(file,"changed");Assert.False(SourceSnapshot.Verify(copy.Version));Assert.Equal(RecordingState.WaitingConfirmation,intake.Inspect(file,v=>SourceSnapshot.SameVersion(v,version)).State);
        Assert.Equal(new byte[]{1,2,3,4},File.ReadAllBytes(copy.SnapshotPath));
    }
    [Fact]
    public void Manual_import_accepts_aged_unlocked_audio_but_not_a_file_seen_changing()
    {
        var file = Make();
        var clock = new Clock();
        var oldWrite = clock.Now.UtcDateTime.AddMinutes(-20);
        File.SetLastWriteTimeUtc(file, oldWrite);
        var intake = new RecordingIntake(AppPaths.CreateDefault(Path.Combine(root, "data")), new AppSettings(), clock);
        Assert.Equal(RecordingState.WaitingStable, intake.Inspect(file).State);
        Assert.Equal(RecordingState.Ready, intake.Inspect(file, allowAgedImport: true).State);
        using (new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.Read))
            Assert.Equal(RecordingState.WaitingStable, intake.Inspect(file, allowAgedImport: true).State);
        Assert.Equal(RecordingState.WaitingStable, intake.Inspect(file, allowAgedImport: true).State);
        clock.Now = clock.Now.AddMinutes(2);
        Assert.Equal(RecordingState.Ready, intake.Inspect(file, allowAgedImport: true).State);
    }
    [Fact]
    public void Manual_import_preserves_strict_completion_requirement_for_old_audio()
    {
        var file = Make();
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
        var intake = new RecordingIntake(AppPaths.CreateDefault(Path.Combine(root, "data")), new AppSettings { CompletionPolicy = CompletionPolicy.Strict });
        Assert.Equal(RecordingState.WaitingConfirmation, intake.Inspect(file, allowAgedImport: true).State);
    }
    [Fact]
    public void Explicit_confirmation_bypasses_stability_only_for_the_same_hash()
    {
        var file = Make();
        var intake = new RecordingIntake(AppPaths.CreateDefault(Path.Combine(root, "data")), new AppSettings());
        var version = SourceSnapshot.CaptureVersion(file, true);
        Assert.Equal(RecordingState.Ready, intake.Inspect(file, savedConfirmation: version).State);
        File.WriteAllBytes(file, [9, 3, 2, 1]);
        File.SetLastWriteTimeUtc(file, version.LastWriteUtc.UtcDateTime);
        Assert.Equal(RecordingState.WaitingStable, intake.Inspect(file, savedConfirmation: version).State);
    }
    [Fact] public void Discovery_excludes_outputs_cache_zero_bytes_and_other_extensions()
    {
        var file=Make();Directory.CreateDirectory(Path.Combine(root,"output"));File.WriteAllText(Path.Combine(root,"output","excluded.wav"),"bytes");File.WriteAllText(Path.Combine(root,"note.md"),"fixture");
        var paths=AppPaths.CreateDefault(Path.Combine(root,"data"));paths.EnsureDirectories();File.WriteAllText(Path.Combine(paths.CacheDirectory,"excluded.wav"),"fixture");
        var intake=new RecordingIntake(paths,new(){InputDirectories=[root],OutputDirectory=Path.Combine(root,"output"),StableSeconds=0});Assert.Equal(file,Assert.Single(intake.Discover()));
        File.WriteAllBytes(file,[]);Assert.NotEqual(RecordingState.Ready,intake.Inspect(file).State);
    }
    public void Dispose(){if(Directory.Exists(root))Directory.Delete(root,true);}
    sealed class Clock:TimeProvider { public DateTimeOffset Now=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>Now; }
}
