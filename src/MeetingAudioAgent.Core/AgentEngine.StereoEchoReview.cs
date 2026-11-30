using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Core;

public sealed record StereoEchoReviewResult(int CheckedPairs, int UnavailablePairs, int ConfirmedLines, int PossibleLines);

public sealed partial class AgentEngine
{
    private static bool CanRecheckStereoEcho(Recording recording, IReadOnlyList<Chunk> chunks) =>
        recording.AudioRetiredAtUtc is null && recording.ChannelLayout == CaptureChannelLayout.LeftMicrophoneRightComputer
        && chunks.Count > 0 && chunks.All(chunk => chunk.State == ChunkState.Completed)
        && StereoPairs(chunks).Any();

    private static IEnumerable<(Chunk Mic, Chunk Computer)> StereoPairs(IReadOnlyList<Chunk> chunks)
    {
        foreach (var group in chunks.GroupBy(chunk => (chunk.SourceRecordingId, chunk.StartSample, chunk.SampleCount, chunk.SampleRate)))
        {
            var lanes = group.OrderBy(chunk => chunk.Channel).ToArray();
            if (lanes.Length == 2 && lanes[0].Channel == AudioChannel.Microphone && lanes[1].Channel == AudioChannel.Computer
                && lanes[0].SampleRate == 16_000)
                yield return (lanes[0], lanes[1]);
        }
    }

    public async Task<StereoEchoReviewResult> RecheckStereoEchoAsync(Guid recordingId, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        var token = linked.Token;
        EnsureRecordingVisible(recordingId);
        var chunks = store.GetChunks(recordingId);
        if (!CanRecheckStereoEcho(store.GetRecording(recordingId), chunks))
            throw new InvalidOperationException("本地复查需要已完成转写、来源明确的双轨录音。");
        var raw = store.GetUtterances(recordingId);
        var turns = raw.ToLookup(line => line.ChunkId);
        var checkedIds = new HashSet<Guid>();
        var verifiedWeak = new HashSet<Guid>();
        var echoes = new Dictionary<Guid, Guid>();
        var possible = new Dictionary<Guid, Guid>();
        var result = await Task.Run(() =>
        {
            var checkedPairs = 0;
            var unavailable = 0;
            foreach (var (mic, computer) in StereoPairs(chunks))
            {
                token.ThrowIfCancellationRequested();
                var left = StereoEchoEvidence.ReadVerifiedSamples(mic);
                var right = StereoEchoEvidence.ReadVerifiedSamples(computer);
                if (left is null || right is null) { unavailable++; continue; }
                var micTurns = turns[mic.Id].ToArray();
                var matches = StereoEchoEvidence.Find(mic, computer, micTurns, turns[computer.Id].ToArray(),
                    token, verifiedWeak, left, right, possibleEchoes: possible);
                foreach (var (id, remote) in matches) echoes.Add(id, remote);
                checkedIds.UnionWith(micTurns.Select(line => line.Id));
                checkedPairs++;
            }
            return new StereoEchoReviewResult(checkedPairs, unavailable, echoes.Count, possible.Count);
        }, token).ConfigureAwait(false);

        // Manual edits may proceed during audio analysis. Write only evidence fields to the current rows.
        await personAssignmentGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            EnsureRecordingVisible(recordingId);
            var current = store.GetChunks(recordingId);
            if (!CanRecheckStereoEcho(store.GetRecording(recordingId), current)
                || !chunks.Select(chunk => (chunk.Id, chunk.Sha256)).SequenceEqual(current.Select(chunk => (chunk.Id, chunk.Sha256))))
                throw new InvalidOperationException("录音分片已变更，请在转写完成后重新复查。");
            token.ThrowIfCancellationRequested();
            var affected = raw.Where(line => checkedIds.Contains(line.Id)
                && (line.ConfirmedEchoOfUtteranceId.HasValue || line.IsVerifiedWeakEcho || line.PossibleStereoEchoOfUtteranceId.HasValue
                    || echoes.ContainsKey(line.Id) || possible.ContainsKey(line.Id)))
                .Select(line => line.Id).ToHashSet();
            if (!store.SaveConfirmedStereoEchoes(echoes, verifiedWeak, affected, recordingId, possible)) return result;
        }
        finally { personAssignmentGate.Release(); }
        Changed(recordingId);
        NotifyVoiceAdvisoriesChanged(recordingId);
        await WriteAutomaticExportsAsync(recordingId, lifetime.Token).ConfigureAwait(false);
        return result;
    }
}
