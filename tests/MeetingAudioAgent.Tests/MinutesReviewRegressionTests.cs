using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Settings;
using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Tests;

/// <summary>Independent review regressions, authored separately from the implementation.</summary>
public sealed class MinutesReviewRegressionTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "minutes-independent-review-" + Guid.NewGuid());
    private MeetingMinutesRepository Open() { var repo = new MeetingMinutesRepository(new AppPaths(root)); repo.Initialize(); return repo; }
    private static MinutesJob Job(Guid meeting, string key) => new(Guid.NewGuid(), MinutesJobKind.Meeting,
        meeting.ToString(), key, MinutesJobState.Queued, "input", "config", "template", "{}", "{}", DateTimeOffset.UtcNow);
    private static MinutesVersion Version(Guid meeting, MinutesArtifact artifact) => new(Guid.NewGuid(), meeting,
        DateTimeOffset.UtcNow, "input", "config", "template", artifact);

    [Fact]
    public void Reused_model_item_number_does_not_confirm_an_unrelated_new_question()
    {
        var repo = Open(); var id = Guid.NewGuid(); var source = MeetingMinutesRepositoryTests.Source(id);
        repo.SaveMeeting(new(id, "fixture", null, null, null, null, source, RecordingState.Completed, false));
        var artifact = MinutesTestData.Artifact(source);
        artifact = artifact with { Auxiliary = artifact.Auxiliary with { Questions = [new("U1", "确认接口版本。", ["line-1"])] } };
        var first = Version(id, artifact); repo.SaveGeneratedVersion(repo.EnsureJob(Job(id, "one")), first);
        var question = Assert.Single(repo.GetQuestions(id)); repo.SetQuestionConfirmed(question.Id, true);
        var nextArtifact = artifact with { Auxiliary = artifact.Auxiliary with { Questions = [new("U1", "确认完全不同的截止期限。", ["line-1"])] } };
        var next = Version(id, nextArtifact); repo.SaveGeneratedVersion(repo.EnsureJob(Job(id, "two")), next); repo.UseVersion(id, next.Id);
        var current = Assert.Single(repo.GetQuestions(id), q => q.IsCurrent);
        Assert.Equal("确认完全不同的截止期限。", current.Text);
        Assert.False(current.Confirmed);
        Assert.Contains(repo.GetQuestions(id), q => !q.IsCurrent && q.Confirmed && q.Text == "确认接口版本。");
    }

    [Fact]
    public void Confirmation_follows_same_question_across_model_reordering()
    {
        var repo = Open(); var id = Guid.NewGuid(); var source = MeetingMinutesRepositoryTests.Source(id);
        repo.SaveMeeting(new(id, "fixture", null, null, null, null, source, RecordingState.Completed, false));
        var artifact = MinutesTestData.Artifact(source);
        artifact = artifact with { Auxiliary = artifact.Auxiliary with { Questions = [new("U1", "确认接口版本。", ["line-1"]), new("U2", "确认截止期限。", ["line-1"])] } };
        var first = Version(id, artifact); repo.SaveGeneratedVersion(repo.EnsureJob(Job(id, "one")), first);
        repo.SetQuestionConfirmed(repo.GetQuestions(id).Single(q => q.Text == "确认接口版本。").Id, true);
        var nextArtifact = artifact with { Auxiliary = artifact.Auxiliary with { Questions = [new("U1", "确认截止期限。", ["line-1"]), new("U2", "确认接口版本。", ["line-1"])] } };
        var next = Version(id, nextArtifact); repo.SaveGeneratedVersion(repo.EnsureJob(Job(id, "two")), next); repo.UseVersion(id, next.Id);
        Assert.True(repo.GetQuestions(id).Single(q => q.IsCurrent && q.Text == "确认接口版本。").Confirmed);
        Assert.False(repo.GetQuestions(id).Single(q => q.IsCurrent && q.Text == "确认截止期限。").Confirmed);
    }

    [Fact]
    public void Approved_optional_flow_note_can_be_omitted_without_breaking_plaintext()
    {
        var artifact = MinutesTestData.Artifact(MeetingMinutesRepositoryTests.Source(Guid.NewGuid()));
        var data = JsonNode.Parse(artifact.DataJson)!.AsObject();
        data["flow"] = JsonNode.Parse("""{"caption":"真实流程","steps":[{"title":"准备","items":["整理原文。"]},{"title":"核对","items":["确认内容。"]}]}""");
        ApprovedMinutesTemplate.ValidateData(data);
        var text = ApprovedMinutesTemplate.RenderPlainText(data.ToJsonString());
        Assert.Contains("真实流程", text);
    }

    [Fact]
    public async Task Manual_day_input_cannot_reintroduce_previous_machine_conclusion_or_invent_original_refs()
    {
        var id = Guid.NewGuid(); var client = new DayClient(id);
        var old = new MeetingAuxiliary("会议", "已批准方案。", [new("I1", "已批准方案。", ["old-line"])], []);
        var input = new DayMeetingInput(id, "会议", "人工修订：已否决方案。", old, true, "已否决方案。");
        var result = await new MinutesGenerator(client).GenerateDayAsync(new(2026, 11, 17), "Asia/Shanghai", [input],
            new TextApiConfiguration("https://fixture.invalid/v1", "fixture"), new PassthroughCheckpoint());
        Assert.Contains("已否决方案", client.User);
        Assert.DoesNotContain("已批准方案", client.User);
        var point = Assert.Single(result.Highlights);
        Assert.Equal(id, Assert.Single(point.MeetingIds));
        Assert.Empty(point.LineIds![id]);
    }
    private sealed class PassthroughCheckpoint : IGenerationCheckpoint
    {
        public Task<string> GetOrRequestAsync(string stepKey, string requestFingerprint,
            Func<CancellationToken, Task<string>> request, CancellationToken ct = default) => request(ct);
        public Task InvalidateAsync(string stepKey, CancellationToken ct = default) => Task.CompletedTask;
    }
    private sealed class DayClient(Guid id) : ITextCompletionClient
    {
        internal string User = "";
        public Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            User = userPrompt;
            return Task.FromResult("{\"day\":\"2026-11-17\",\"mode\":\"today\",\"coverage\":\"当前人工纪要\",\"overview\":null,\"items\":[{\"text\":\"方案已否决\",\"detail\":null,\"sources\":[{\"meeting_id\":\"" + id + "\",\"refs\":[]}]}]}");
        }
        public Task<TextConnectionResult> TestConnectionAsync(TextApiConfiguration configuration, string? unsavedApiKey = null,
            CancellationToken ct = default) => throw new NotSupportedException();
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(root)) Directory.Delete(root, true); }
}
