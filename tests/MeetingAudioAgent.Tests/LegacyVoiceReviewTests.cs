using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Tests;

public sealed class LegacyVoiceReviewTests
{
    [Fact]
    public void UpgradeQueuesOnlyOldInputAndPersistsProgressAcrossRestarts()
    {
        var root = Path.Combine(Path.GetTempPath(), "legacy-query-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var store = new SqliteRepository(paths);
            store.Initialize();
            Guid Add(string version)
            {
                var recording = store.SaveRecording(new(Guid.NewGuid(), "meeting.wav", null, null, Guid.NewGuid().ToString(), RecordingState.Completed));
                var chunk = new Chunk(Guid.NewGuid(), recording.Id, 0, "test", "part.wav", 0, 160000, 16000, "abc");
                store.SaveChunk(chunk);
                store.SaveSpeakerEmbeddings([new(chunk.Id, "", version, null)]);
                return recording.Id;
            }
            var legacy = Add("campplus-zh/pcm/chunk/scope-ranges-v1");
            Add("campplus-zh/pcm/query-quality-v2/chunk/scope-ranges-v2/400");
            using (var db = new SqliteConnection($"Data Source={paths.DatabasePath};Pooling=false"))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "DROP TABLE voice_migrations; DROP TABLE legacy_voice_review;";
                command.ExecuteNonQuery();
            }
            store.Initialize();
            Assert.Equal(legacy, Assert.Single(store.PendingLegacyVoiceReview()));
            store.Initialize();
            Assert.Equal(legacy, Assert.Single(store.PendingLegacyVoiceReview()));
            store.CompleteLegacyVoiceReview(legacy);
            store.Initialize();
            Assert.Empty(store.PendingLegacyVoiceReview());
        }
        finally { Directory.Delete(root, true); }
    }
}
