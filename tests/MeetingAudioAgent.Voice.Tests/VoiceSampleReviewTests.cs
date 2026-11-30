using System.Text.Json;
using Microsoft.Data.Sqlite;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Settings;
using Xunit;

namespace MeetingAudioAgent.Voice.Tests;

public class VoiceSampleReviewTests
{
    [Fact]
    public async Task VersionTwoArchiveIsBackedUpAndMigratedOnce()
    {
        var root = Path.Combine(Path.GetTempPath(), "unmute-upgrade-" + Guid.NewGuid().ToString("N"));
        var paths = AppPaths.CreateDefault(root);
        try
        {
            using (var fresh = new LocalVoiceService(paths, new()))
                await fresh.CreatePersonAsync("历史人物");
            using (var db = new SqliteConnection($"Data Source={paths.VoiceDatabasePath};Pooling=false"))
            {
                db.Open();
                using var downgrade = db.CreateCommand();
                downgrade.CommandText = """
                    ALTER TABLE voice_samples DROP COLUMN is_paused;
                    ALTER TABLE voice_samples DROP COLUMN review_reason;
                    DROP TABLE sample_review_revision;
                    PRAGMA user_version=2;
                    """;
                downgrade.ExecuteNonQuery();
            }
            using (var migrated = new LocalVoiceService(paths, new()))
            {
                Assert.Equal("历史人物", Assert.Single(await migrated.GetPersonsAsync()).Name);
                Assert.Equal(0L, await migrated.PendingSampleReviewAsync());
            }
            using (var reopened = new LocalVoiceService(paths, new()))
                Assert.Single(await reopened.GetPersonsAsync());
            var backup = Assert.Single(Directory.GetFiles(root, "*.pre-v3-*.bak"));
            using var saved = new SqliteConnection($"Data Source={backup};Pooling=false");
            saved.Open();
            using var version = saved.CreateCommand();
            version.CommandText = "PRAGMA user_version";
            Assert.Equal(2L, version.ExecuteScalar());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task PausedAndTransferredSamplesKeepAudioAndHistoryButDoNotMatchUntilReviewed()
    {
        var root = Path.Combine(Path.GetTempPath(), "unmute-review-" + Guid.NewGuid().ToString("N"));
        var paths = AppPaths.CreateDefault(root);
        var settings = new AppSettings();
        try
        {
            using var service = new LocalVoiceService(paths, settings);
            var a = await service.CreatePersonAsync("甲");
            var b = await service.CreatePersonAsync("乙");
            var id = Guid.NewGuid();
            var recording = Guid.NewGuid();
            var chunk = Guid.NewGuid();
            var filename = id.ToString("N") + ".wav";
            var ranges = new[] { new TimeRange(0, 3000) };
            VoiceQuality.WriteWave(Path.Combine(paths.VoiceSamplesDirectory, filename), new short[48000]);
            using var db = new SqliteConnection($"Data Source={paths.VoiceDatabasePath};Pooling=false"); db.Open();
            using var query = db.CreateCommand();
            query.CommandText = """
                INSERT INTO voice_samples(id,person_id,recording_id,chunk_id,file_name,source_path,ranges_json,model_version,
                preprocessing_version,created_at,quality_json,embedding,dimensions,source_hash)
                VALUES ($id,$person,$recording,$chunk,$file,'test.wav',$ranges,$model,$prep,$created,'{}',$embedding,2,'abc');
                """;
            query.Parameters.AddWithValue("$id", id.ToString());
            query.Parameters.AddWithValue("$person", a.Id.ToString());
            query.Parameters.AddWithValue("$recording", recording.ToString());
            query.Parameters.AddWithValue("$chunk", chunk.ToString());
            query.Parameters.AddWithValue("$file", filename);
            query.Parameters.AddWithValue("$ranges", JsonSerializer.Serialize(ranges));
            query.Parameters.AddWithValue("$model", ModelManifest.Version);
            query.Parameters.AddWithValue("$prep", settings.PreprocessingVersion + "/" + VoiceQuality.Version);
            query.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
            query.Parameters.AddWithValue("$embedding", BitConverter.GetBytes(1f).Concat(BitConverter.GetBytes(0f)).ToArray());
            query.ExecuteNonQuery();
            var expected = Assert.Single(await service.GetSamplesAsync(a.Id));
            VoiceScopeEmbedding[] scopes = [new("query", Guid.NewGuid(), [1f,0f])];
            Assert.Equal(a.Id, Assert.Single(await service.MatchCachedMeetingAsync(scopes)).Match.PersonId);
            await service.ReviewSampleAsync(expected, b.Id, true, "经试听更正人物");
            var firstRevision = await service.PendingSampleReviewAsync();
            Assert.True(firstRevision > 0);
            using (var reopened = new LocalVoiceService(paths, settings))
            {
                Assert.Equal(firstRevision, await reopened.PendingSampleReviewAsync());
                Assert.True((await reopened.PendingSampleReviewPeopleAsync(firstRevision)).SetEquals([a.Id, b.Id]));
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReviewSampleAsync(expected, a.Id, true, "过时窗口"));
            Assert.Empty(await service.GetSamplesAsync(a.Id));
            var paused = Assert.Single(await service.GetSamplesAsync(b.Id));
            Assert.True(paused.IsPaused);
            Assert.Contains("经试听更正人物", paused.ReviewHistory);
            Assert.True(File.Exists(paused.AudioPath));
            Assert.Equal(expected.Ranges, paused.Ranges);
            Assert.Null(Assert.Single(await service.MatchCachedMeetingAsync(scopes)).Match.PersonId);
            await service.ReviewSampleAsync(paused, b.Id, false, "已确认整份样本");
            Assert.Equal(b.Id, Assert.Single(await service.MatchCachedMeetingAsync(scopes)).Match.PersonId);
            await service.CompleteSampleReviewAsync(firstRevision);
            var secondRevision = await service.PendingSampleReviewAsync();
            Assert.True(secondRevision > firstRevision);
            Assert.True((await service.PendingSampleReviewPeopleAsync(secondRevision)).SetEquals([b.Id]));
            await service.CompleteSampleReviewAsync(secondRevision);
            Assert.Equal(0, await service.PendingSampleReviewAsync());
            query.CommandText = "SELECT COUNT(*) FROM identity_changes WHERE kind='sample_reviewed'";
            Assert.Equal(2L, query.ExecuteScalar());
        }
        finally { Directory.Delete(root, true); }
    }
}
