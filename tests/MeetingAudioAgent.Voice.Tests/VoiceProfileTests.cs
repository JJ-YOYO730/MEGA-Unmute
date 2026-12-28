using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Voice;
using Xunit;

namespace MeetingAudioAgent.Voice.Tests;
public class VoiceProfileTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "MeetingAudioAgent-VoiceTests", Guid.NewGuid().ToString("N"));
    private AppPaths Paths => AppPaths.CreateDefault(root);
    private AppSettings Settings => new() { VoiceModelPath = Path.Combine(root,"missing.onnx") };

    [RealModelFact]
    public async Task Short_clustering_embedding_uses_the_local_model_without_enrolling_or_matching_a_profile()
    {
        using var service = new LocalVoiceService(Paths, new AppSettings { VoiceModelPath = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_MODEL")! });
        var person = await service.CreatePersonAsync("测试人物");
        var path = Path.Combine(root, "short.wav");
        var tone = Enumerable.Range(0, VoiceQuality.SampleRate * 2)
            .Select(i => (short)(9000 * Math.Sin(i * 2 * Math.PI * 220 / VoiceQuality.SampleRate))).ToArray();
        VoiceQuality.WriteWave(path, tone);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        var request = new VoiceMatchRequest(Guid.NewGuid(), Guid.NewGuid(), path, "short", [new(0, 1200)])
            { ExpectedSourceSha256 = hash, ClusteringOnly = true };
        var vectors = await service.ExtractChunkEmbeddingsAsync([request,
            request with { SpeakerScopeKey = "strict", ClusteringOnly = false },
            request with { SpeakerScopeKey = "overlap", OverlapDurationMs = 100 }]);
        Assert.Equal(3, vectors.Count);
        Assert.True(vectors[0].ClusteringOnly);
        Assert.NotEmpty(vectors[0].Embedding!);
        Assert.Null(vectors[1].Embedding);
        Assert.Null(vectors[2].Embedding);
        var match = await service.MatchAsync(request);
        Assert.Null(match.PersonId);
        Assert.Null(match.Evidence);
        await Assert.ThrowsAsync<VoiceQualityException>(() => service.RegisterSampleAsync(
            new(person.Id, request.RecordingId, request.ChunkId, path, request.Ranges, true)
                { ExpectedSourceSha256 = hash, FromAssignment = true }));
        Assert.Empty(await service.GetSamplesAsync(person.Id));
    }
    [Fact] public async Task Default_aliases_use_only_full_and_given_names()
    {
        using var service = new LocalVoiceService(Paths, Settings);
        var person = await service.CreatePersonAsync("顾明轩");
        Assert.Equal(new[] { "顾明轩", "明轩" }, PersonAliases.ForProfile(person, person.Id));
        Assert.Empty(PersonAliases.ForProfile(person, null));
    }
    [Fact] public async Task Aliases_persist_after_reopening_and_can_be_removed()
    {
        Guid id;
        using (var service = new LocalVoiceService(Paths, Settings))
        {
            var person = await service.CreatePersonAsync("顾明轩");
            id = person.Id;
            Assert.DoesNotContain("明宣", PersonAliases.ForProfile(person, id));
            Assert.Contains("明轩", PersonAliases.ForProfile(person, id));
            Assert.Contains(person.Name, PersonAliases.ForProfile(person, id));
            await service.SetPersonAliasesAsync(id, ["  明宣  ", "明宣", "小顾"]);
        }
        using (var service = new LocalVoiceService(Paths, Settings))
        {
            Assert.Equal(["明宣", "小顾"], PersonAliases.ForProfile(Assert.Single(await service.GetPersonsAsync()), id));
            await service.SetPersonAliasesAsync(id, []);
        }
        using (var service = new LocalVoiceService(Paths, Settings))
            Assert.Empty(PersonAliases.ForProfile(Assert.Single(await service.GetPersonsAsync()), id));
    }

    [Fact] public async Task ProfilesPersistRenameMergeDeleteAndHistoryWithoutModel()
    {
        Guid a; Guid b;
        using (var service = new LocalVoiceService(Paths, Settings))
        {
            a = (await service.CreatePersonAsync("甲")).Id;
            b = (await service.CreatePersonAsync("乙")).Id;
            await service.RenamePersonAsync(a, "甲改名");
            await service.MergePersonsAsync(a,b);
        }
        using (var service = new LocalVoiceService(Paths,Settings))
        {
            var people = await service.GetPersonsAsync();
            Assert.Single(people); Assert.Equal(b, people[0].Id); Assert.Equal("乙", people[0].Name);
            await service.DeletePersonAsync(b);
            Assert.Empty(await service.GetPersonsAsync());
        }
        using var db = new SqliteConnection($"Data Source={Paths.VoiceDatabasePath}"); db.Open();
        using var query = db.CreateCommand(); query.CommandText = "SELECT COUNT(*) FROM identity_changes";
        Assert.Equal(5L,(long)query.ExecuteScalar()!);
    }
    [Fact] public async Task RegistrationRequiresExplicitHumanConfirmationBeforeReadingAudioOrModel()
    {
        using var service = new LocalVoiceService(Paths, Settings);
        var person = await service.CreatePersonAsync("人物");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RegisterSampleAsync(new(person.Id,Guid.NewGuid(),Guid.NewGuid(),"missing.wav",[new(0,5000)],false)));
        Assert.Contains("人工确认",ex.Message);
        Assert.Empty(await service.GetSamplesAsync(person.Id));
    }
    [RealModelFact] public async Task ConfirmedComponentsAndReuseCountsSurviveReopening()
    {
        var settings = new AppSettings { VoiceModelPath = Environment.GetEnvironmentVariable("MEETING_AUDIO_AGENT_TEST_MODEL") };
        var recording = Guid.NewGuid();
        var wave = Path.Combine(root, "processed.wav");
        var range = new TimeRange(100, 4000);
        var part = new VoiceSampleComponent(Guid.NewGuid(), recording, "Computer", 6000, 0, 4800, 100, 4500, "manual-clip", false);
        VoiceEnrollmentRequest request;
        using (var service = new LocalVoiceService(Paths, settings))
        {
            var person = await service.CreatePersonAsync("测试");
            var pcm = Enumerable.Range(0, 16000 * 5).Select(i => (short)(1500 * Math.Sin(i * .07))).ToArray();
            VoiceQuality.WriteWave(wave, pcm);
            request = new(person.Id, recording, Guid.NewGuid(), wave, [range], true) { FromAssignment = true, Components = [part] };
            Assert.True((await service.RegisterConfirmedSampleAsync(request)).Added);
        }
        using var reopened = new LocalVoiceService(Paths, settings);
        var result = await reopened.RegisterConfirmedSampleAsync(request);
        Assert.False(result.Added);
        Assert.Equal(result.Sample.Id, Assert.Single(result.ReusedSampleIds));
        Assert.Equal(part with { EndMs = 4000 }, Assert.Single(result.Sample.Components));
    }
    [Fact] public async Task ConfirmedAssignmentReusesDurableSampleAndRejectsAConflictingPerson()
    {
        var personId = Guid.Empty;
        var otherId = Guid.Empty;
        var recordingId = Guid.NewGuid();
        var chunkId = Guid.NewGuid();
        var sampleId = Guid.NewGuid();
        var processed = Path.Combine(root, "processed.wav");
        var ranges = new[] { new TimeRange(0, 4000) };
        string sourceHash;
        using (var service = new LocalVoiceService(Paths, Settings))
        {
            personId = (await service.CreatePersonAsync("原人物")).Id;
            otherId = (await service.CreatePersonAsync("其他人物")).Id;
            var pcm = Enumerable.Range(0, VoiceQuality.SampleRate * 4)
                .Select(i => (short)(8000 * Math.Sin(2 * Math.PI * 240 * i / VoiceQuality.SampleRate))).ToArray();
            VoiceQuality.WriteWave(processed, pcm);
            File.Copy(processed, Path.Combine(Paths.VoiceSamplesDirectory, sampleId.ToString("N") + ".wav"));
            sourceHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(processed)));
        }
        using (var db = new SqliteConnection($"Data Source={Paths.VoiceDatabasePath};Pooling=false"))
        {
            db.Open();
            using var insert = db.CreateCommand();
            insert.CommandText = """
                INSERT INTO voice_samples(id,person_id,recording_id,chunk_id,file_name,source_path,ranges_json,model_version,
                  preprocessing_version,created_at,quality_json,embedding,dimensions,source_hash)
                VALUES($id,$person,$recording,$chunk,$file,$source,$ranges,$model,$prep,$created,$quality,$embedding,1,$hash)
                """;
            insert.Parameters.AddWithValue("$id", sampleId.ToString());
            insert.Parameters.AddWithValue("$person", personId.ToString());
            insert.Parameters.AddWithValue("$recording", recordingId.ToString());
            insert.Parameters.AddWithValue("$chunk", chunkId.ToString());
            insert.Parameters.AddWithValue("$file", sampleId.ToString("N") + ".wav");
            insert.Parameters.AddWithValue("$source", processed);
            insert.Parameters.AddWithValue("$ranges", JsonSerializer.Serialize(ranges));
            insert.Parameters.AddWithValue("$model", ModelManifest.Version);
            insert.Parameters.AddWithValue("$prep", Settings.PreprocessingVersion + "/" + VoiceQuality.Version);
            insert.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
            insert.Parameters.AddWithValue("$quality", """{"FromAssignment":true}""");
            insert.Parameters.AddWithValue("$embedding", new byte[4]);
            insert.Parameters.AddWithValue("$hash", sourceHash.ToLowerInvariant());
            Assert.Equal(1, insert.ExecuteNonQuery());
        }

        using var reopened = new LocalVoiceService(Paths, Settings);
        var request = new VoiceEnrollmentRequest(personId, recordingId, chunkId, processed, ranges, true)
        {
            FromAssignment = true,
            ExpectedSourceSha256 = sourceHash
        };
        var reused = await reopened.RegisterSampleAsync(request);
        Assert.Equal(sampleId, reused.Id);
        Assert.True(reused.FromAssignment);
        var registration = await reopened.RegisterConfirmedSampleAsync(request);
        Assert.False(registration.Added);
        Assert.Equal(sampleId, Assert.Single(registration.ReusedSampleIds));
        Assert.Equal(ranges[0], Assert.Single(registration.ReusedRanges));
        // An unusable second range must not hide the first one's successful reuse.
        var partial = await reopened.RegisterConfirmedSampleAsync(request with
        {
            PreserveExistingSamples = true, Ranges = [ranges[0], new(5000, 8500)]
        });
        Assert.False(partial.Added);
        Assert.Equal(sampleId, Assert.Single(partial.ReusedSampleIds));
        Assert.Equal(ranges[0], Assert.Single(partial.ReusedRanges));
        Assert.Contains("超出分片范围", partial.Warning);
        Assert.Equal(chunkId, reused.ChunkId);
        Assert.Equal(sampleId, (await reopened.RegisterSampleAsync(request)).Id);
        var continued = request with { RecordingId = Guid.NewGuid(), ChunkId = Guid.NewGuid() };
        Assert.Equal(sampleId, (await reopened.RegisterSampleAsync(continued)).Id);
        Assert.False(await reopened.BackfillConfirmedSampleAsync(continued with { WavPath = "not-needed.wav" }));
        Assert.Single(await reopened.GetSamplesAsync(personId));
        Assert.Contains("另一位人物", (await Assert.ThrowsAsync<InvalidOperationException>(
            () => reopened.RegisterSampleAsync(request with { PersonId = otherId }))).Message);
        Assert.Contains("另一位人物", (await Assert.ThrowsAsync<InvalidOperationException>(
            () => reopened.RegisterSampleAsync(continued with { PersonId = otherId }))).Message);
        Assert.Contains("已变化", (await Assert.ThrowsAsync<InvalidOperationException>(
            () => reopened.RegisterSampleAsync(request with { ExpectedSourceSha256 = "wrong" }))).Message);
        Assert.Empty(await reopened.GetSamplesAsync(otherId));
        Assert.False(await reopened.BackfillConfirmedSampleAsync(request with { WavPath = "not-needed.wav" }));
        await reopened.ReviewSampleAsync(reused, personId, true, VoiceSampleInfo.AssignmentUndoneReason);
        var paused = Assert.Single(await reopened.GetSamplesAsync(personId));
        Assert.True(paused.PausedForSourceCorrection);
        Assert.False(await reopened.BackfillConfirmedSampleAsync(request with { WavPath = "not-needed.wav" }));
        // An intentional re-enrollment must reach the model check instead of silently reusing
        // the withdrawn sample. Neither this test nor historical work downloads a voice model.
        var unavailable = await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.RegisterConfirmedSampleAsync(request));
        Assert.Contains("模型", unavailable.Message);
        Assert.True(Assert.Single(await reopened.GetSamplesAsync(personId)).IsPaused);
        await reopened.RemoveSampleAsync(sampleId);
        // The older journal can lack per-chunk provenance. Preserve removal even for that library.
        Assert.False(await reopened.BackfillConfirmedSampleAsync(request with { WavPath = "not-needed.wav" }));
        Assert.Empty(await reopened.GetSamplesAsync(personId));
    }
    [Fact] public async Task HistoricalQualityRejectionIsDurableButMissingAudioCanBeRetried()
    {
        var wave = Path.Combine(root, "quiet.wav");
        VoiceEnrollmentRequest request;
        using (var service = new LocalVoiceService(Paths, Settings))
        {
            var person = await service.CreatePersonAsync("已确认人物");
            VoiceQuality.WriteWave(wave, new short[VoiceQuality.SampleRate * 5]);
            request = new(person.Id, Guid.NewGuid(), Guid.NewGuid(), wave, [new(0, 3500)], true)
            {
                FromAssignment = true,
                ExpectedSourceSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(wave)))
            };
            await Assert.ThrowsAsync<FileNotFoundException>(() => service.BackfillConfirmedSampleAsync(request with { WavPath = Path.Combine(root, "offline.wav") }));
            Assert.False(await service.BackfillConfirmedSampleAsync(request));
        }
        using var reopened = new LocalVoiceService(Paths, Settings);
        Assert.False(await reopened.BackfillConfirmedSampleAsync(request with { WavPath = Path.Combine(root, "offline.wav") }));
        await Assert.ThrowsAsync<FileNotFoundException>(() => reopened.BackfillConfirmedSampleAsync(
            request with { WavPath = Path.Combine(root, "offline.wav"), Ranges = [new(0, 4100)] }));
        using var db = new SqliteConnection($"Data Source={Paths.VoiceDatabasePath};Pooling=false");
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM identity_changes WHERE kind='backfill_quality_rejected'";
        Assert.Equal(1L, (long)query.ExecuteScalar()!);
    }
    [Fact] public async Task BackupIsAnOnlineConsistentDatabaseAndIncludesSampleDirectory()
    {
        using var service = new LocalVoiceService(Paths,Settings);
        var person = await service.CreatePersonAsync("备份人物");
        var destination = Path.Combine(root,"backup.zip");
        await service.BackupAsync(destination);
        using var archive = ZipFile.OpenRead(destination);
        Assert.NotNull(archive.GetEntry("voices.db"));
        Assert.NotNull(archive.GetEntry("backup-manifest.json"));
        var restored = Path.Combine(root,"restored.db");
        archive.GetEntry("voices.db")!.ExtractToFile(restored);
        using var db = new SqliteConnection($"Data Source={restored}"); db.Open();
        using var q = db.CreateCommand(); q.CommandText = "SELECT name FROM persons";
        Assert.Equal(person.Name,q.ExecuteScalar());
    }
    [Fact] public async Task RenameHistoryRetainsBeforeAndAfterNames()
    {
        using var service=new LocalVoiceService(Paths,Settings);
        var person=await service.CreatePersonAsync("旧姓名"); await service.RenamePersonAsync(person.Id,"新姓名");
        using var db=new SqliteConnection($"Data Source={Paths.VoiceDatabasePath}"); db.Open();
        using var q=db.CreateCommand(); q.CommandText="SELECT details_json FROM identity_changes WHERE kind='renamed'";
        var json=System.Text.Json.JsonDocument.Parse((string)q.ExecuteScalar()!);
        Assert.Equal("旧姓名",json.RootElement.GetProperty("PreviousName").GetString());
        Assert.Equal("新姓名",json.RootElement.GetProperty("NewName").GetString());
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); if(Directory.Exists(root)) Directory.Delete(root,true); }
}
