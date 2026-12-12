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

    [Fact]
    public void Broken_speech_key_can_be_replaced_in_the_same_save_that_changes_destination()
    {
        var service = new SettingsService(AppPaths.CreateDefault(root));
        var settings = new AppSettings { ApiBaseUrl = "https://old.invalid" };
        service.Save(settings);
        File.WriteAllBytes(service.Paths.CredentialPath, [1, 3, 5]);
        Assert.False(service.HasMatchingSpeechKey(settings));
        settings.ApiBaseUrl = "https://new.invalid";
        settings.Workspace = "workspace-b";
        service.SaveWithSpeechApiKey(settings, "replacement-key");
        var reopened = new SettingsService(service.Paths);
        Assert.Equal("https://new.invalid", reopened.Load().ApiBaseUrl);
        Assert.True(reopened.HasMatchingSpeechKey(settings));
        Assert.Equal("replacement-key", reopened.LoadApiKey(settings.ApiBaseUrl, settings.Workspace));
        Assert.Throws<InvalidOperationException>(() => reopened.LoadApiKey("https://old.invalid", ""));
        Assert.Throws<InvalidOperationException>(() => reopened.LoadApiKey(settings.ApiBaseUrl, "workspace-a"));
    }

    [Fact]
    public void Failed_settings_write_restores_the_previous_encrypted_speech_key()
    {
        var service = new SettingsService(AppPaths.CreateDefault(root));
        var settings = new AppSettings { ApiBaseUrl = "https://old.invalid" };
        service.SaveWithSpeechApiKey(settings, "original-key");
        var prior = File.ReadAllBytes(service.Paths.CredentialPath);
        using (File.Open(service.Paths.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            settings.ApiBaseUrl = "https://new.invalid";
            var error = Record.Exception(() => service.SaveWithSpeechApiKey(settings, "replacement-key"));
            Assert.True(error is IOException or UnauthorizedAccessException);
        }
        Assert.Equal("https://old.invalid", service.Load().ApiBaseUrl);
        Assert.Equal(prior, File.ReadAllBytes(service.Paths.CredentialPath));
        Assert.True(service.HasMatchingSpeechKey(service.Load()));
        Assert.False(service.HasMatchingSpeechKey(settings));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pre_upgrade_key_never_follows_an_unverified_speech_destination(bool hasPreviousSettings)
    {
        var service = new SettingsService(AppPaths.CreateDefault(root));
        var original = new AppSettings { ApiBaseUrl = "https://old.invalid", Workspace = "first" };
        if (hasPreviousSettings) service.Save(original);
        else service.Paths.EnsureDirectories();
        var cipher = System.Security.Cryptography.ProtectedData.Protect("original-key"u8.ToArray(),
            null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        File.WriteAllBytes(service.Paths.CredentialPath, cipher);
        Assert.Equal(hasPreviousSettings, service.HasMatchingSpeechKey(original));
        var next = new AppSettings { ApiBaseUrl = "https://new.invalid", Workspace = "second" };
        if (hasPreviousSettings) service.Save(next);
        else Assert.Throws<InvalidOperationException>(() => service.Save(next));
        Assert.False(service.HasMatchingSpeechKey(next));
        Assert.Throws<InvalidOperationException>(() => service.LoadApiKey(next.ApiBaseUrl, next.Workspace));
        service.SaveWithSpeechApiKey(next, "new-key");
        Assert.True(service.HasMatchingSpeechKey(next));
    }
}
