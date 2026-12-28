using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Tests;

public sealed class FollowUpTests
{
    [Fact]
    public async Task Aliased_owner_enables_my_followups_without_rewriting_the_original_or_changing_an_accepted_task()
    {
        using var fixture = new Fixture();
        fixture.Voice.People[0] = fixture.Self with { Name = "顾明轩", AliasText = "顾明轩\n明轩\n明宣" };
        const string original = "明宣下周一提交合成清单。";
        var line = fixture.Line(original, null);
        var action = new MeetingActionEvidence("提交合成清单", "明宣", null, null, null,
            "下周一", null, "firm", "assigned", [line.Id]);
        fixture.Meeting(At(18, 9), [line], [action]);
        var service = fixture.NewService();
        await fixture.Enable(service);

        var task = Assert.Single((await service.GetCenterAsync()).Tasks);
        Assert.Equal(FollowUpDirection.Promised, task.Direction);
        Assert.Equal("顾明轩", task.DisplayOwner);
        Assert.Equal("明宣", Assert.Single(task.NameLinks!["owner"]).Original);
        Assert.Equal(original, Assert.Single(task.Evidence).OriginalText);
        await service.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, task.ProposedDeadline!.DueUtc);

        fixture.Voice.People.Add(new(Guid.NewGuid(), "林茵", 0, null) { AliasText = "明宣" });
        var accepted = Assert.Single((await fixture.NewService().GetCenterAsync()).Tasks);
        Assert.Equal(task.Id, accepted.Id);
        Assert.Equal(FollowUpTaskState.Open, accepted.State);
        Assert.Equal("明宣", accepted.DisplayOwner);
    }

    [Fact]
    public async Task WednesdayCommitmentNotifiesOnceOnFridayAfterRestartAndKeepsTheOriginal()
    {
        using var fixture = new Fixture();
        var first = fixture.Line("没有别的问题。我尽量后天给你发接口清单。", fixture.Self, 61000,
            original: "没有另外的问题。我尽量后天给你发接口清单。");
        var other = fixture.Line("我后天提交验证记录。", fixture.Self, 90000);
        var meeting = fixture.Meeting(At(18, 9), [first, other],
            [fixture.Action(first, "发送接口清单", "尽量后天", strength: "target"), fixture.Action(other, "提交验证记录", "后天")]);
        var service = fixture.NewService();
        Assert.Empty((await service.GetCenterAsync()).Tasks);
        await fixture.Enable(service);
        var task = (await service.GetCenterAsync()).Tasks.Single(item => item.Title == "发送接口清单");
        Assert.Equal(FollowUpDirection.Promised, task.Direction);
        Assert.True(task.ProposedDeadline!.IsTentative);
        Assert.Equal("尽量后天", task.ProposedDeadline.RawText);
        Assert.Equal(new DateOnly(2026, 11, 20), task.ProposedDeadline.LocalDate);
        Assert.Equal(At(20, 17), task.ProposedDeadline.DueUtc);
        var source = Assert.Single(task.Evidence);
        Assert.Equal(meeting, source.MeetingId);
        Assert.Equal(first.UtteranceId, source.UtteranceId);
        Assert.Equal(61000L, source.StartMs);
        Assert.Equal(At(18, 9, 1).AddSeconds(1), source.SpokenAt);
        Assert.Equal("没有另外的问题。我尽量后天给你发接口清单。", source.OriginalText);
        Assert.Null(task.DueUtc);
        await service.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, task.ProposedDeadline.DueUtc);
        Assert.Equal(0, await service.GetDueCountAsync());

        fixture.Clock.Now = At(20, 16, 59);
        var restarted = fixture.NewService();
        Assert.Empty(await restarted.ClaimDueRemindersAsync());
        Assert.Equal(1, await restarted.GetDueCountAsync());
        fixture.Clock.Now = At(20, 17, 1);
        var results = await Task.WhenAll(Task.Run(() => restarted.ClaimDueRemindersAsync()),
            Task.Run(() => fixture.NewService().ClaimDueRemindersAsync()));
        var claimed = Assert.Single(results.SelectMany(result => result));
        Assert.Equal(task.Id, claimed.TaskId);
        Assert.Equal(At(20, 17), claimed.TriggerAtUtc);
        Assert.Empty(await fixture.NewService().ClaimDueRemindersAsync());
        Assert.Contains((await restarted.GetCenterAsync()).Tasks, item => item.Title == "提交验证记录" && item.State == FollowUpTaskState.Suggested);
    }

    [Fact]
    public async Task MissedWorkHoursMuteAndSnoozeKeepOneReminderPerOccurrence()
    {
        using var fixture = new Fixture();
        var line = fixture.Line("我后天给你发接口清单。", fixture.Self);
        fixture.Meeting(At(18, 9), [line], [fixture.Action(line, "发送接口清单", "后天")]);
        var service = fixture.NewService();
        await fixture.Enable(service);
        var task = Assert.Single((await service.GetCenterAsync()).Tasks);
        await service.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, task.ProposedDeadline!.DueUtc);
        fixture.Clock.Now = At(20, 19);
        Assert.Empty(await fixture.NewService().ClaimDueRemindersAsync());
        fixture.Clock.Now = At(21, 12);
        Assert.Empty(await fixture.NewService().ClaimDueRemindersAsync());
        fixture.Clock.Now = At(23, 8, 59);
        Assert.Empty(await fixture.NewService().ClaimDueRemindersAsync());
        await service.SetTaskMutedAsync(task.Id, true);
        fixture.Clock.Now = At(23, 9);
        Assert.Empty(await fixture.NewService().ClaimDueRemindersAsync());
        Assert.Equal(1, await service.GetDueCountAsync());
        await service.SetTaskMutedAsync(task.Id, false);
        await service.SnoozeAsync(task.Id, At(23, 10));
        Assert.Equal(0, await service.GetDueCountAsync());
        fixture.Clock.Now = At(23, 10, 5);
        Assert.Equal(At(23, 10), Assert.Single(await fixture.NewService().ClaimDueRemindersAsync()).TriggerAtUtc);
        await service.SnoozeAsync(task.Id, null);
        Assert.Empty(await service.ClaimDueRemindersAsync());
        await service.SnoozeAsync(task.Id, At(23, 11));
        fixture.Clock.Now = At(23, 11);
        Assert.Equal(At(23, 11), Assert.Single(await fixture.NewService().ClaimDueRemindersAsync()).TriggerAtUtc);
        await service.SetTaskStateAsync(task.Id, FollowUpTaskState.Completed);
        await service.SetTaskStateAsync(task.Id, FollowUpTaskState.Archived);
        Assert.Equal(FollowUpTaskState.Archived, Assert.Single((await fixture.NewService().GetCenterAsync()).Tasks).State);
        Assert.Equal(0, await service.GetDueCountAsync());
        Assert.Empty(await service.ClaimDueRemindersAsync());
    }

    [Fact]
    public async Task AClaimCanBeReleasedBeforeEmissionWithoutReleasingItsSuccessor()
    {
        using var fixture = new Fixture();
        var line = fixture.Line("我后天提交接口清单。", fixture.Self);
        fixture.Meeting(At(18, 9), [line], [fixture.Action(line, "提交接口清单", "后天")]);
        var service = fixture.NewService();
        await fixture.Enable(service);
        var task = Assert.Single((await service.GetCenterAsync()).Tasks);
        await service.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, task.ProposedDeadline!.DueUtc);
        fixture.Clock.Now = At(20, 17, 5);
        var first = await service.ClaimDueRemindersAsync();
        Assert.Single(await service.GetStillEligibleClaimedRemindersAsync(first));
        await service.SetTaskMutedAsync(task.Id, true);
        Assert.Empty(await service.GetStillEligibleClaimedRemindersAsync(first));
        await service.ReleaseUndeliveredRemindersAsync(first);
        await service.SetTaskMutedAsync(task.Id, false);
        var next = await fixture.NewService().ClaimDueRemindersAsync();
        Assert.Single(next);
        await service.ReleaseUndeliveredRemindersAsync(first);
        Assert.Single(await service.GetStillEligibleClaimedRemindersAsync(next));
        Assert.Empty(await fixture.NewService().ClaimDueRemindersAsync());
    }

    [Fact]
    public async Task MigratingAnExistingReminderStoreDoesNotReplayAClaim()
    {
        using var fixture = new Fixture();
        var line = fixture.Line("我明天提交覆盖分析。", fixture.Self);
        fixture.Meeting(At(18, 9), [line], [fixture.Action(line, "提交覆盖分析", "明天")]);
        var service = fixture.NewService();
        await fixture.Enable(service);
        var task = Assert.Single((await service.GetCenterAsync()).Tasks);
        await service.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, task.ProposedDeadline!.DueUtc);
        fixture.Clock.Now = At(20, 9);
        Assert.Single(await service.ClaimDueRemindersAsync());
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = Path.Combine(fixture.Paths.DataRoot, "assistant.db"), Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE followup_claims DROP COLUMN claim_token; PRAGMA user_version=1;";
            command.ExecuteNonQuery();
        }
        var migrated = fixture.NewService();
        Assert.Equal(task.Id, Assert.Single((await migrated.GetCenterAsync()).Tasks).Id);
        Assert.Empty(await migrated.ClaimDueRemindersAsync());
    }

    [Fact]
    public async Task RewordingUsesOneTaskAndExcludingTheSourceHidesOnlyTheCitationUntilRestored()
    {
        using var fixture = new Fixture();
        var line = fixture.Line("我明天发送接口清单。", fixture.Self);
        var meeting = fixture.Meeting(At(18, 9), [line], [fixture.Action(line, "发送接口清单", "明天")]);
        var service = fixture.NewService();
        await fixture.Enable(service);
        var first = Assert.Single((await service.GetCenterAsync()).Tasks);
        fixture.Meeting(At(18, 9), [line], [fixture.Action(line, "给项目组发接口清单", "明天")], id: meeting);
        var second = Assert.Single((await service.GetCenterAsync()).Tasks);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal("给项目组发接口清单", second.Title);
        await service.AcceptTaskAsync(second.Id, FollowUpDirection.Promised, second.ProposedDeadline!.DueUtc);
        await service.EditTaskAsync(second.Id, "给测试组同步接口清单", At(20, 16));
        fixture.Meeting(At(18, 9), [], null, id: meeting, hasMinutes: false);
        var redacted = Assert.Single((await fixture.NewService().GetCenterAsync()).Tasks);
        Assert.Equal(first.Id, redacted.Id);
        Assert.Equal("给测试组同步接口清单", redacted.Title);
        Assert.False(Assert.Single(redacted.Evidence).SourceAvailable);
        Assert.Empty(redacted.Evidence[0].OriginalText);
        Assert.Equal(At(20, 16), redacted.DueUtc);
        Assert.Empty((await service.AskAsync("接口清单", meeting)).Findings);

        fixture.Meeting(At(18, 9), [line], [fixture.Action(line, "发送接口清单", "明天")], id: meeting);
        var restored = Assert.Single((await fixture.NewService().GetCenterAsync()).Tasks);
        Assert.Equal(redacted.Id, restored.Id);
        Assert.True(Assert.Single(restored.Evidence).SourceAvailable);
        Assert.Equal(line.Text, restored.Evidence[0].OriginalText);
    }

    [Fact]
    public async Task SameMeetingAndActionFromTheSameUtteranceReconcilesRoleAndCitationVariants()
    {
        using var fixture = new Fixture();
        var quote = fixture.Line("我明天发送接口清单给陈工，也会汇总验证结果。", fixture.Self);
        var context = fixture.Line("明天按计划交付。", fixture.Other, 0);
        var first = fixture.Action(quote, "发送接口清单", "明天");
        var recipientVariant = fixture.Action(quote, "发送接口清单。", "明天", recipient: fixture.Other);
        var wider = recipientVariant with { LineIds = [context.Id, quote.Id] };
        var meeting = fixture.Meeting(At(18, 9), [context, quote], [wider, first, recipientVariant]);
        var service = fixture.NewService();
        await fixture.Enable(service);

        var original = Assert.Single((await service.GetCenterAsync()).Tasks);
        Assert.Equal(quote.UtteranceId, Assert.Single(original.Evidence).UtteranceId);
        fixture.Meeting(At(18, 9), [context, quote], [wider], id: meeting);
        var refreshed = Assert.Single((await fixture.NewService().GetCenterAsync()).Tasks);
        Assert.Equal(original.Id, refreshed.Id);
        await service.AcceptTaskAsync(original.Id, FollowUpDirection.Promised, At(19, 17));
        await service.RenameTaskAsync(original.Id, "接口清单发给测试组");

        var otherAction = fixture.Action(quote, "汇总验证结果", "明天");
        fixture.Meeting(At(18, 9), [context, quote], [otherAction], id: meeting);
        var regenerated = (await fixture.NewService().GetCenterAsync()).Tasks;
        Assert.Equal(2, regenerated.Count);
        Assert.Equal("汇总验证结果", Assert.Single(regenerated, task => task.State == FollowUpTaskState.Suggested).Title);

        fixture.Meeting(At(18, 9), [context, quote], [recipientVariant, otherAction], id: meeting);
        var tasks = (await fixture.NewService().GetCenterAsync()).Tasks;
        Assert.Equal(2, tasks.Count);
        var accepted = Assert.Single(tasks, task => task.State == FollowUpTaskState.Open);
        Assert.Equal(original.Id, accepted.Id);
        Assert.Equal("接口清单发给测试组", accepted.Title);
        Assert.Equal(At(19, 17), accepted.DueUtc);
        Assert.Equal("汇总验证结果", Assert.Single(tasks, task => task.State == FollowUpTaskState.Suggested).Title);
    }

    [Fact]
    public async Task IdenticalWordingFromDifferentCommitmentsStaysSeparateEvenWithSharedContext()
    {
        using var fixture = new Fixture();
        const string action = "复核归档清单";
        const string spoken = "我明天提交归档材料的检查结果。";
        var sharedContext = fixture.Line("今天先核对进度。", fixture.Other, 0);
        var first = fixture.Line(spoken, fixture.Self, 2800);
        var repeated = fixture.Line(spoken, fixture.Self, 5600);
        var firstAction = fixture.Action(first, action, "明天") with { LineIds = [sharedContext.Id, first.Id] };
        var repeatedAction = fixture.Action(repeated, action, "明天") with { LineIds = [sharedContext.Id, repeated.Id] };
        var firstMeeting = fixture.Meeting(At(18, 9), [sharedContext, first, repeated], [firstAction]);
        var secondMeeting = fixture.Meeting(At(18, 10), [first], [fixture.Action(first, action, "明天")]);
        var service = fixture.NewService();
        await fixture.Enable(service);
        var initial = (await service.GetCenterAsync()).Tasks;
        Assert.Equal(2, initial.Count);
        var accepted = Assert.Single(initial, task => task.Evidence[0].MeetingId == firstMeeting);
        await service.AcceptTaskAsync(accepted.Id, FollowUpDirection.Promised, At(19, 17));

        fixture.Meeting(At(18, 9), [sharedContext, first, repeated], [firstAction, repeatedAction], id: firstMeeting);
        var tasks = (await fixture.NewService().GetCenterAsync()).Tasks;
        Assert.Equal(3, tasks.Count);
        Assert.Equal(accepted.Id, Assert.Single(tasks, task => task.State == FollowUpTaskState.Open).Id);
        Assert.Single(tasks, task => task.Evidence[0].MeetingId == secondMeeting);
        Assert.Single(tasks, task => task.Evidence.Any(evidence => evidence.UtteranceId == repeated.UtteranceId));

        fixture.Meeting(At(18, 9), [sharedContext, first, repeated], [repeatedAction], id: firstMeeting);
        Assert.Equal(3, (await fixture.NewService().GetCenterAsync()).Tasks.Count);
    }

    [Fact]
    public async Task ReconciliationKeepsPreviouslyConfirmedDuplicatesAndOnlyRetiresPendingDuplicates()
    {
        using var fixture = new Fixture();
        var quote = fixture.Line("我明天提交检查表。", fixture.Self);
        var action = fixture.Action(quote, "提交检查表", "明天");
        fixture.Meeting(At(18, 9), [quote], [action]);
        var service = fixture.NewService();
        await fixture.Enable(service);
        var original = Assert.Single((await service.GetCenterAsync()).Tasks);
        await service.AcceptTaskAsync(original.Id, FollowUpDirection.Promised, At(19, 17));

        var legacy = original with { Id = "existing-confirmed", Title = "补交检查表", State = FollowUpTaskState.Open, DueUtc = At(20, 15) };
        var oldSuggestion = original with { Id = "existing-suggested" };
        var database = new FollowUpRepository(Path.Combine(fixture.Paths.DataRoot, "assistant.db"), false);
        database.Write(db => { db.SaveTask(legacy); db.SaveTask(oldSuggestion); return true; });

        var reloaded = fixture.NewService();
        var tasks = (await reloaded.GetCenterAsync()).Tasks;
        Assert.Equal(2, tasks.Count);
        Assert.All(tasks, task => Assert.Equal(FollowUpTaskState.Open, task.State));
        var preserved = Assert.Single(tasks, task => task.Id == legacy.Id);
        Assert.Equal(legacy.Title, preserved.Title);
        Assert.Equal(legacy.DueUtc, preserved.DueUtc);
        Assert.False(database.Read(db => db.Task(oldSuggestion.Id)!.IsCurrent, () => true));

        await reloaded.SetTaskStateAsync(legacy.Id, FollowUpTaskState.Archived);
        Assert.Equal(FollowUpTaskState.Archived, Assert.Single((await reloaded.GetCenterAsync()).Tasks, task => task.Id == legacy.Id).State);
        await reloaded.SetTaskStateAsync(legacy.Id, FollowUpTaskState.Open);
        Assert.Equal(legacy.DueUtc, Assert.Single((await reloaded.GetCenterAsync()).Tasks, task => task.Id == legacy.Id).DueUtc);
    }

    [Fact]
    public async Task LegacyAndUncertainProvisionalSourcesStayInReviewAndUseTheUtteranceDay()
    {
        using var fixture = new Fixture();
        var suggestion = fixture.Line("我明天发送交接清单。", fixture.Self, 7200000, identity: "Suggested");
        fixture.Meeting(At(18, 23, 30), [suggestion], null, staleTemplate: true);
        var unknown = fixture.Line("我后天给你发安全计划。", null);
        fixture.Meeting(null, [unknown], [new("发送安全计划", null, null, null, null, "后天", null, "firm", "assigned", [unknown.Id])],
            provisional: true);
        var typed = fixture.Line("我后天输出覆盖分析。", fixture.Self, identity: "Suggested");
        fixture.Meeting(At(18, 9), [typed], [new("输出覆盖分析", "潘工（S01）（身份待确认）", null, null,
            null, "后天", null, "firm", "assigned", [typed.Id])]);
        var service = fixture.NewService();
        await fixture.Enable(service);
        var center = await service.GetCenterAsync();
        var own = center.Tasks.Single(task => task.Title.Contains("发送交接清单", StringComparison.Ordinal));
        Assert.Contains("声纹候选", own.ReviewReason);
        Assert.DoesNotContain("临时结果", own.ReviewReason);
        Assert.Equal(new DateOnly(2026, 11, 20), own.ProposedDeadline!.LocalDate);
        var typedCandidate = center.Tasks.Single(task => task.Title == "输出覆盖分析");
        Assert.Equal(FollowUpDirection.Promised, typedCandidate.Direction);
        Assert.Contains("声纹候选", typedCandidate.ReviewReason);
        var uncertain = center.Tasks.Single(task => task.Direction is null);
        Assert.Contains("临时结果", uncertain.ReviewReason);
        Assert.Null(uncertain.ProposedDeadline!.DueUtc);
        Assert.Contains("会议起始时间", uncertain.ProposedDeadline.Note);
        Assert.All(center.Tasks, task => Assert.Equal(FollowUpTaskState.Suggested, task.State));
        fixture.Clock.Now = At(23, 10);
        Assert.Empty(await service.ClaimDueRemindersAsync());
        await service.SetTaskStateAsync(uncertain.Id, FollowUpTaskState.Dismissed);
        Assert.Equal(FollowUpTaskState.Dismissed, (await fixture.NewService().GetCenterAsync()).Tasks.Single(task => task.Id == uncertain.Id).State);
    }

    [Fact]
    public async Task LinkedFollowUpsRequireTheirOwnEvidenceAndApprovalAndSupportBriefingAndQuestions()
    {
        using var fixture = new Fixture();
        var promise = fixture.Line("我后天发接口清单给潘工。", fixture.Other);
        var priorContext = fixture.Line("旧网关还要用两周。", fixture.Self);
        var decision = fixture.Line("因为旧网关兼容性风险，所以决定采用旧协议。", fixture.Other);
        var old = fixture.Meeting(At(18, 9), [promise, priorContext, decision],
            [fixture.Action(promise, "发送接口清单", "后天", fixture.Other, fixture.Self)], decisions: [new("采用旧协议，保留旧网关兼容", "根据兼容性风险保留旧协议。", [decision.Id])]);
        var service = fixture.NewService();
        await fixture.Enable(service);
        await service.LinkMeetingAsync(old, "接口项目");
        var waiting = Assert.Single((await service.GetCenterAsync()).Tasks);
        Assert.Equal(FollowUpDirection.Waiting, waiting.Direction);
        await service.AcceptTaskAsync(waiting.Id, FollowUpDirection.Waiting, waiting.ProposedDeadline!.DueUtc);
        var schedule = await service.SaveScheduleAsync(new(Guid.Empty, "接口评审", At(25, 9), Project: "接口项目"));
        var prep = await service.PrepareAsync(schedule.Id);
        Assert.Equal(decision.UtteranceId, Assert.Single(Assert.Single(prep.Decisions).Evidence).UtteranceId);
        Assert.Equal(waiting.Id, Assert.Single(prep.OpenTasks).Id);
        var answer = await service.AskAsync("上次为什么这么定", project: "接口项目");
        var citation = Assert.Single(Assert.Single(answer.Findings).Evidence);
        Assert.Equal(decision.Text, citation.OriginalText);
        Assert.Equal(priorContext.Text, citation.ContextBefore);
        Assert.Empty((await service.AskAsync("上次为什么这么定")).Findings);

        var unrelated = fixture.Line("接口清单已经发送。", fixture.Other);
        var foreign = fixture.Meeting(At(19, 8), [unrelated], null, hasMinutes: false);
        await service.LinkMeetingAsync(foreign, "另一个项目");
        var weak = fixture.Line("接口清单已经发送。", fixture.Other, identity: "Suggested");
        var differentAction = fixture.Line("接口清单还没发，操作手册已经提交。", fixture.Other);
        var asked = fixture.Line("接口清单已经发送了吗？", fixture.Other);
        var reschedule = fixture.Line("接口清单还没发，改到下周一。", fixture.Other, 34000);
        var later = fixture.Meeting(At(19, 9), [weak, differentAction, asked, reschedule],
            [fixture.Action(reschedule, "提交接口清单", "下周一", fixture.Other, fixture.Self)]);
        await service.LinkMeetingAsync(later, "接口项目");
        var beforeReview = await service.GetCenterAsync();
        var next = Assert.Single(beforeReview.Updates);
        Assert.Equal(FollowUpUpdateKind.Reschedule, next.Kind);
        Assert.Equal(reschedule.Text, Assert.Single(next.Evidence).OriginalText);
        Assert.Equal(At(20, 17), Assert.Single(beforeReview.Tasks).DueUtc);
        Assert.Equal(At(23, 17), next.ProposedDeadline!.DueUtc);
        await service.ReviewUpdateAsync(next.Id, true, next.ProposedDeadline.DueUtc);
        var revised = Assert.Single((await fixture.NewService().GetCenterAsync()).Tasks);
        Assert.Equal(At(23, 17), revised.DueUtc);
        Assert.Equal(promise.UtteranceId, revised.Evidence[0].UtteranceId);
        Assert.Equal(reschedule.UtteranceId, revised.Evidence[1].UtteranceId);
        Assert.Empty((await service.GetCenterAsync()).Updates);
        answer = await service.AskAsync("上次为什么这么定", meetingId: later, project: "接口项目");
        Assert.Equal(old, Assert.Single(Assert.Single(answer.Findings).Evidence).MeetingId);
        Assert.Equal(old, Assert.Single(Assert.Single((await service.AskAsync("上次为什么这么定", old)).Findings).Evidence).MeetingId);

        var finished = fixture.Line("接口清单已经发完。", fixture.Other);
        var latest = fixture.Meeting(At(20, 11), [finished], null, hasMinutes: false);
        await service.LinkMeetingAsync(latest, "接口项目");
        var closing = Assert.Single((await service.GetCenterAsync()).Updates);
        Assert.Equal(FollowUpUpdateKind.Complete, closing.Kind);
        await service.ReviewUpdateAsync(closing.Id, true);
        Assert.Equal(FollowUpTaskState.Completed, Assert.Single((await service.GetCenterAsync()).Tasks).State);
        var refreshed = await fixture.NewService().PrepareAsync(schedule.Id);
        Assert.Empty(refreshed.OpenTasks);
        Assert.Equal(2, refreshed.Changes.Count);
        Assert.Contains(refreshed.Changes, change => change.Evidence.Single().OriginalText == finished.Text);
    }

    [Fact]
    public async Task BriefingLinksOnlyAUniquePreviousDecisionAndKeepsAmbiguousReversalAsQuote()
    {
        using var fixture = new Fixture();
        var oldProtocol = fixture.Line("决定采用旧协议保证兼容。", fixture.Self);
        var oldGateway = fixture.Line("决定采用旧网关保持兼容。", fixture.Other);
        var duplicate = fixture.Line("决定采用旧网关做接口测试。", fixture.Other);
        var first = fixture.Meeting(At(17, 8), [oldProtocol, oldGateway, duplicate], [], decisions:
            [new("old-0", "采用旧协议", [oldProtocol.Id]), new("old-1", "采用旧网关", [oldGateway.Id]), new("old-2", "采用旧网关支持测试", [duplicate.Id])]);
        var clear = fixture.Line("撤回上次定的旧协议，改为新协议。", fixture.Self);
        var ambiguous = fixture.Line("撤回上次定的旧网关，改为新网关。", fixture.Self);
        var proposal = fixture.Line("建议撤回上次定的旧协议，现在还不确定。", fixture.Self);
        var second = fixture.Meeting(At(18, 8), [clear, ambiguous, proposal], []);
        var service = fixture.NewService();
        await service.LinkMeetingAsync(first, "接口项目");
        await service.LinkMeetingAsync(second, "接口项目");
        var schedule = await service.SaveScheduleAsync(new(Guid.Empty, "接口复审", At(19, 9), Project: "接口项目"));
        var changes = (await service.PrepareAsync(schedule.Id)).Changes;
        Assert.Equal(2, changes.Count);
        Assert.Equal(new[] { second, first }, changes.Single(change => change.Text == clear.Text).Evidence.Select(item => item.MeetingId));
        Assert.Equal(second, Assert.Single(changes.Single(change => change.Text == ambiguous.Text).Evidence).MeetingId);
    }

    [Fact]
    public async Task DecisionReasonIncludesASeparatelyCitableAdjacentUtterance()
    {
        using var fixture = new Fixture();
        var decision = fixture.Line("决定采用旧协议。", fixture.Self, 1000);
        var reason = fixture.Line("因为新网关还没完成兼容验证。", fixture.Self, 3000);
        var meeting = fixture.Meeting(At(17, 9), [decision, reason], [], decisions: [new("change-1", "采用旧协议", [decision.Id])]);
        var service = fixture.NewService();
        var question = await service.AskAsync("上次为什么这样定", meeting);
        var sources = Assert.Single(question.Findings).Evidence;
        Assert.Equal(new[] { decision.UtteranceId, reason.UtteranceId }, sources.Select(source => source.UtteranceId));
        Assert.Equal(At(17, 9).AddSeconds(3), sources[1].SpokenAt);
    }

    [Fact]
    public async Task ReviewOnlyDoesNotCreateLocalStateOrEmitAndDeletedProfileDoesNotLeaveBadge()
    {
        using var fixture = new Fixture();
        var offline = fixture.NewService(reviewOnly: true);
        Assert.Empty((await offline.GetCenterAsync()).Tasks);
        Assert.False(File.Exists(Path.Combine(fixture.Paths.DataRoot, "assistant.db")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Enable(offline));
        var line = fixture.Line("我明天提交接口清单。", fixture.Self);
        fixture.Meeting(At(18, 9), [line], [fixture.Action(line, "提交接口清单", "明天")]);
        var service = fixture.NewService();
        await fixture.Enable(service);
        var task = Assert.Single((await service.GetCenterAsync()).Tasks);
        await service.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, task.ProposedDeadline!.DueUtc);
        fixture.Clock.Now = At(20, 12);
        var copiedState = fixture.NewService(reviewOnly: true);
        Assert.Equal(task.Id, Assert.Single((await copiedState.GetCenterAsync()).Tasks).Id);
        Assert.Empty(await copiedState.ClaimDueRemindersAsync());
        fixture.Voice.People.Remove(fixture.Self);
        Assert.Equal(0, await service.GetDueCountAsync());
        Assert.Empty(await service.ClaimDueRemindersAsync());
    }

    [Theory]
    [InlineData("今天", 18, 17, 0)]
    [InlineData("明天上午十点", 19, 10, 0)]
    [InlineData("周五15:30", 20, 15, 30)]
    [InlineData("本周五下午三点半", 20, 15, 30)]
    [InlineData("下个星期一", 23, 17, 0)]
    [InlineData("二十一号，2026-11-21", 21, 17, 0)]
    [InlineData("11月20号", 20, 17, 0)]
    [InlineData("11/20", 20, 17, 0)]
    public void NormalizesCommonDeadlineExpressions(string raw, int day, int hour, int minute)
    {
        var result = FollowUpDeadlineResolver.Resolve(raw, At(18, 23), "Asia/Shanghai", new(17, 0));
        Assert.Equal(raw, result!.RawText);
        Assert.Equal(At(day, hour, minute), result.DueUtc);
    }

    [Fact]
    public void KeepsDateWindowsAndUncertainHoursForExplicitReview()
    {
        var thisWeek = FollowUpDeadlineResolver.Resolve("本周", At(18, 9), "Asia/Shanghai", new(17, 0));
        Assert.Equal(new DateOnly(2026, 11, 16), thisWeek!.WindowStartLocal);
        Assert.Equal(new DateOnly(2026, 11, 22), thisWeek.WindowEndLocal);
        Assert.Null(thisWeek.DueUtc);
        var nextWeek = FollowUpDeadlineResolver.Resolve("尽量下周", At(18, 9), "Asia/Shanghai", new(17, 0));
        Assert.Equal(new DateOnly(2026, 11, 23), nextWeek!.WindowStartLocal);
        Assert.Equal(new DateOnly(2026, 11, 29), nextWeek.WindowEndLocal);
        Assert.True(nextWeek.IsTentative);
        Assert.Null(FollowUpDeadlineResolver.Resolve("明天下午", At(18, 9), "Asia/Shanghai", new(17, 0))!.DueUtc);
        Assert.Null(FollowUpDeadlineResolver.Resolve("明天或后天", At(18, 9), "Asia/Shanghai", new(17, 0))!.DueUtc);
        Assert.Null(FollowUpDeadlineResolver.Resolve("2026-03-08 02:30", new DateTimeOffset(2026, 3, 7, 12, 0, 0, TimeSpan.Zero),
            "America/New_York", new(17, 0))!.DueUtc);
        var offset = FollowUpDeadlineResolver.Resolve("2026-11-20T20:10:20+02:00", At(18, 9), "Asia/Shanghai", new(17, 0));
        Assert.Equal(new DateOnly(2026, 11, 21), offset!.LocalDate);
        Assert.Equal(At(21, 2, 10).AddSeconds(20), offset.DueUtc);
    }

    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 11, day, hour, minute, 0, TimeSpan.FromHours(8));

    [Fact]
    public async Task Local_lookup_finds_edits_but_quotes_the_original_including_unicode()
    {
        using var fixture = new Fixture();
        const string original = "旧文本为八二九五。";
        var edited = fixture.Line("新版明确为８２９５和𠀱。", fixture.Other, original: original);
        var id = fixture.Meeting(At(18, 9), [edited], [], hasMinutes: false);
        var service = fixture.NewService();
        var hit = Assert.Single((await service.AskAsync("8295", id)).Findings);
        Assert.Contains("修订稿命中", hit.Text);
        Assert.Equal(original, Assert.Single(hit.Evidence).OriginalText);
        Assert.Equal(original, Assert.Single((await service.AskAsync("八二九五")).Findings).Text);
        Assert.Single((await service.AskAsync("和𠀱")).Findings);
        Assert.Empty((await service.AskAsync("！")).Findings);
    }

    [Fact]
    public async Task Quotes_are_ranked_by_exactness_then_recency_and_stop_at_six()
    {
        using var fixture = new Fixture();
        var ids = Enumerable.Range(1, 8).Select(day => fixture.Meeting(At(day, 10),
            [fixture.Line("热管理策略的讨论", fixture.Self)], [])).ToArray();
        fixture.Meeting(At(10, 10), [fixture.Line("热管理调整与旧有策略", fixture.Other)], []);
        var result = await fixture.NewService().AskAsync("热管理策略");
        Assert.Equal(ids.Reverse().Take(6), result.Findings.Select(item => Assert.Single(item.Evidence).MeetingId));
    }

    [Fact]
    public async Task Timeline_keeps_project_boundaries_chronology_and_questions_distinct_from_withdrawals()
    {
        using var fixture = new Fixture();
        var obsolete = fixture.Line("PAB 决定采用独立电源。", fixture.Other);
        var changed = fixture.Line("PAB 原方案改为共享电源。", fixture.Self);
        var proposal = fixture.Line("PAB 是否撤回之前的方案？", fixture.Other, start: 4200);
        var final = fixture.Line("PAB 撤回上次的共享电源方案。", fixture.Self);
        var latest = fixture.Meeting(At(17, 10), [final], []);
        var first = fixture.Meeting(At(10, 10), [obsolete], []);
        var middle = fixture.Meeting(At(15, 10), [changed, proposal], []);
        var unrelated = fixture.Meeting(At(17, 11), [fixture.Line("PAB 决定采用完全不同的方案。", fixture.Self)], []);
        var service = fixture.NewService();
        foreach (var id in new[] { first, middle, latest }) await service.LinkMeetingAsync(id, "6102");
        await service.LinkMeetingAsync(unrelated, "别的项目");
        var result = await service.AskAsync("6102 PAB 结论变化");
        Assert.Equal(new[] { obsolete, changed, proposal, final }.Select(line => line.UtteranceId),
            result.Findings.Select(item => Assert.Single(item.Evidence).UtteranceId));
        Assert.Contains("调整", result.Findings[1].Text);
        Assert.Contains("待确认", result.Findings[2].Text);
        Assert.Contains("撤回", result.Findings[3].Text);
        Assert.Equal(4, (await service.AskAsync("PAB 后来有没有修改？", project: "6102")).Findings.Count);
        Assert.Single((await service.AskAsync("PAB 结论变化", first)).Findings);
        Assert.Empty((await service.AskAsync("结论变化")).Findings);
        Assert.Empty((await service.AskAsync("无关议题结论变化", project: "6102")).Findings);
    }

    [Fact]
    public async Task Timeline_never_relies_on_stale_or_invisible_references()
    {
        using var fixture = new Fixture();
        var line = fixture.Line("取决于周四的验证。", fixture.Self);
        var project = fixture.Meeting(At(9, 9), [line], [], decisions: [new("one", "PAB 方式继续执行。", ["missing"])]);
        var stale = fixture.Meeting(At(10, 9), [line], [], decisions: [new("two", "PAB 方式继续执行。", [line.Id])], provisional: true);
        var service = fixture.NewService();
        Assert.Empty((await service.AskAsync("PAB结论变化", project)).Findings);
        Assert.Empty((await service.AskAsync("PAB结论变化", stale)).Findings);
    }

    [Fact]
    public async Task Promises_only_include_accepted_open_local_tasks_with_an_available_source()
    {
        using var fixture = new Fixture();
        var line = fixture.Line("我负责明天提交接口变更清单。", fixture.Self);
        var id = fixture.Meeting(At(17, 10), [line], [fixture.Action(line, "提交接口变更清单", "明天")]);
        var service = fixture.NewService();
        const string query = "最近一个月我有哪些答应别人但还没完成的事情？";
        Assert.Contains("指定自己", (await service.AskAsync(query)).Answer);
        await fixture.Enable(service);
        var task = Assert.Single((await service.GetCenterAsync()).Tasks);
        Assert.Empty((await service.AskAsync(query)).Findings);
        await service.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, task.ProposedDeadline!.DueUtc);
        Assert.Equal(id, Assert.Single(Assert.Single((await service.AskAsync(query)).Findings).Evidence).MeetingId);
        foreach (var phrase in new[] { "最近一个月有哪些答应别人但还没完成的事情？", "近30天我还没完成的承诺", "近30天我答应别人还没完成的事" })
        {
            Assert.True(FollowUpService.IsLocalMeetingQuery(phrase));
            Assert.Equal(id, Assert.Single(Assert.Single((await service.AskAsync(phrase)).Findings).Evidence).MeetingId);
        }
        Assert.False(FollowUpService.IsLocalMeetingQuery("最近一个月李工有哪些答应别人但还没完成的事情？"));
        fixture.Clock.Now = fixture.Clock.Now.AddDays(31);
        Assert.Empty((await service.AskAsync("近30天我的未完成待办")).Findings);
        fixture.Clock.Now = fixture.Clock.Now.AddDays(-31);
        await service.SetTaskStateAsync(task.Id, FollowUpTaskState.Completed);
        Assert.Empty((await service.AskAsync(query)).Findings);
    }

    [Theory]
    [InlineData("温度变化", "温度变化超过五度需要复测。")]
    [InlineData("取消键", "先点取消键退出。")]
    [InlineData("上次为什么取消PAB", "因为资源不足，取消PAB。")]
    public async Task Ordinary_phrases_and_reasons_are_not_misclassified_as_decision_history(string query, string text)
    {
        using var fixture = new Fixture();
        var id = fixture.Meeting(At(16, 9), [fixture.Line(text, fixture.Other)], []);
        Assert.Equal(text, Assert.Single((await fixture.NewService().AskAsync(query, id)).Findings).Evidence.Single().OriginalText);
    }

    [Fact]
    public async Task Losing_visibility_during_a_slow_center_load_never_republishes_an_excluded_quote()
    {
        using var fixture = new Fixture();
        var line = fixture.Line("我下周一提交合成清单。", fixture.Self);
        var first = fixture.Meeting(At(18, 9), [line], [fixture.Action(line, "提交合成清单", "下周一")]);
        var other = fixture.Meeting(At(18, 10), [fixture.Line("其他话题。", fixture.Other)], []);
        var setup = fixture.NewService();
        await fixture.Enable(setup);
        var task = Assert.Single((await setup.GetCenterAsync()).Tasks);
        await setup.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, task.ProposedDeadline!.DueUtc);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = fixture.NewService(onRead: async id =>
        {
            if (id != other) return;
            entered.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        });
        var loading = service.GetCenterAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Meeting(At(18, 9), [], [], first);
        service.ClearSourceCache();
        release.SetResult();
        foreach (var center in new[] { await loading, await service.ReadStoredCenterAsync() })
        {
            var kept = Assert.Single(center.Tasks);
            Assert.Equal(task.Id, kept.Id);
            Assert.Equal(FollowUpTaskState.Open, kept.State);
            var hidden = Assert.Single(kept.Evidence);
            Assert.False(hidden.SourceAvailable);
            Assert.Empty(hidden.OriginalText);
            Assert.Null(hidden.StartMs);
        }
    }

    [Fact]
    public async Task Cancelled_last_read_does_not_publish_a_refresh_snapshot()
    {
        using var fixture = new Fixture();
        var line = fixture.Line("我下周一提交合成清单。", fixture.Self);
        fixture.Meeting(At(18, 9), [line], [fixture.Action(line, "提交合成清单", "下周一")]);
        using var cts = new CancellationTokenSource();
        var service = fixture.NewService(onRead: _ => { cts.Cancel(); return Task.CompletedTask; });
        await fixture.Enable(service);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetCenterAsync(cts.Token));
        Assert.False(service.HasStoredCenterSnapshot);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("MeetingAudioAgent-followup-tests-");
        private readonly Dictionary<Guid, MeetingDetail> meetings = [];
        private readonly Dictionary<Guid, string> originals = [];
        internal readonly PersonProfile Self = new(Guid.NewGuid(), "潘工", 2, null);
        internal readonly PersonProfile Other = new(Guid.NewGuid(), "陈工", 1, null);
        internal readonly MutableClock Clock = new();
        internal readonly VoiceFixture Voice;
        internal AppPaths Paths { get; }

        internal Fixture()
        {
            Paths = new(directory.FullName);
            Voice = new([Self, Other]);
        }

        internal FollowUpService NewService(bool reviewOnly = false, Func<Guid, Task>? onRead = null) => new(Paths, Voice,
            _ => Task.FromResult<IReadOnlyList<MeetingSummary>>(meetings.Values.Select(detail => detail.Meeting).ToArray()),
            async (id, _) =>
            {
                var result = meetings[id];
                if (onRead is not null) await onRead(id);
                return result;
            }, _ => originals, reviewOnly, Clock);

        internal Task Enable(FollowUpService service) => service.SaveSettingsAsync(new() { SelfPersonId = Self.Id, DesktopNotificationsEnabled = true });

        internal MeetingLine Line(string text, PersonProfile? person, long start = 1400, string? original = null, string identity = "Manual")
        {
            var id = Guid.NewGuid();
            originals.Add(id, original ?? text);
            return new(id.ToString("N"), id, 0, originals.Count - 1, start, start + 1400, person?.Name ?? "发言人1",
                person is null ? "Unknown" : identity, text, true, person is null ? null : Key(person));
        }

        internal Guid Meeting(DateTimeOffset? start, IReadOnlyList<MeetingLine> lines, IReadOnlyList<MeetingActionEvidence>? actions,
            Guid? id = null, IReadOnlyList<EvidencePoint>? decisions = null, bool hasMinutes = true, bool provisional = false, bool staleTemplate = false)
        {
            var meetingId = id ?? Guid.NewGuid();
            var name = "会议" + (meetings.Count + 1);
            var source = new MeetingTranscript(meetingId, name, start, null, 9000000, "Asia/Shanghai", true, "转写完整", "source-1", lines);
            var artifact = new MinutesArtifact("{}", "", "", new(name, "", [], []) { ActionEvidence = actions, DecisionEvidence = decisions })
            { IsProvisional = provisional };
            var version = hasMinutes ? new MinutesVersion(Guid.NewGuid(), meetingId, Clock.GetUtcNow(), source.InputVersion, "config", "template", artifact) : null;
            var summary = new MeetingSummary(meetingId, name, name, start, null, source.DurationMs, true, source.CoverageMessage,
                hasMinutes ? MinutesJobState.Completed : MinutesJobState.NotRequested, staleTemplate, hasMinutes, false, null, version?.Id, null, null,
                RecordingState.Completed) { IsProvisionalMinutes = provisional };
            meetings[meetingId] = new(summary, source, version, version is null ? [] : [version], []);
            return meetingId;
        }

        internal MeetingActionEvidence Action(MeetingLine line, string title, string rawDue, PersonProfile? owner = null,
            PersonProfile? recipient = null, string strength = "firm") => new(title, (owner ?? Self).Name, null, recipient?.Name,
                null, rawDue, null, strength, "assigned", [line.Id]) { OwnerIdentity = Key(owner ?? Self), RecipientIdentity = recipient is null ? null : Key(recipient) };

        private static string Key(PersonProfile person) => "person:" + person.Id.ToString("N");

        public void Dispose() => directory.Delete(recursive: true);
    }

    private sealed class MutableClock : TimeProvider
    {
        internal DateTimeOffset Now = At(18, 10);
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }

    private sealed class VoiceFixture(List<PersonProfile> people) : IVoiceService
    {
        internal List<PersonProfile> People => people;
        public Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PersonProfile>>(people.ToArray());
        public Task<VoiceStatus> GetStatusAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<VoiceMatchResult> MatchAsync(VoiceMatchRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PersonProfile> CreatePersonAsync(string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RenamePersonAsync(Guid personId, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<VoiceSampleInfo>> GetSamplesAsync(Guid personId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<VoiceSampleInfo> RegisterSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RemoveSampleAsync(Guid sampleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task MergePersonsAsync(Guid sourcePersonId, Guid targetPersonId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeletePersonAsync(Guid personId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task BackupAsync(string destinationPath, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
