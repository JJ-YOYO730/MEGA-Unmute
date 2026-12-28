using System.Text.Json.Nodes;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Tests;

public sealed class MinutesCommitmentDisambiguationTests
{
    private const string Speaker = "person:11111111111111111111111111111111";
    private const string Other = "person:22222222222222222222222222222222";
    private const string Delegation = "这组模块由你负责，你需要确认。";

    [Theory]
    [InlineData("我跟你讲清楚了。")]
    [InlineData("我我跟你说过了。")]
    [InlineData("我跟你解释过了。")]
    public void Completed_explanation_does_not_claim_someone_elses_assignment(string explanation)
    {
        var (proof, task) = Example(explanation, Delegation);
        proof.NormalizeTask(task);

        var action = proof.BuildTask(task);
        Assert.Equal("确认模块清单", action.Action);
        Assert.Equal("requested", action.Assignment);
        Assert.Equal("unassigned", task["direction"]!.GetValue<string>());
        Assert.Null(action.Owner);
        Assert.Null(action.OwnerIdentity);
        Assert.Equal(["L001", "L002"], action.LineIds);
    }

    [Fact]
    public void Earlier_explanation_alone_cannot_assign_the_explainer_even_if_the_model_named_them()
    {
        var (proof, task) = Example("我跟你讲清楚了。", owner: "乔工");
        proof.NormalizeTask(task);

        var action = proof.BuildTask(task);
        Assert.Equal("requested", action.Assignment);
        Assert.Null(action.Owner);
        Assert.Null(action.OwnerIdentity);
    }

    [Theory]
    [InlineData("我跟供应商确认。")]
    [InlineData("我跟你讲清楚了，我来复核。")]
    public void A_real_promise_still_identifies_the_speaker_and_conflicts_with_a_separate_assignment(string text)
    {
        var (proof, task) = Example(text);
        proof.NormalizeTask(task);
        var action = proof.BuildTask(task);
        Assert.Equal("assigned", action.Assignment);
        Assert.Equal("乔工", action.Owner);
        Assert.Equal(Speaker, action.OwnerIdentity);

        var (mixed, ambiguous) = Example(text, Delegation);
        Assert.Throws<TaskClassificationException>(() => mixed.NormalizeTask(ambiguous));
    }

    [Fact]
    public void Explicitly_named_assignee_is_preserved_alongside_a_completed_explanation()
    {
        var (proof, task) = Example("我跟你解释过了。", "由梁工负责确认模块清单。", "梁工");
        proof.NormalizeTask(task);
        var action = proof.BuildTask(task);
        Assert.Equal("assigned", action.Assignment);
        Assert.Equal("team", task["direction"]!.GetValue<string>());
        Assert.Equal("梁工", action.Owner);
        Assert.Null(action.OwnerIdentity);
    }

    private static (MinutesFactEvidence Proof, JsonObject Task) Example(string first, string? second = null, string? owner = null)
    {
        var lines = new List<MeetingLine>
        {
            MinutesTemplateTests.Line("L001", first, speaker: "乔工") with { Identity = "Manual", SpeakerIdentity = Speaker }
        };
        if (second is not null)
            lines.Add(MinutesTemplateTests.Line("L002", second, speaker: "何工") with { Identity = "Manual", SpeakerIdentity = Other });

        var evidence = new JsonArray();
        foreach (var line in lines)
            evidence.Add(new JsonObject { ["ref"] = line.Id, ["quote"] = line.Text });
        return (new MinutesFactEvidence(MinutesTemplateTests.Source(lines)), new JsonObject
        {
            ["id"] = "T1", ["action"] = "确认模块清单", ["owner"] = owner,
            ["assignment"] = "assigned", ["direction"] = "team",
            ["due"] = new JsonObject { ["strength"] = "unspecified" }, ["evidence"] = evidence
        });
    }
}
