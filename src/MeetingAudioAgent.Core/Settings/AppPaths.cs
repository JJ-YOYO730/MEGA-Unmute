namespace MeetingAudioAgent.Core.Settings;

public sealed record AppPaths(string DataRoot)
{
    public string SettingsPath => Path.Combine(DataRoot, "settings.json");
    public string CredentialPath => Path.Combine(DataRoot, "credential.dpapi");
    public string TextCredentialPath => Path.Combine(DataRoot, "text-credential.dpapi");
    public string MeetingsDatabasePath => Path.Combine(DataRoot, "meetings.db");
    public string DatabasePath => Path.Combine(DataRoot, "agent.db");
    public string VoicesDatabasePath => Path.Combine(DataRoot, "voices.db");
    public string VoiceDatabasePath => VoicesDatabasePath;
    public string DataDirectory => DataRoot;
    public string CacheDirectory => Path.Combine(DataRoot, "cache");
    public string ResponsesDirectory => Path.Combine(DataRoot, "responses");
    public string ModelsDirectory => Path.Combine(DataRoot, "models");
    public string VoiceSamplesDirectory => Path.Combine(DataRoot, "voice-samples");
    public string ToolsDirectory => Path.Combine(DataRoot, "tools");
    public static AppPaths CreateDefault(string? dataRoot = null) => new(Intake.PathPolicy.Normalize(dataRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeetingAudioAgent")));
    public void EnsureDirectories() { foreach (var dir in new[] { DataRoot, CacheDirectory, ResponsesDirectory, ModelsDirectory, VoiceSamplesDirectory, ToolsDirectory }) Directory.CreateDirectory(dir); }
}

