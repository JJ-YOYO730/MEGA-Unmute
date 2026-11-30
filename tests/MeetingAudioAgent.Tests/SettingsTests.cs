using MeetingAudioAgent.Core.Settings;
namespace MeetingAudioAgent.Tests;
public sealed class SettingsTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "meeting-tests-" + Guid.NewGuid());
    [Fact] public void Settings_roundtrip_and_credentials_are_protected()
    {
        var service = new SettingsService(AppPaths.CreateDefault(root));
        service.Save(new AppSettings { ApiBaseUrl = "https://asr.invalid", InputDirectories = [root], StableSeconds = 125 });
        service.SaveApiKey("test-only-secret-xyz");
        Assert.Equal(125, service.Load().StableSeconds);
        Assert.Equal("test-only-secret-xyz", service.LoadApiKey());
        Assert.DoesNotContain("test-only-secret-xyz", File.ReadAllText(service.Paths.SettingsPath));
        Assert.DoesNotContain("test-only-secret-xyz", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(service.Paths.CredentialPath)));
    }
    [Fact] public void Default_path_belongs_to_local_application_data() => Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppPaths.CreateDefault().DataRoot);
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
