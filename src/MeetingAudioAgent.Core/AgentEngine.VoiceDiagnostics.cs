namespace MeetingAudioAgent.Core;

public sealed partial class AgentEngine
{
    public IReadOnlyDictionary<Guid, int> GetVoiceReviewSourceCounts(Guid personId) => store.VoiceReviewSourceCounts(personId);
}
