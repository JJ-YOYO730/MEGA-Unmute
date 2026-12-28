using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core;

// The recording list consumes only these results. Never cache transcripts, names or scores.
internal sealed record MicrophoneFilterFacts(string? Revision, bool HasMicrophone, bool MixedOrIncomplete,
    bool Applied, bool CannotVerifySelf, string? SafetyReason);

public sealed partial class AgentEngine
{
    private IReadOnlyDictionary<Guid, MicrophoneFilterFacts> microphoneFilterCache = new Dictionary<Guid, MicrophoneFilterFacts>();

    internal IReadOnlyDictionary<Guid, MicrophoneFilterFacts> GetMicrophoneFilterFacts(IReadOnlyList<RecordingSummary> summaries)
    {
        var ids = summaries.Where(summary => summary.HasMicrophoneTrack && summary.TotalChunks > 0)
            .Select(summary => summary.Id).ToArray();
        var next = store.ReadMicrophoneFilterFacts(ids, Volatile.Read(ref microphoneFilterCache));
        // Publish only a complete snapshot. Removed recordings fall out of the cache.
        Volatile.Write(ref microphoneFilterCache, next);
        return next;
    }
}
