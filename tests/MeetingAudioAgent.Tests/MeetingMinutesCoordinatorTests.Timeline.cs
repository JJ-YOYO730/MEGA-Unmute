using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Meetings.Storage;

namespace MeetingAudioAgent.Tests;

public sealed partial class MeetingMinutesCoordinatorTests
{
    [Fact]
    public async Task Indexed_timeline_retains_decisions_with_terms_absent_from_the_transcript_and_corrected_text()
    {
        await using var h = new Host();
        var ids = Enumerable.Range(0, 9).Select(i => h.Seed(RecordingState.Completed, name: $"timeline-{i}.wav")).ToArray();
        var edited = Assert.Single(h.Store.GetUtterances(ids[1]));
        h.Store.SaveUtterances([edited with { OriginalText = "决定按旧方案", EditedText = "决定按PAB旧方案" }]);
        await h.Start(backfillTitles: false);
        var repository = new MeetingMinutesRepository(h.Paths, backfillTitles: false);
        var source = (await h.Minutes.GetMeetingAsync(ids[0])).Source;
        var jobId = Guid.NewGuid();
        var job = repository.EnsureJob(new(jobId, MinutesJobKind.Meeting, ids[0].ToString(), "fixture-" + jobId,
            MinutesJobState.NotRequested, source.InputVersion, "fixture", h.Generator.TemplateVersion, "{}", "{}", DateTimeOffset.UtcNow));
        var template = TitledArtifact(source, "纪要证据");
        var artifact = template with { Auxiliary = template.Auxiliary with {
            DecisionEvidence = [new("d", "PAB按照调整后的方案", [Assert.Single(source.Lines).Id])]
        } };
        var version = new MinutesVersion(Guid.NewGuid(), ids[0], DateTimeOffset.UtcNow, source.InputVersion,
            "fixture", h.Generator.TemplateVersion, artifact);
        repository.SaveGeneratedVersion(job, version);
        var summaries = await h.Minutes.GetMeetingSummariesAsync();
        Assert.Equal(ids[0], Assert.Single(summaries, s => s.MayHaveDecisionEvidence).Id);
        Assert.True(MinutesVersionBrief.From(version).HasDecisionEvidence);
        var service = new FollowUpService(h.Paths, h.Minutes, h.Voice, reviewOnly: true);
        var timeline = await service.AskAsync("PAB 结论变化");
        Assert.Equal(2, timeline.Findings.Count);
        Assert.Contains(timeline.Findings, item => item.Evidence.Single().OriginalText == "首段");
        Assert.Contains(timeline.Findings, item => item.Evidence.Single().OriginalText == "决定按旧方案");
        Assert.Empty((await service.AskAsync("其他议题 结论变化")).Findings);
    }

    [Theory]
    [InlineData(1, "PAB取消旧方案", "PAB不取消旧方案，待确认")]
    [InlineData(9, "PAB取消旧方案", "PAB不取消旧方案，待确认")]
    [InlineData(1, "PAB本周用A", "PAB决定采用A")]
    [InlineData(9, "PAB本周用A", "PAB决定采用A")]
    [InlineData(1, "PAB决定采用A", "DAB按原计划")]
    [InlineData(9, "PAB决定采用A", "DAB按原计划")]
    public async Task Timeline_shows_the_correction_without_treating_the_original_as_a_current_decision(
        int count, string original, string corrected)
    {
        await using var h = new Host();
        var ids = Enumerable.Range(0, count).Select(i => h.Seed(RecordingState.Completed, name: $"edit-{i}.wav")).ToArray();
        var row = Assert.Single(h.Store.GetUtterances(ids[0]));
        h.Store.SaveUtterances([row with { OriginalText = original, EditedText = corrected }]);
        await h.Start();
        var service = new FollowUpService(h.Paths, h.Minutes, h.Voice, reviewOnly: true);
        var result = await service.AskAsync("PAB 结论变化");
        var finding = Assert.Single(result.Findings);
        Assert.Equal(original, Assert.Single(finding.Evidence).OriginalText);
        Assert.Contains(corrected, finding.Text);
        Assert.Contains("待核对", finding.Text);
        Assert.DoesNotContain("提及撤回", finding.Text);
        Assert.True(finding.MatchedCorrection);
    }

    [Theory]
    [InlineData("PAB", "PAB周一交付", "PAB周五交付")]
    [InlineData("PAB", "PAB时限为100ms", "PAB时限为250ms")]
    [InlineData("PAB决定", "决定采用PAB方案一", "决定采用PAB方案二")]
    [InlineData("PAB为什么", "因为成本，PAB周一交付", "因为排期，PAB周五交付")]
    public async Task Changed_dates_or_numbers_are_shown_locally_even_when_the_search_scores_tie(
        string question, string original, string corrected)
    {
        await using var h = new Host();
        var id = h.Seed(RecordingState.Completed);
        var row = Assert.Single(h.Store.GetUtterances(id));
        h.Store.SaveUtterances([row with { OriginalText = original, EditedText = corrected }]);
        await h.Start();
        var service = new FollowUpService(h.Paths, h.Minutes, h.Voice, reviewOnly: true);
        var response = await service.AskWithTextAsync(question, new NoCallsClient(), new("https://fake.invalid", "fixture"));
        var finding = Assert.Single(response.Findings);
        Assert.Equal(original, Assert.Single(finding.Evidence).OriginalText);
        Assert.Contains(corrected, finding.Text);
        Assert.True(finding.MatchedCorrection);
    }

    [Fact]
    public async Task Indexed_timeline_without_relevant_sources_keeps_the_no_evidence_message()
    {
        await using var h = new Host();
        for (var i = 0; i < 8; ++i) h.Seed(RecordingState.Completed, name: $"no-hit-{i}.wav");
        await h.Start();
        var service = new FollowUpService(h.Paths, h.Minutes, h.Voice, reviewOnly: true);
        var result = await service.AskAsync("PAB结论变化");
        Assert.Empty(result.Findings);
        Assert.Contains("没有找到可核对", result.Answer);
    }
}
