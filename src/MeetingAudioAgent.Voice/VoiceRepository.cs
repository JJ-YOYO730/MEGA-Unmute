using System.Text.Json;
using Microsoft.Data.Sqlite;
using MeetingAudioAgent.Core.Contracts;

namespace MeetingAudioAgent.Voice;

internal sealed partial class VoiceRepository : IDisposable
{
    private static readonly string SampleColumns = "id,person_id,recording_id,file_name,ranges_json,model_version,preprocessing_version,created_at,chunk_id," +
        "CASE WHEN json_valid(quality_json) THEN COALESCE(json_extract(quality_json,'$.FromAssignment'),0) ELSE 0 END," +
        $"CASE WHEN {SampleIsActiveSql()} THEN 0 ELSE 1 END,review_reason," +
        "CASE WHEN json_valid(quality_json) THEN json_extract(quality_json,'$.Components') END," +
        "(SELECT group_concat(entry,char(10)) FROM (SELECT occurred_at || ' · ' || json_extract(details_json,'$.Reason') AS entry" +
        " FROM identity_changes WHERE related_id=voice_samples.id AND kind='sample_reviewed' ORDER BY occurred_at DESC)),user_confirmed," +
        "CASE WHEN json_valid(quality_json) THEN json_extract(quality_json,'$.LearningProof') END";
    private readonly SqliteConnection db;
    private readonly string samplesDirectory;
    public VoiceRepository(string databasePath,string samplesDirectory)
    {
        this.samplesDirectory = Path.GetFullPath(samplesDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        Directory.CreateDirectory(samplesDirectory);
        db = MeetingAudioAgent.Core.Storage.SqliteDatabase.Open(databasePath);
        try
        {
        using var version = db.CreateCommand(); version.CommandText = "PRAGMA user_version";
        var current = (long)version.ExecuteScalar()!;
        if (current > 3) { db.Dispose(); throw new InvalidOperationException("声音资料库版本较新，请使用新版程序。"); }
        if (current == 0)
        {
            using var tx = db.BeginTransaction();
            Execute("""
                CREATE TABLE persons(id TEXT PRIMARY KEY, name TEXT NOT NULL, created_at TEXT NOT NULL);
                CREATE TABLE voice_samples(id TEXT PRIMARY KEY, person_id TEXT NOT NULL REFERENCES persons(id), recording_id TEXT NOT NULL,
                    chunk_id TEXT NOT NULL, file_name TEXT NOT NULL UNIQUE, source_path TEXT NOT NULL, ranges_json TEXT NOT NULL,
                    model_version TEXT NOT NULL, preprocessing_version TEXT NOT NULL, created_at TEXT NOT NULL,
                    quality_json TEXT NOT NULL, embedding BLOB NOT NULL, dimensions INTEGER NOT NULL, source_hash TEXT NOT NULL);
                CREATE INDEX samples_person ON voice_samples(person_id);
                CREATE TABLE identity_changes(id TEXT PRIMARY KEY, kind TEXT NOT NULL, person_id TEXT, related_id TEXT, occurred_at TEXT NOT NULL);
                PRAGMA user_version=1;
                """,tx); tx.Commit();
        }
        if (current < 2)
        {
            // Existing archives receive a recoverable SQLite online backup before upgrade.
            if (current != 0) BackupDatabase(databasePath+".pre-v2-"+Guid.NewGuid().ToString("N")+".bak");
            using var tx=db.BeginTransaction();
            Execute("ALTER TABLE identity_changes ADD COLUMN details_json TEXT NOT NULL DEFAULT '{}'; ALTER TABLE voice_samples ADD COLUMN user_confirmed INTEGER NOT NULL DEFAULT 1 CHECK(user_confirmed=1); PRAGMA user_version=2;",tx);
            tx.Commit();
        }
        if (current < 3) MigrateSampleReview(databasePath, current);
        Execute("""
            CREATE TABLE IF NOT EXISTS sample_review_people(
                revision INTEGER NOT NULL, person_id TEXT NOT NULL, PRIMARY KEY(revision, person_id));
            CREATE INDEX IF NOT EXISTS voice_identity_kind_related ON identity_changes(kind,related_id);
            CREATE INDEX IF NOT EXISTS voice_samples_source_hash ON voice_samples(source_hash COLLATE NOCASE);
            CREATE TABLE IF NOT EXISTS person_aliases(
                person_id TEXT PRIMARY KEY REFERENCES persons(id) ON DELETE CASCADE, aliases TEXT NOT NULL);
            """);
        RecoverPendingDeletes();
        }
        catch { db.Dispose(); throw; }
    }
    public IReadOnlyList<PersonProfile> Persons()
    {
        using var q = db.CreateCommand();
        q.CommandText = """
            SELECT p.id, p.name, COUNT(s.id),
                CASE WHEN COUNT(DISTINCT s.model_version)=1 THEN MAX(s.model_version) ELSE NULL END, a.aliases,
                COALESCE((SELECT kind='page_learning_paused' FROM identity_changes
                    WHERE person_id=p.id AND kind IN ('page_learning_paused','page_learning_resumed')
                    ORDER BY rowid DESC LIMIT 1),0)
            FROM persons p LEFT JOIN voice_samples s ON p.id=s.person_id LEFT JOIN person_aliases a ON p.id=a.person_id
            GROUP BY p.id, p.name, a.aliases ORDER BY p.name, p.id
            """;
        using var r = q.ExecuteReader(); var list = new List<PersonProfile>();
        while (r.Read()) list.Add(new(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetInt32(2), r.IsDBNull(3) ? null : r.GetString(3))
        {
            AliasText = r.IsDBNull(4) ? null : r.GetString(4), PageLearningPaused = r.GetBoolean(5)
        });
        return list;
    }
    public PersonProfile Create(string name)
    {
        var profile = new PersonProfile(Guid.NewGuid(),ValidateName(name),0,null);
        Mutate(tx => { Execute("INSERT INTO persons VALUES($id,$name,$at)",tx,("$id",profile.Id.ToString()),("$name",profile.Name),("$at",DateTimeOffset.UtcNow.ToString("O"))); History("created",profile.Id,null,tx,new { Name=profile.Name }); }); return profile;
    }
    public void EnsurePerson(Guid id)
    {
        using var q = db.CreateCommand(); q.CommandText = "SELECT COUNT(*) FROM persons WHERE id=$id"; q.Parameters.AddWithValue("$id",id.ToString());
        if ((long)q.ExecuteScalar()! != 1) throw new InvalidOperationException("人物档案不存在。");
    }
    public void Rename(Guid id,string name)
    {
        EnsurePerson(id); var validated = ValidateName(name); var previous=Persons().Single(x=>x.Id==id).Name;
        Mutate(tx => { Execute("UPDATE persons SET name=$name WHERE id=$id",tx,("$name",validated),("$id",id.ToString())); History("renamed",id,null,tx,new { PreviousName=previous,NewName=validated }); });
    }
    public void SetAliases(Guid personId, IReadOnlyList<string> aliases)
    {
        var text = PersonAliases.Format(aliases);
        EnsurePerson(personId);
        Mutate(tx => SaveAliases(personId, text, tx));
    }

    private void SaveAliases(Guid personId, string aliases, SqliteTransaction tx) => Execute("""
        INSERT INTO person_aliases(person_id, aliases) VALUES($id, $aliases)
        ON CONFLICT(person_id) DO UPDATE SET aliases=excluded.aliases
        """, tx, ("$id", personId.ToString()), ("$aliases", aliases));
    public IReadOnlyList<VoiceSampleInfo> Samples(Guid? personId = null)
    {
        using var q = db.CreateCommand(); q.CommandText = $"SELECT {SampleColumns} FROM voice_samples" + (personId.HasValue?" WHERE person_id=$id":"") + " ORDER BY created_at,id";
        if (personId.HasValue) q.Parameters.AddWithValue("$id",personId.Value.ToString());
        return ReadSamples(q);
    }
    public IReadOnlyList<VoiceSampleInfo> SamplesFromSource(string sourceHash)
    {
        using var q = db.CreateCommand();
        q.CommandText = $"SELECT {SampleColumns} FROM voice_samples WHERE source_hash=$hash COLLATE NOCASE ORDER BY created_at,id";
        q.Parameters.AddWithValue("$hash", sourceHash);
        return ReadSamples(q);
    }
    public bool SkipHistoricalEnrollment(Guid personId, Guid chunkId, string sourceHash, string qualityKey)
    {
        using var query = db.CreateCommand();
        query.CommandText = """
            WITH RECURSIVE owners(id) AS (
                SELECT $person
                UNION
                SELECT merged.person_id FROM identity_changes merged JOIN owners ON merged.related_id=owners.id
                WHERE merged.kind='merged' AND merged.person_id IS NOT NULL
            )
            SELECT EXISTS (
                SELECT 1 FROM identity_changes
                WHERE kind='backfill_quality_rejected' AND related_id=$chunk AND person_id=$person
                  AND json_extract(details_json,'$.QualityKey')=$key
                UNION ALL
                SELECT 1 FROM identity_changes removed
                LEFT JOIN identity_changes original ON original.kind='sample_registered' AND original.related_id=removed.related_id
                WHERE removed.kind='sample_removed' AND removed.person_id IN (SELECT id FROM owners)
                  AND (json_extract(original.details_json,'$.ChunkId')=$chunk COLLATE NOCASE
                       OR json_extract(original.details_json,'$.SourceSha256')=$hash COLLATE NOCASE
                       OR json_extract(original.details_json,'$.ChunkId') IS NULL)
            );
            """;
        query.Parameters.AddWithValue("$person", personId.ToString());
        query.Parameters.AddWithValue("$chunk", chunkId.ToString());
        query.Parameters.AddWithValue("$hash", sourceHash);
        query.Parameters.AddWithValue("$key", qualityKey);
        return (long)query.ExecuteScalar()! != 0;
    }
    public void RecordHistoricalQualityRejection(Guid personId, Guid chunkId, string qualityKey) =>
        Mutate(tx => History("backfill_quality_rejected", personId, chunkId, tx, new { QualityKey = qualityKey }));
    private IReadOnlyList<VoiceSampleInfo> ReadSamples(SqliteCommand query)
    {
        using var reader = query.ExecuteReader();
        var samples = new List<VoiceSampleInfo>();
        while (reader.Read())
        {
            samples.Add(new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Guid.Parse(reader.GetString(2)),
                ManagedPath(reader.GetString(3)), JsonSerializer.Deserialize<TimeRange[]>(reader.GetString(4))!,
                reader.GetString(5), reader.GetString(6), DateTimeOffset.Parse(reader.GetString(7)))
            {
                IsPaused = reader.GetInt64(10) != 0,
                ReviewReason = reader.GetString(11),
                ReviewHistory = reader.IsDBNull(13) ? string.Empty : reader.GetString(13),
                Components = reader.IsDBNull(12) ? [] : JsonSerializer.Deserialize<VoiceSampleComponent[]>(reader.GetString(12)) ?? [],
                ChunkId = Guid.Parse(reader.GetString(8)),
                FromAssignment = reader.GetInt64(9) != 0,
                FromAutomaticMeetingPage = reader.GetInt64(14) == 0,
                LearningProof = reader.IsDBNull(15) ? null : JsonSerializer.Deserialize<MeetingLearningProof>(reader.GetString(15))
            });
        }
        return samples;
    }
    public IReadOnlyList<VoiceVector> Vectors(bool includeCandidates = false)
    {
        using var q = db.CreateCommand();
        q.CommandText = $"""
            SELECT person_id,model_version,preprocessing_version,embedding,dimensions,id,user_confirmed,recording_id,
                CASE WHEN user_confirmed=0 AND json_valid(quality_json) THEN json_extract(quality_json,'$.LearningProof') END,
                source_hash,review_reason FROM voice_samples WHERE {SampleIsActiveSql()}
                OR ($candidates AND user_confirmed=0 AND is_paused=1 AND review_reason=$waiting)
            """;
        q.Parameters.AddWithValue("$candidates", includeCandidates);
        q.Parameters.AddWithValue("$waiting", VoiceSampleInfo.MeetingCandidateReason);
        using var r = q.ExecuteReader(); var vectors = new List<VoiceVector>();
        while(r.Read())
        {
            var bytes = (byte[])r[3]; var dimensions = r.GetInt32(4);
            if (dimensions <= 0 || bytes.Length != dimensions*4) throw new InvalidOperationException("人物声音向量损坏，请删除该样本或从备份恢复。");
            var values = new float[dimensions]; Buffer.BlockCopy(bytes,0,values,0,bytes.Length);
            vectors.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),r.GetString(2),values)
            {
                SampleId = Guid.Parse(r.GetString(5)),
                AutomaticMeetingRecordingId = r.GetInt64(6) == 0 ? Guid.Parse(r.GetString(7)) : null,
                SourceRecordingId = Guid.Parse(r.GetString(7)), SourceHash = r.GetString(9),
                Learning = r.IsDBNull(8) ? null : JsonSerializer.Deserialize<MeetingLearningProof>(r.GetString(8)),
                Candidate = !r.GetBoolean(6) && r.GetString(10) == VoiceSampleInfo.MeetingCandidateReason
            });
        }
        return vectors;
    }
    public float[]? FindEnrolledEmbedding(string hash, IReadOnlyList<TimeRange> ranges, string model, string preprocessing)
    {
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT embedding FROM voice_samples WHERE source_hash=$hash COLLATE NOCASE
                AND ranges_json=$ranges AND model_version=$model AND preprocessing_version=$preprocessing LIMIT 1
            """;
        query.Parameters.AddWithValue("$hash", hash);
        query.Parameters.AddWithValue("$ranges", JsonSerializer.Serialize(ranges));
        query.Parameters.AddWithValue("$model", model);
        query.Parameters.AddWithValue("$preprocessing", preprocessing);
        if (query.ExecuteScalar() is not byte[] data || data.Length == 0 || data.Length % sizeof(float) != 0) return null;
        var vector = new float[data.Length / sizeof(float)];
        Buffer.BlockCopy(data, 0, vector, 0, data.Length);
        return vector.Any(value => value != 0) && vector.All(float.IsFinite) ? vector : null;
    }
    public void Add(VoiceSampleInfo info,Guid chunkId,string sourcePath,float[] vector,SelectedVoice quality,string hash,
        string? automaticPersonName = null)
    {
        if (automaticPersonName is null) EnsurePerson(info.PersonId);
        else automaticPersonName = ValidateName(automaticPersonName);
        if (info.FromAutomaticMeetingPage || automaticPersonName is not null) AllowAutomaticMeetingPageSamples();
        var automatic = info.FromAutomaticMeetingPage || automaticPersonName is not null;
        var blob = new byte[vector.Length*4]; Buffer.BlockCopy(vector,0,blob,0,blob.Length);
        Mutate(tx =>
        {
            if (automaticPersonName is not null)
            {
                Execute("INSERT INTO persons(id,name,created_at) VALUES($id,$name,$at)", tx, ("$id",info.PersonId.ToString()),
                    ("$name",automaticPersonName),("$at",info.CreatedAt.ToString("O")));
                History("meeting_page_person_created",info.PersonId,info.RecordingId,tx,new { Name=automaticPersonName });
            }
            Execute("INSERT INTO voice_samples(id,person_id,recording_id,chunk_id,file_name,source_path,ranges_json,model_version,preprocessing_version,created_at,quality_json,embedding,dimensions,source_hash,user_confirmed) VALUES($id,$person,$recording,$chunk,$file,$source,$ranges,$model,$preprocess,$at,$quality,$embedding,$dim,$hash,$confirmed)",tx,
                ("$id",info.Id.ToString()),("$person",info.PersonId.ToString()),("$recording",info.RecordingId.ToString()),("$chunk",chunkId.ToString()),
                ("$file",Path.GetFileName(info.AudioPath)),("$source",sourcePath),("$ranges",JsonSerializer.Serialize(info.Ranges)),("$model",info.ModelVersion),
                ("$preprocess",info.PreprocessingVersion),("$at",info.CreatedAt.ToString("O")),("$quality",JsonSerializer.Serialize(new { quality.Rms,quality.EffectiveVoiceMs,quality.ClippedRatio,info.FromAssignment,info.Components,info.LearningProof })),("$embedding",blob),("$dim",vector.Length),("$hash",hash),("$confirmed",!automatic));
            if (automatic || info.IsPaused)
                Execute("UPDATE voice_samples SET is_paused=1,review_reason=$reason WHERE id=$id", tx,
                    ("$reason", info.IsPaused ? info.ReviewReason : AutomaticActiveReason), ("$id",info.Id.ToString()));
            History("sample_registered",info.PersonId,info.Id,tx,new { UserConfirmed=!automatic,RecordingId=info.RecordingId,ChunkId=chunkId,SourceSha256=hash,info.FromAssignment,info.IsPaused,info.ReviewReason });
        });
    }
    public void RemoveSample(Guid sampleId)
    {
        var info = Samples().SingleOrDefault(x => x.Id == sampleId) ?? throw new InvalidOperationException("声音样本不存在。");
        WithStagedDeletes([info.AudioPath],() => Mutate(tx => { Execute("DELETE FROM voice_samples WHERE id=$id",tx,("$id",sampleId.ToString())); History("sample_removed",info.PersonId,sampleId,tx); PauseOrphanedSupplements(tx); MarkReviewPending(tx, info.PersonId); }));
    }
    public void Merge(Guid source,Guid target)
    {
        if (source == target) throw new ArgumentException("请选择两个不同人物。");
        EnsurePerson(source); EnsurePerson(target);
        var people = Persons();
        var from = people.Single(person => person.Id == source);
        var to = people.Single(person => person.Id == target);
        Mutate(tx =>
        {
            if (!string.IsNullOrEmpty(from.AliasText))
                SaveAliases(target, PersonAliases.Format(PersonAliases.Split(to.AliasText ?? "")
                    .Concat(PersonAliases.Split(from.AliasText)).ToArray()), tx);
            if (from.PageLearningPaused)
                History("page_learning_paused", target, null, tx);
            Execute("UPDATE voice_samples SET person_id=$target WHERE person_id=$source", tx, ("$target", target.ToString()), ("$source", source.ToString()));
            Execute("DELETE FROM persons WHERE id=$id", tx, ("$id", source.ToString()));
            History("merged", source, target, tx, new { SourceName = from.Name, TargetName = to.Name });
        });
    }
    public void Delete(Guid id)
    {
        EnsurePerson(id); var paths = Samples(id).Select(x => x.AudioPath).ToArray();
        WithStagedDeletes(paths,() => Mutate(tx => { Execute("DELETE FROM voice_samples WHERE person_id=$id",tx,("$id",id.ToString())); Execute("DELETE FROM persons WHERE id=$id",tx,("$id",id.ToString())); History("deleted",id,null,tx); }));
    }
    public void BackupDatabase(string destination)
    {
        using var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=destination,Pooling=false }.ToString()); target.Open(); db.BackupDatabase(target);
    }
    private void RecoverPendingDeletes()
    {
        var registered = Samples().Select(x => x.AudioPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var staged in Directory.EnumerateFiles(samplesDirectory,"*.pending-delete"))
        {
            var original = staged[..^".pending-delete".Length];
            if (registered.Contains(original) && !File.Exists(original)) File.Move(staged,original);
            else File.Delete(staged);
        }
    }
    private static void WithStagedDeletes(IReadOnlyList<string> paths,Action mutation)
    {
        var staged = new List<string>();
        try
        {
            foreach (var path in paths) if (File.Exists(path)) { File.Move(path,path+".pending-delete"); staged.Add(path); }
            mutation();
        }
        catch { foreach (var path in staged) if (File.Exists(path+".pending-delete")) File.Move(path+".pending-delete",path); throw; }
        foreach (var path in staged) File.Delete(path+".pending-delete");
    }
    private string ManagedPath(string fileName)
    {
        if (Path.GetFileName(fileName) != fileName || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(fileName),"N",out _) || Path.GetExtension(fileName) != ".wav") throw new InvalidOperationException("声音样本路径无效。");
        return Path.Combine(samplesDirectory,fileName);
    }
    private static string ValidateName(string name)
    {
        var result = name.Trim(); if (result.Length is 0 or > 100) throw new ArgumentException("人物姓名需要1到100个字符。"); return result;
    }
    private void Mutate(Action<SqliteTransaction> action) { using var tx = db.BeginTransaction(); action(tx); tx.Commit(); }
    private void History(string kind,Guid person,Guid? related,SqliteTransaction tx,object? details=null) => Execute("INSERT INTO identity_changes(id,kind,person_id,related_id,occurred_at,details_json) VALUES($id,$kind,$person,$related,$at,$details)",tx,("$id",Guid.NewGuid().ToString()),("$kind",kind),("$person",person.ToString()),("$related",related?.ToString() ?? (object)DBNull.Value),("$at",DateTimeOffset.UtcNow.ToString("O")),("$details",JsonSerializer.Serialize(details ?? new {})));
    private void Execute(string sql,SqliteTransaction? tx = null,params (string Name,object Value)[] parameters)
    {
        using var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql;
        foreach (var p in parameters) command.Parameters.AddWithValue(p.Name,p.Value); command.ExecuteNonQuery();
    }
    public void Dispose() => db.Dispose();
}
