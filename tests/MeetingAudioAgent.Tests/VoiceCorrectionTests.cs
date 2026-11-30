using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;

namespace MeetingAudioAgent.Tests;

public sealed class VoiceCorrectionTests
{
    [Fact]
    public void CorrectionsFromRepeatedAudioCountOncePerReference()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SqliteRepository(new AppPaths(root));
            store.Initialize();
            var source = Guid.NewGuid();
            var actual = Guid.NewGuid();
            var reference = Guid.NewGuid();
            var evidence = new VoiceDecisionEvidence("revision", "model", "pcm", source, .85f, actual, .6f,
                .65f, .1f, new(reference, .9f), .6f);
            foreach (var hash in new[] { 'a', 'a', 'b' })
            {
                var recording = store.SaveRecording(new(Guid.NewGuid(), "m.wav", new string(hash, 64), null,
                    Guid.NewGuid().ToString(), RecordingState.Completed));
                var chunk = new Chunk(Guid.NewGuid(), recording.Id, 0, "config", "c.wav", 0, 160000, 16000, "abc");
                store.SaveChunk(chunk);
                var lines = Enumerable.Range(0, 3).Select(i => new Utterance(Guid.NewGuid(), recording.Id,
                    chunk.Id, i, "text", null, "1", i * 1000, (i + 1) * 1000, i * 1000, (i + 1) * 1000,
                    SuggestedPersonId: source, IdentitySource: IdentitySource.Suggested) { VoiceEvidence = evidence }).ToArray();
                store.SaveUtterances(lines);
                store.AssignUtterancePerson(lines.Select(line => line.Id), actual, true);
            }
            Assert.Equal(2, store.VoiceReviewSourceCounts(source)[reference]);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
