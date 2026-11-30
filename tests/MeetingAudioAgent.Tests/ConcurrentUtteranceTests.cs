using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
namespace MeetingAudioAgent.Tests;

public sealed class ConcurrentUtteranceTests:IDisposable
{
    readonly string root=Path.Combine(Path.GetTempPath(),"utterance-concurrency-"+Guid.NewGuid());
    readonly SqliteRepository repository;
    readonly Guid recordingId=Guid.NewGuid();
    readonly Guid utteranceId=Guid.NewGuid();
    public ConcurrentUtteranceTests()
    {
        repository=new(AppPaths.CreateDefault(root));repository.Initialize();
        repository.SaveRecording(new(recordingId,"fixture","fixture-hash","snapshot","cfg",RecordingState.Completed));
        var chunk=new Chunk(Guid.NewGuid(),recordingId,0,"cfg","unused.wav",0,16000,16000,"fixture-hash",ChunkState.Completed);repository.SaveChunk(chunk);
        repository.SaveUtterances([new(utteranceId,recordingId,chunk.Id,0,"original",null,"0",0,1000,0,1000)]);
    }
    [Fact] public async Task Completed_match_waiting_to_commit_cannot_overwrite_later_manual_text_and_lock()
    {
        var inferenceReady=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCommit=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var suggested=Guid.NewGuid();var confirmed=Guid.NewGuid();
        var background=Task.Run(async()=>
        {
            var stale=Assert.Single(repository.GetUtterances(recordingId));
            var match=new VoiceMatchResult(suggested,0.9f,0.2f,"fixture match");
            inferenceReady.SetResult();await allowCommit.Task;
            repository.ApplyVoiceMatch([stale.Id],match);
        });
        await inferenceReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            repository.UpdateUtteranceText(utteranceId,"human correction");
            repository.AssignUtterancePerson([utteranceId],confirmed,true);
        }
        finally{allowCommit.TrySetResult();}
        await background.WaitAsync(TimeSpan.FromSeconds(5));
        var current=Assert.Single(repository.GetUtterances(recordingId));Assert.Equal("human correction",current.EditedText);Assert.Equal(confirmed,current.ManualPersonId);Assert.True(current.IsLocked);Assert.Null(current.SuggestedPersonId);Assert.Equal(IdentitySource.Manual,current.IdentitySource);
    }
    [Fact] public async Task Concurrent_manual_text_and_identity_updates_preserve_both_across_repository_connections()
    {
        var second=new SqliteRepository(AppPaths.CreateDefault(root));second.Initialize();
        for(var i=0;i<8;i++)
        {
            var person=Guid.NewGuid();var text="human edit "+i;
            using var barrier=new Barrier(3);
            var edit=Task.Run(()=>{Assert.Single(repository.GetUtterances(recordingId));barrier.SignalAndWait();repository.UpdateUtteranceText(utteranceId,text);});
            var identity=Task.Run(()=>{Assert.Single(second.GetUtterances(recordingId));barrier.SignalAndWait();second.AssignUtterancePerson([utteranceId],person,true);});
            barrier.SignalAndWait();await Task.WhenAll(edit,identity).WaitAsync(TimeSpan.FromSeconds(5));
            var current=Assert.Single(repository.GetUtterances(recordingId));Assert.Equal(text,current.EditedText);Assert.Equal(person,current.ManualPersonId);Assert.True(current.IsLocked);
        }
        Assert.Equal(8,repository.GetTextChanges(utteranceId).Count);
    }
    [Fact] public void Match_and_person_reference_changes_only_modify_their_own_fields()
    {
        var person=Guid.NewGuid();var merged=Guid.NewGuid();repository.UpdateUtteranceText(utteranceId,"latest human text");repository.ApplyVoiceMatch([utteranceId],new(person,0.9f,0.2f,"fixture match"));
        var current=Assert.Single(repository.GetUtterances(recordingId));Assert.Equal("latest human text",current.EditedText);Assert.Equal(person,current.SuggestedPersonId);
        repository.AssignUtterancePerson([utteranceId],person,true);repository.ReplacePersonReferences(person,merged,"merge");current=Assert.Single(repository.GetUtterances(recordingId));Assert.Equal("latest human text",current.EditedText);Assert.Equal(merged,current.ManualPersonId);Assert.True(current.IsLocked);
        repository.ReplacePersonReferences(merged,null,"delete");current=Assert.Single(repository.GetUtterances(recordingId));Assert.Equal("latest human text",current.EditedText);Assert.Null(current.PersonId);Assert.True(current.IsLocked);
    }
    public void Dispose(){Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();if(Directory.Exists(root))Directory.Delete(root,true);}
}
