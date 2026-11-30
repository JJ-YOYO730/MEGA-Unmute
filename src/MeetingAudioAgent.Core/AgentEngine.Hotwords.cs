using System.Text.Json;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    // Snapshot vocabulary when starting a new turn of ASR work, preserving both request retries
    // and the stable audio identity used to find existing recordings.
    private Recording SnapshotAsrVocabulary(Recording recording)
    {
        if (recording.ProcessingConfigJson is not { Length: > 0 } configurationJson) return recording;
        var configuration = JsonSerializer.Deserialize<ProcessingConfig>(configurationJson);
        if (configuration is null || !AsrVocabulary.Supports(configuration.Model)) return recording;
        var words = AsrVocabulary.Clean(settings.AsrHotwords);
        if (words.Length == 0 && configuration.Hotwords is null) return recording;
        return recording with { ProcessingConfigJson = JsonSerializer.Serialize(configuration with { Hotwords = words }) };
    }
}
