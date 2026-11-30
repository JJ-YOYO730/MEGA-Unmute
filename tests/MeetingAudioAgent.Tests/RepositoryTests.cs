using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Domain;
namespace MeetingAudioAgent.Tests;
public sealed class RepositoryTests : IDisposable
{
    readonly string root=Path.Combine(Path.GetTempPath(),"repo-test-"+Guid.NewGuid());
    [Fact] public void Content_dedup_and_local_manual_judgment_survive_reopen()
    {
        var paths=AppPaths.CreateDefault(root); var repo=new SqliteRepository(paths); repo.Initialize();
        var r=new Recording(Guid.NewGuid(),"fixture","samehash","cache","cfg",RecordingState.Ready);
        repo.SaveRecording(r,new(Guid.NewGuid(),"one.wav",1,DateTimeOffset.UtcNow,"one"));
        var second=repo.SaveRecording(r with{Id=Guid.NewGuid()},new(Guid.NewGuid(),"two.wav",1,DateTimeOffset.UtcNow,"two")); Assert.Equal(r.Id,second.Id);
        var chunk=new Chunk(Guid.NewGuid(),r.Id,0,"cfg","piece.wav",0,16000,16000,"h"); repo.SaveChunk(chunk);
        Assert.ThrowsAny<Exception>(()=>repo.SaveChunk(chunk with{Id=Guid.NewGuid()}));
        var person=Guid.NewGuid(); repo.SaveUtterances([new(Guid.NewGuid(),r.Id,chunk.Id,0,"original","edited","0",0,1000,0,1000,ManualPersonId:person,IdentitySource:IdentitySource.Manual,IsLocked:true)]);
        var reopened=new SqliteRepository(paths); reopened.Initialize(); var u=Assert.Single(reopened.GetUtterances(r.Id)); Assert.Equal(person,u.PersonId); Assert.True(u.IsLocked); Assert.Equal("edited",u.DisplayText); Assert.Equal(2,reopened.GetSources(r.Id).Count);
    }
    [Fact] public void Migration_error_rolls_back_and_keeps_recoverable_backup()
    {
        Directory.CreateDirectory(root);var paths=AppPaths.CreateDefault(root);using(var c=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={paths.DatabasePath};Pooling=false")){c.Open();using var cmd=c.CreateCommand();cmd.CommandText="CREATE TABLE recordings(id INTEGER PRIMARY KEY); INSERT INTO recordings VALUES(42);";cmd.ExecuteNonQuery();}
        Assert.ThrowsAny<Exception>(()=>new SqliteRepository(paths).Initialize());using(var c=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={paths.DatabasePath};Pooling=false")){c.Open();using var cmd=c.CreateCommand();cmd.CommandText="SELECT id FROM recordings";Assert.Equal(42L,cmd.ExecuteScalar());cmd.CommandText="PRAGMA user_version";Assert.Equal(0L,cmd.ExecuteScalar());}Assert.Single(Directory.GetFiles(root,"*.backup-*"));
    }
    [Fact] public void Prepared_chunks_and_recording_checkpoint_are_atomic()
    {
        var repo=new SqliteRepository(AppPaths.CreateDefault(root));repo.Initialize();var r=new Recording(Guid.NewGuid(),"fixture","hash","snap","cfg",RecordingState.Preprocessing);repo.SaveRecording(r);
        var c=new Chunk(Guid.NewGuid(),r.Id,0,"cfg","fixture.wav",0,1,16000,"hash");
        Assert.ThrowsAny<Exception>(()=>repo.SavePreparedChunks(r,[c,c with{Id=Guid.NewGuid()}]));Assert.Empty(repo.GetChunks());Assert.Equal(RecordingState.Preprocessing,repo.GetRecording(r.Id).State);
        repo.SavePreparedChunks(r,[c,c with{Id=Guid.NewGuid(),Index=1,StartSample=1}]);Assert.Equal(2,repo.GetChunks().Count);Assert.Equal(RecordingState.Transcribing,repo.GetRecording(r.Id).State);
    }
    [Fact] public void Text_correction_history_is_separate_from_original_asr_result()
    {
        var repo=new SqliteRepository(AppPaths.CreateDefault(root));repo.Initialize();var id=Guid.NewGuid();repo.SaveTextChange(new(Guid.NewGuid(),id,null,"first edit",DateTimeOffset.UtcNow));repo.SaveTextChange(new(Guid.NewGuid(),id,"first edit","second edit",DateTimeOffset.UtcNow));Assert.Equal(2,repo.GetTextChanges(id).Count);Assert.Null(repo.GetTextChanges(id)[0].PreviousEditedText);Assert.Equal("first edit",repo.GetTextChanges(id)[1].PreviousEditedText);
    }
    [Fact] public async Task Late_chunk_summary_uses_latest_transaction_snapshot_and_cannot_regress_completed_state()
    {
        var repo=new SqliteRepository(AppPaths.CreateDefault(root));repo.Initialize();var r=new Recording(Guid.NewGuid(),"fixture","hash","snapshot","cfg",RecordingState.Transcribing,AutoEligible:true,RequiresUserConfirmation:true);repo.SaveRecording(r);
        var first=new Chunk(Guid.NewGuid(),r.Id,0,"cfg","first.wav",0,16000,16000,"h");var last=first with{Id=Guid.NewGuid(),Index=1,StartSample=16000};repo.SaveChunk(first);repo.SaveChunk(last);
        var oldSnapshotReady=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var allowLateRefresh=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late=Task.Run(async()=>{repo.SaveChunk(first with{State=ChunkState.Completed});var old=repo.GetChunks(r.Id);Assert.Contains(old,c=>c.State==ChunkState.Pending);oldSnapshotReady.SetResult();await allowLateRefresh.Task;repo.RefreshRecordingState(r.Id);});
        await oldSnapshotReady.Task.WaitAsync(TimeSpan.FromSeconds(5));try{repo.SaveChunk(last with{State=ChunkState.Completed});repo.RefreshRecordingState(r.Id);}finally{allowLateRefresh.TrySetResult();}await late.WaitAsync(TimeSpan.FromSeconds(5));
        var current=repo.GetRecording(r.Id);Assert.Equal(RecordingState.Completed,current.State);Assert.True(current.AutoEligible);Assert.True(current.RequiresUserConfirmation);Assert.Equal(r.SnapshotPath,current.SnapshotPath);
    }
    [Fact] public void Deduplication_removes_empty_waiting_candidate_and_preserves_both_sources()
    {
        var repo=new SqliteRepository(AppPaths.CreateDefault(root));repo.Initialize();var a=new Recording(Guid.NewGuid(),"one",null,null,"cfg",RecordingState.WaitingStable);var b=a with{Id=Guid.NewGuid(),Name="two"};var sourceA=new SourceVersion(Guid.NewGuid(),"one.wav",10,DateTimeOffset.UtcNow,"one");var sourceB=new SourceVersion(Guid.NewGuid(),"two.wav",10,DateTimeOffset.UtcNow,"two");
        repo.SaveRecording(a,sourceA);repo.SaveRecording(b,sourceB);Assert.Equal(2,repo.GetRecordings().Count);repo.SaveRecording(a with{ContentHash="same-content",SnapshotPath="snap",State=RecordingState.Ready},sourceA);
        var kept=repo.SaveRecording(b with{ContentHash="same-content",SnapshotPath="snap",State=RecordingState.Ready},sourceB);Assert.Equal(a.Id,kept.Id);Assert.Equal(a.Id,Assert.Single(repo.GetRecordings()).Id);var sources=repo.GetSources(a.Id);Assert.Equal(2,sources.Count);Assert.Contains(sources,s=>s.Id==sourceA.Id);Assert.Contains(sources,s=>s.Id==sourceB.Id);Assert.Empty(repo.GetSources(b.Id));
    }
    [Fact] public void Deduplication_keeps_candidates_that_already_have_chunk_or_attempt_history()
    {
        var repo=new SqliteRepository(AppPaths.CreateDefault(root));repo.Initialize();var a=new Recording(Guid.NewGuid(),"one","same-content","snap","cfg",RecordingState.Ready);var b=new Recording(Guid.NewGuid(),"two",null,null,"cfg",RecordingState.WaitingStable);var s=new SourceVersion(Guid.NewGuid(),"two.wav",10,DateTimeOffset.UtcNow,"two");repo.SaveRecording(a);repo.SaveRecording(b,s);
        var c=new Chunk(Guid.NewGuid(),b.Id,0,"cfg","piece.wav",0,16000,16000,"h");repo.SaveChunk(c);var attempt=new Attempt(Guid.NewGuid(),c.Id,1,AttemptState.Uncertain,DateTimeOffset.UtcNow);repo.SaveAttempt(attempt);
        repo.SaveRecording(b with{ContentHash="same-content",State=RecordingState.Ready},s);Assert.Equal(2,repo.GetRecordings().Count);Assert.Equal(b.Id,repo.GetRecording(b.Id).Id);Assert.Equal(attempt.Id,Assert.Single(repo.GetAttempts(c.Id)).Id);
    }
    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if(Directory.Exists(root)) Directory.Delete(root,true); }
}
