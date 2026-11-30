namespace MeetingAudioAgent.Core.Audio;

public interface IRecordingSpeechDetector
{
    /// <summary>Counts local speech in milliseconds. The detector may stop when the requested minimum is reached.</summary>
    Task<long> CountSpeechAsync(string audioPath, long minimumMilliseconds, CancellationToken ct = default);
}
