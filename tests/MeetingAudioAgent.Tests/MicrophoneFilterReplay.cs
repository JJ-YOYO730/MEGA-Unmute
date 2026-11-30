#if MIC_FILTER_REPLAY
using System.Text.Json;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Voice;
namespace MeetingAudioAgent.Tests;

public class MicrophoneFilterReplay
{
    private sealed record Input(Guid Self, AppSettings Settings, string Model, string Preprocessing, Scene[] Scenes);
    private sealed record Scene(string Cohort, Chunk[] Chunks, Utterance[] Lines, Scope[] Scopes,
        Dictionary<Guid, string> Labels, VoiceVector[] Training);
    private sealed record Scope(Guid ChunkId, string Speaker, float[]? Embedding, TimeRange[] Ranges);

    [Fact]
    public void Replay()
    {
        var folder = Environment.GetEnvironmentVariable("UNMUTE_MIC_EVAL_DIR") ?? throw new InvalidOperationException();
        var input = JsonSerializer.Deserialize<Input>(File.ReadAllText(Path.Combine(folder, "input.json")))!;
        var bypassed = 0;
        var turns = input.Scenes.SelectMany((scene, index) =>
        {
            var scopes = scene.Scopes.Select(scope => new VoiceScopeEmbedding(
                $"{scope.ChunkId}/{scope.Speaker}", scope.ChunkId, scope.Embedding) { MicrophoneSelfPersonId = input.Self }).ToArray();
            var matches = VoiceMatcher.MatchMeeting(scopes, scene.Training, input.Model, input.Preprocessing);
            var evidence = scene.Scopes.Zip(matches).ToDictionary(pair => (pair.First.ChunkId, pair.First.Speaker));
            var byId = scene.Chunks.ToDictionary(chunk => chunk.Id);
            var lines = scene.Lines.Select(line =>
            {
                if (line.RawSpeakerId is not { } id || !evidence.TryGetValue((line.ChunkId, id), out var pair)
                    || pair.Second.MicrophoneScopeMatch is not { } local) return line;
                var (verified, score) = AgentEngine.MicrophoneVoiceEvidence(byId[line.ChunkId], pair.First.Ranges, local, input.Settings);
                if (!AgentEngine.CoveredByVoiceRanges(line, pair.First.Ranges)) return line;
                return line with { MicrophoneSelfScore = score, SuggestedPersonId = pair.Second.Match.PersonId,
                    VerifiedMicrophonePersonId = verified == pair.Second.Match.PersonId ? verified : null };
            }).ToArray();
            var recording = new Recording(Guid.NewGuid(), "offline", null, null, "", RecordingState.Completed);
            var baseline = BaselineProjection.Build(recording, scene.Chunks, lines).Visible.Select(line => line.Id).ToHashSet();
            var projection = TranscriptSpeechProjection.Build(recording, scene.Chunks, lines);
            if (projection.MicrophoneFilterSafetyReason is not null) bypassed++;
            var current = projection.Visible.Select(line => line.Id).ToHashSet();
            string Decision(Utterance line, HashSet<Guid> visible) => !visible.Contains(line.Id) ? "hidden"
                : TranscriptSpeechProjection.IsSelf(line, input.Self) ? "self" : "unconfirmed";
            return lines.Where(line => scene.Labels.ContainsKey(line.Id)).Select(line => new
            {
                cohort = scene.Cohort, meeting = index + 1, label = scene.Labels[line.Id], score = line.MicrophoneSelfScore,
                duration_ms = line.LocalEndMs - line.LocalStartMs, before = Decision(line, baseline), after = Decision(line, current)
            });
        }).ToArray();
        File.WriteAllText(Path.Combine(folder, "decisions.json"), JsonSerializer.Serialize(new
        { turns, safety_bypassed = bypassed, self_floor = TranscriptSpeechProjection.MicrophoneSelfFloor }));
    }
}
#endif
