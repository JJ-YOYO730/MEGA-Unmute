using System.Security.Cryptography;

namespace MeetingAudioAgent.Voice;

public static class ModelManifest
{
    public const string FileName = "3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx";
    public const string Sha256 = "f682b514c05d947ee3fa91cd6ec6c5c7543479a128373fa29b1faedccd21fd11";
    public const string Version = "campplus-zh-cn-16k-f682b514c05d947e-sherpa2.0.1";
    public const string Source = "https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/" + FileName;
    public static string ResolvePath(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath)) return Path.GetFullPath(configuredPath);
        var bundled = Path.Combine(AppContext.BaseDirectory,"models",FileName);
        if (File.Exists(bundled)) return bundled;
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName,"assets","models",FileName);
                if (File.Exists(candidate)) return candidate;
            }
        return bundled;
    }
    public static bool Verify(string path)
    {
        using var input = File.OpenRead(path);
        return string.Equals(Convert.ToHexStringLower(SHA256.HashData(input)),Sha256,StringComparison.Ordinal);
    }
}
