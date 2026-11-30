using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.Tests;

public sealed class PersonIdentitySuggestionTests
{
    [Fact]
    public void DirectIntroductionAndAnIndependentNamedReplyCreateAReviewableCandidateWithoutWritingALabel()
    {
        var editor = new Meeting();
        var introduction = editor.Say("anon", "各位好，我是李四。", 0);
        var nameCalled = editor.Say("host", "李四，请你来汇报。", 2, editor.Host);
        var reply = editor.Say("anon", "好的，我来介绍接口。", 4);

        var review = editor.Review(introduction);
        var suggested = Assert.Single(review.Candidates, candidate => candidate.CanSelect);
        Assert.Equal(editor.Candidate, suggested.PersonId);
        Assert.Contains(suggested.Evidence, clue => clue.Kind == IdentityClueKind.SelfIntroduction && clue.UtteranceId == introduction.Id);
        Assert.Contains(suggested.Evidence, clue => clue.Kind == IdentityClueKind.AddressAndReply && clue.UtteranceId == nameCalled.Id && clue.StartMs == 2000);
        Assert.Contains(suggested.Evidence, clue => clue.Kind == IdentityClueKind.AddressAndReply && clue.UtteranceId == reply.Id);
        Assert.Null(introduction.PersonId);
        Assert.Null(reply.PersonId);
    }

    [Theory]
    [InlineData("李四今天没来。")]
    [InlineData("我是李四的同事。")]
    [InlineData("我不是李四。")]
    [InlineData("假如我是李四。")]
    [InlineData("他说：\"我是李四。\"")]
    [InlineData("我是李四吗？")]
    public void QuotesQuestionsNegationAndMentionsOnlyShortlist(string text)
    {
        var editor = new Meeting();
        var target = editor.Say("anon", text, 0);
        editor.Say("host", "李四，请补充一下。", 2, editor.Host);
        editor.Say("anon", "我来介绍接口。", 4);

        var review = editor.Review(target);
        Assert.DoesNotContain(review.Candidates, candidate => candidate.CanSelect);
        Assert.DoesNotContain(review.Candidates.SelectMany(candidate => candidate.Evidence), item => item.Kind == IdentityClueKind.SelfIntroduction);
    }

    [Fact]
    public void HistoricalSupportRequiresSpecificLocalEvidenceAndAConfirmedNameInAnotherSession()
    {
        var editor = new Meeting();
        var introduction = editor.Say("anon", "大家好，我是李四，我负责底盘通信接口。", 0);
        Assert.DoesNotContain(editor.Review(introduction).Candidates, candidate => candidate.CanSelect);

        var history = new Meeting();
        history.Say("historical", "我负责底盘通信接口。", 3, editor.Candidate);
        history.Say("other", "我负责整车视频接口。", 5, editor.Host);
        var report = editor.Review(introduction, history.History());
        Assert.Contains(Assert.Single(report.Candidates, candidate => candidate.CanSelect).Evidence,
            clue => clue.Kind == IdentityClueKind.RelatedResponsibility && clue.RecordingId == history.Id);

        history.Say("changed", "我负责底盘通信接口。", 8, editor.Host);
        Assert.DoesNotContain(editor.Review(introduction, history.History()).Candidates, candidate => candidate.CanSelect);
    }

    [Fact]
    public void ConflictingConfirmedIdOrSameNamesKeepTheUnknownLabel()
    {
        var editor = new Meeting();
        var target = editor.Say("anon", "我是李四。", 0);
        editor.Say("host", "李四，请发言。", 2, editor.Host);
        editor.Say("anon", "我来补充一下。", 4);
        editor.Say("anon", "我负责另外的模块。", 6, editor.Other);
        var report = editor.Review(target);
        Assert.True(report.HasConflicts);
        Assert.DoesNotContain(report.Candidates, person => person.CanSelect);

        var second = new Meeting();
        var original = second.Say("anon", "我是李四。", 0);
        second.Say("anon", "其他发言由我补充。", 3, second.Candidate);
        second.Names[Guid.NewGuid()] = "李四";
        var duplicates = second.Review(original);
        Assert.True(duplicates.HasConflicts);
        Assert.Equal(2, duplicates.Candidates.Count(person => person.Name == "李四"));
        Assert.DoesNotContain(duplicates.Candidates, person => person.CanSelect);
    }

    [Fact]
    public void ManualClearsAndDifferentChunksCannotBeRelabeledByAReview()
    {
        var editor = new Meeting();
        var clear = editor.Say("anon", "我是李四。", 0, explicitClear: true);
        Assert.Empty(editor.Review(clear).Candidates);
        var target = editor.Say("anon", "我来介绍接口。", 5, chunk: Guid.NewGuid());
        Assert.Empty(editor.Review(target).Candidates);
    }

    [Fact]
    public void ANameUtteredWithoutAnImmediateUnambiguousReplyIsOnlyAShortlistClue()
    {
        var editor = new Meeting();
        var intro = editor.Say("anon", "我是李四。", 0);
        editor.Say("host", "李四，请确认王五的版本。", 2, editor.Host);
        editor.Say("anon", "我来补充一下。", 4);
        editor.Say("host", "李四，请你回答。", 6, editor.Host);
        editor.Say("anon", "我来说明一下。", 20);
        Assert.DoesNotContain(editor.Review(intro).Candidates, candidate => candidate.CanSelect);
    }

    private sealed class Meeting
    {
        private readonly Guid chunk = Guid.NewGuid();
        public Guid Id { get; } = Guid.NewGuid();
        public Guid Host { get; } = Guid.NewGuid();
        public Guid Candidate { get; } = Guid.NewGuid();
        public Guid Other { get; } = Guid.NewGuid();
        public Dictionary<Guid, string> Names { get; }
        private List<Utterance> Lines { get; } = [];
        public Meeting() => Names = new() { [Host] = "张三", [Candidate] = "李四", [Other] = "王五" };

        internal Utterance Say(string speaker, string text, int second, Guid? identified = null, Guid? chunk = null, bool explicitClear = false)
        {
            var line = new Utterance(Guid.NewGuid(), Id, chunk ?? this.chunk, Lines.Count, text, null, speaker, second * 1000L,
                second * 1000L + 500, second * 1000L, second * 1000L + 500, ManualPersonId: identified,
                IdentitySource: identified.HasValue || explicitClear ? IdentitySource.Manual : IdentitySource.Unknown);
            Lines.Add(line);
            return line;
        }

        internal IdentityReview Review(Utterance target, params IdentityHistorySession[] previous) => PersonIdentitySuggestions.Review(
            new(new(Id, "本场会议", RecordingState.Completed, null, null, 30000, 1, 1, null), [], Lines, Names), target.Id, Names, previous);

        internal IdentityHistorySession History() => new(Id, "历史会议", Lines);
    }
}
