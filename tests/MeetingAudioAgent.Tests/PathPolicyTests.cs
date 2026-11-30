using System.Diagnostics;
using MeetingAudioAgent.Core.Intake;
using MeetingAudioAgent.Core.Settings;
namespace MeetingAudioAgent.Tests;
public sealed class PathPolicyTests:IDisposable
{
    readonly string root=Path.Combine(Path.GetTempPath(),"path-policy-"+Guid.NewGuid());
    string? junction;
    [Fact] public void Ancestor_junction_resolves_existing_and_future_descendants_and_prevents_cache_rescan()
    {
        Directory.CreateDirectory(root);var actual=Path.Combine(root,"actual");var nested=Path.Combine(actual,"cache","nested");Directory.CreateDirectory(nested);File.WriteAllText(Path.Combine(nested,"excluded.wav"),"fixture");
        junction=Path.Combine(root,"alias");var psi=new ProcessStartInfo("cmd.exe"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=true};psi.ArgumentList.Add("/c");psi.ArgumentList.Add("mklink");psi.ArgumentList.Add("/J");psi.ArgumentList.Add(junction);psi.ArgumentList.Add(actual);using var process=Process.Start(psi)!;process.WaitForExit();Assert.Equal(0,process.ExitCode);
        Assert.Equal(PathPolicy.Normalize(nested),PathPolicy.Normalize(Path.Combine(junction,"cache","nested")));Assert.True(PathPolicy.IsWithin(Path.Combine(junction,"cache","future","piece.wav"),Path.Combine(actual,"cache")));
        var paths=AppPaths.CreateDefault(actual);var intake=new RecordingIntake(paths,new(){InputDirectories=[Path.Combine(junction,"cache","nested")],OutputDirectory=Path.Combine(root,"out")});Assert.Empty(intake.Discover());Assert.Equal(paths.DataRoot,AppPaths.CreateDefault(actual+Path.DirectorySeparatorChar).DataRoot);
    }
    [Fact] public void Drive_root_retains_its_separator() { var drive=Path.GetPathRoot(Path.GetFullPath(root))!;Assert.Equal(drive,PathPolicy.Normalize(drive));Assert.Equal(drive,AppPaths.CreateDefault(drive).DataRoot); }
    public void Dispose(){if(junction is not null&&Directory.Exists(junction))Directory.Delete(junction);if(Directory.Exists(root))Directory.Delete(root,true);}
}
