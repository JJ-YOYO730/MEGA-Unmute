using System.IO;
using System.Security.Cryptography;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Voice;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.App;

internal static partial class VoiceIdentityFixture
{
    internal const string RecordingMarker = "跨会人物识别验收";
    internal const string CandidateName = "许晨";
    private const int Rate = VoiceQuality.SampleRate;
    private const long ChunkMs = 24_000;
    internal sealed record Scenario(PersonProfile Self, PersonProfile Candidate, Utterance Training, Utterance[] Target, Chunk[] ArchivedChunks);

    internal static async Task<Scenario> SeedAsync(AppServices services)
    {
        var voice = (IMeetingVoiceService)services.Voice;
        var store = new SqliteRepository(services.Paths);
        var people = await services.Voice.GetPersonsAsync();
        var profile = (await services.FollowUps.ReadStoredCenterAsync()).Settings;
        var self = people.FirstOrDefault(person => person.Id == profile.SelfPersonId && person.Name == MinutesFeedbackFixture.SelfName)
            ?? people.FirstOrDefault(person => person.Name == MinutesFeedbackFixture.SelfName)
            ?? await services.Voice.CreatePersonAsync(MinutesFeedbackFixture.SelfName);
        var candidate = await services.Voice.CreatePersonAsync(CandidateName);
        await services.FollowUps.SaveSettingsAsync(profile with { SelfPersonId = self.Id, DesktopNotificationsEnabled = false });

        var directory = Path.Combine(services.Paths.DataRoot, "voice-identity-fixture");
        Directory.CreateDirectory(directory);
        var wave = Path.Combine(directory, "synthetic-training.wav");
        VoiceQuality.WriteWave(wave, SyntheticVoice());
        var sourceHash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(wave)));
        var practice = SaveRecording("20260108_083000_合成人物练习.wav", wave, durationMs: 5000);
        var practiceChunk = SaveChunk(practice, 0, wave, sourceHash, 5000);
        var training = Line(practiceChunk, 0, "1", 0, 5000, "我来示范如何核对交付清单。");
        store.SaveUtterances([training]);

        var scopes = await voice.ExtractChunkEmbeddingsAsync([
            new(practice.Id, practiceChunk.Id, wave, "1", [new(training.LocalStartMs, training.LocalEndMs)])
            { ExpectedSourceSha256 = sourceHash }
        ]);
        var selfVector = scopes.Single().Embedding ?? throw new InvalidOperationException("The synthetic sample did not produce a vector.");
        var basis = OrthogonalVectors(selfVector, 7);
        const long candidateDurationMs = 36_000;
        var candidateWave = Path.Combine(directory, "synthetic-candidate.wav");
        VoiceQuality.WriteWave(candidateWave, new short[candidateDurationMs * Rate / 1000]);
        var candidateHash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(candidateWave)));
        var colleague = SaveRecording("20260108_085000_合成档案样本.wav", candidateWave, candidateDurationMs);
        SaveChunk(colleague, 0, candidateWave, candidateHash, candidateDurationMs);
        SeedCandidate(services, candidate.Id, colleague.Id, basis[0]);

        var archived = SaveRecording($"20260108_093000_{RecordingMarker}.wav",
            Path.Combine(services.Paths.DataRoot, "fixture-media", "synthetic-silence.wav"), ChunkMs * 2);
        var chunks = Enumerable.Range(0, 2).Select(index => SaveChunk(archived, index,
            Path.Combine(directory, $"archived-missing-{index}.wav"), new string((char)('a' + index), 64), ChunkMs)).ToArray();
        var target = new[]
        {
            Line(chunks[0], 0, "17", 500, 4660, "我今天负责核对离线交付记录。"),
            Line(chunks[0], 1, "18", 6000, 9000, "这份清单在周三前复核。"),
            Line(chunks[0], 2, "19", 10_000, 13_000, "便携包的校验值已记录。"),
            Line(chunks[0], 3, "20", 14_000, 17_000, "把每次启动的耗时也记下来。"),
            Line(chunks[0], 4, "27", 20_000, 23_000, "请把结果汇总到同一张表。"),
            Line(chunks[1], 0, "32", 500, 3500, "会后我再发一份空白模板。"),
            Line(chunks[1], 1, "33", 4500, 7500, "归档前再复核一次。"),
            Line(chunks[1], 2, "34", 8500, 11_500, "请保留隔离验证记录。")
        };
        store.SaveUtterances(target);
        var vectors = new[] { selfVector, Maybe(2), Maybe(3), Maybe(4), basis[1], basis[1], Maybe(5), Maybe(6) };
        for (var i = 0; i < target.Length; i++)
            SeedCachedScope(services.Paths.DatabasePath, voice.EmbeddingVersion,
                chunks.Single(chunk => chunk.Id == target[i].ChunkId), target[i], vectors[i]);
        return new(self, candidate, training, target, chunks);

        Recording SaveRecording(string name, string snapshot, long durationMs)
        {
            var id = Guid.NewGuid();
            return store.SaveRecording(new(id, name, id.ToString("N"), snapshot, RecordingMarker,
                RecordingState.Completed, DurationMs: durationMs));
        }
        Chunk SaveChunk(Recording recording, int index, string wavPath, string hash, long durationMs)
        {
            var chunk = new Chunk(Guid.NewGuid(), recording.Id, index, RecordingMarker, wavPath, index * ChunkMs * Rate / 1000,
                durationMs * Rate / 1000, Rate, hash, ChunkState.Completed);
            store.SaveChunk(chunk);
            return chunk;
        }
        float[] Maybe(int axis) => basis[0].Zip(basis[axis], (candidateAxis, residual) => 0.60f * candidateAxis + 0.80f * residual).ToArray();
    }

    private static Utterance Line(Chunk chunk, int index, string rawSpeaker, long start, long end, string text) =>
        new(Guid.NewGuid(), chunk.RecordingId, chunk.Id, index, text, null, rawSpeaker,
            chunk.StartMs + start, chunk.StartMs + end, start, end);

    private static short[] SyntheticVoice() => Enumerable.Range(0, Rate * 5).Select(index =>
    {
        var t = index / (double)Rate;
        var carrier = Math.Sin(Math.Tau * (145 * t + 3 * Math.Sin(4 * t)));
        var overtone = Math.Sin(Math.Tau * 290 * t);
        return (short)((5500 * carrier + 2500 * overtone) * (0.6 + 0.35 * Math.Sin(16 * t)));
    }).ToArray();

    private static float[][] OrthogonalVectors(float[] reference, int count)
    {
        var axes = new List<float[]> { VoiceMatcher.Normalize(reference) };
        for (var coordinate = 0; coordinate < reference.Length && axes.Count <= count; coordinate++)
        {
            var vector = new float[reference.Length];
            vector[coordinate] = 1;
            foreach (var axis in axes)
            {
                var dot = vector.Zip(axis, (left, right) => left * right).Sum();
                for (var i = 0; i < vector.Length; i++) vector[i] -= dot * axis[i];
            }
            if (vector.Sum(value => value * value) >= 0.01f) axes.Add(VoiceMatcher.Normalize(vector));
        }
        if (axes.Count <= count) throw new InvalidOperationException("The installed model does not have enough vector dimensions.");
        return axes.Skip(1).ToArray();
    }

    private static byte[] SerializeVector(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static void SeedCandidate(AppServices services, Guid personId, Guid recordingId, float[] vector)
    {
        var sample = CompanionActionsFixture.AddVoiceSample(services, personId, recordingId, DateTimeOffset.UtcNow);
        using var db = Open(services.Paths.VoiceDatabasePath);
        using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE voice_samples SET embedding=$vector,dimensions=$dimension,model_version=$model,preprocessing_version=$prep WHERE id=$id
            """;
        command.Parameters.AddWithValue("$id", sample.ToString());
        command.Parameters.AddWithValue("$vector", SerializeVector(vector));
        command.Parameters.AddWithValue("$dimension", vector.Length);
        command.Parameters.AddWithValue("$model", ModelManifest.Version);
        command.Parameters.AddWithValue("$prep", services.Settings.PreprocessingVersion + "/" + VoiceQuality.Version);
        command.ExecuteNonQuery();
    }

    private static void SeedCachedScope(string database, string embeddingVersion, Chunk chunk, Utterance line, float[] vector)
    {
        using var db = Open(database);
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO speaker_embeddings(chunk_id,speaker_key,input_version,embedding)
            VALUES($chunk,$speaker,$version,$vector)
            """;
        command.Parameters.AddWithValue("$chunk", chunk.Id.ToString());
        command.Parameters.AddWithValue("$speaker", line.RawSpeakerId!);
        command.Parameters.AddWithValue("$version", VoiceMatchRequest.EmbeddingInputVersion(embeddingVersion, chunk.Sha256,
            [new(line.LocalStartMs, line.LocalEndMs)]));
        command.Parameters.AddWithValue("$vector", SerializeVector(vector));
        command.ExecuteNonQuery();
    }

    private static SqliteConnection Open(string database)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        db.Open();
        return db;
    }
}
