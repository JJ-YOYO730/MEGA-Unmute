using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Tests;

public sealed class CompanionTests
{
    [Fact]
    public async Task CompletedMeetingPresentsOnceAndBulkAcceptanceCanBeUndoneAfterRestart()
    {
        using var fixture = new Fixture();
        var (service, followUps) = await fixture.StartAsync();
        var first = fixture.Line("我明天提交电源验证记录。", fixture.Self, original: "我明天提交电源验证的记录。");
        var second = fixture.Line("我明天提交屏幕测试报告。", fixture.Self);
        var meeting = fixture.Meeting(At(20, 9), [first, second],
            [fixture.Action(first, "提交电源验证记录", fixture.Self, "明天"), fixture.Action(second, "提交屏幕测试报告", fixture.Self, "明天")]);

        await service.RefreshAsync();
        Assert.Null(service.TryPresentNext(isRecording: true));
        var pending = Assert.Single(service.ReadPending());
        Assert.Equal(CompanionKind.AfterMeeting, pending.Kind);
        Assert.Equal("这场有 2 件看起来是你的", pending.Title);
        Assert.Equal(meeting, pending.Evidence[0].MeetingId);
        Assert.Equal("我明天提交电源验证的记录。", pending.Evidence.Single(item => item.UtteranceId == first.UtteranceId).OriginalText);
        Assert.Equal(At(20, 9).AddSeconds(1), pending.Evidence[0].SpokenAt);
        Assert.Equal(pending.Id, service.TryPresentNext(isRecording: false)!.Id);
        Assert.True(await service.ConfirmAllAsync(pending.Id));
        Assert.All((await followUps.GetCenterAsync()).Tasks, task =>
        {
            Assert.Equal(FollowUpTaskState.Open, task.State);
            Assert.Equal(At(21, 17), task.DueUtc);
        });

        var (reloaded, reloadedFollowUps) = fixture.Restart();
        await reloaded.RefreshAsync();
        Assert.Empty(reloaded.ReadPending());
        Assert.Null(reloaded.TryPresentNext(isRecording: false));
        Assert.Equal(CompanionCardState.Processed, reloaded.ReadCard(pending.Id)!.State);
        Assert.True(await reloaded.UndoAsync(pending.Id));
        Assert.All((await reloadedFollowUps.GetCenterAsync()).Tasks, task => Assert.Equal(FollowUpTaskState.Suggested, task.State));
        await reloaded.RefreshAsync();
        Assert.Empty(reloaded.ReadPending());
        Assert.False(await reloaded.UndoAsync(pending.Id));
    }

    [Fact]
    public async Task OwnerQuestionsUseExactEvidenceAndHonorQuietTimeDailyCapAndDisable()
    {
        using var fixture = new Fixture();
        var (service, followUps) = await fixture.StartAsync();
        service.SaveSettings(new() { QuietStart = new(21, 0), QuietEnd = new(7, 0), WrapUp = new(false, 1), WeeklyReviewEnabled = false });
        var lines = Enumerable.Range(1, 4).Select(index => fixture.Line($"我会提交第{index}路电源验证记录。")).ToArray();
        var vague = fixture.Line("我下周提交散热验证记录。", fixture.Self);
        var unassigned = fixture.Line("待整理交付项风险评审清单。", fixture.Other);
        fixture.Meeting(At(20, 9), [.. lines, vague, unassigned],
            [.. lines.Select((line, index) => fixture.Action(line, $"提交第{index + 1}路电源验证记录")),
                fixture.Action(vague, "提交散热验证记录", fixture.Self, "下周"),
                fixture.Action(unassigned, "整理交付项风险评审清单")]);
        fixture.Clock.Now = At(20, 21);
        await service.RefreshAsync();
        Assert.Equal(6, service.ReadPending().Count);
        Assert.All(service.ReadPending(), card => Assert.Equal(CompanionKind.Question, card.Kind));
        Assert.True(service.IsQuiet(isRecording: false));
        Assert.Equal(At(21, 7), service.NextWakeUtc(isRecording: false));
        Assert.Null(service.TryPresentNext(isRecording: false));

        fixture.Clock.Now = At(21, 7);
        var first = Assert.IsType<CompanionCard>(service.TryPresentNext(isRecording: false));
        Assert.Contains("负责人", first.QuestionReason);
        Assert.Contains("「我」", first.QuestionReason);
        Assert.True(await service.AnswerAsync(first.Id, fixture.Other.Id));
        var saved = (await followUps.GetCenterAsync()).Tasks.Single(task => task.Id == first.Tasks[0].Id);
        Assert.Equal(fixture.Other.Name, saved.Owner);
        Assert.Equal(FollowUpDirection.Waiting, saved.Direction);
        Assert.Equal(FollowUpTaskState.Open, saved.State);
        Assert.True(await service.UndoAsync(first.Id));
        Assert.Equal(CompanionCardState.Processed, service.ReadCard(first.Id)!.State);

        for (var index = 0; index < 2; index++)
        {
            var next = Assert.IsType<CompanionCard>(service.TryPresentNext(isRecording: false));
            Assert.True(await service.AnswerAsync(next.Id, null));
        }
        Assert.Null(service.TryPresentNext(isRecording: false));
        Assert.Equal(At(22, 0), service.NextWakeUtc(isRecording: false));
        Assert.Equal(2, service.IncreaseSilence(CompanionKind.Question).Question.DailyLimit);
        Assert.Equal(1, service.IncreaseSilence(CompanionKind.Question).Question.DailyLimit);
        Assert.False(service.IncreaseSilence(CompanionKind.Question).Question.Enabled);
        var (reloaded, _) = fixture.Restart();
        fixture.Clock.Now = At(22, 8);
        await reloaded.RefreshAsync();
        Assert.Empty(reloaded.ReadPending());
        Assert.Null(reloaded.TryPresentNext(isRecording: false));
        Assert.Equal(CompanionCardState.Processed, reloaded.ReadCard(first.Id)!.State);
    }

    [Fact]
    public async Task NotMinePersistsAcrossRestartAndAllowsUndoOrOptionalAssignment()
    {
        using var fixture = new Fixture();
        var (service, _) = await fixture.StartAsync();
        var quote = fixture.Line("我会提交交付核对清单。");
        fixture.Meeting(At(20, 9), [quote], [fixture.Action(quote, "提交交付核对清单")]);
        await service.RefreshAsync();
        var card = Assert.Single(service.ReadPending());
        var taskId = Assert.Single(card.Tasks).Id;

        Assert.True(await service.DeclineQuestionAsync(card.Id));
        Assert.Empty(service.ReadPending());
        Assert.False(await service.DeclineQuestionAsync(card.Id));

        var (reloaded, followUps) = fixture.Restart();
        await reloaded.RefreshAsync();
        Assert.Empty(reloaded.ReadPending());
        Assert.Null(reloaded.TryPresentNext(isRecording: false));
        Assert.True(reloaded.ReadCard(card.Id) is { State: CompanionCardState.Processed, QuestionDeclined: true, CanUndo: true });
        Assert.Equal(FollowUpTaskState.Dismissed, (await followUps.GetCenterAsync()).Tasks.Single(task => task.Id == taskId).State);

        Assert.True(await reloaded.UndoAsync(card.Id));
        Assert.Equal(card.Id, Assert.Single(reloaded.ReadPending()).Id);
        Assert.True(await reloaded.DeclineQuestionAsync(card.Id));
        Assert.False(await reloaded.AnswerAsync(card.Id, fixture.Self.Id));
        Assert.True(await reloaded.AnswerAsync(card.Id, fixture.Other.Id));
        var assigned = (await followUps.GetCenterAsync()).Tasks.Single(task => task.Id == taskId);
        Assert.Equal(FollowUpTaskState.Open, assigned.State);
        Assert.Equal(FollowUpDirection.Waiting, assigned.Direction);
        Assert.Equal(fixture.Other.Name, assigned.Owner);
        Assert.True(await reloaded.UndoAsync(card.Id));
        Assert.Empty(reloaded.ReadPending());
        Assert.Equal(FollowUpTaskState.Dismissed, (await followUps.GetCenterAsync()).Tasks.Single(task => task.Id == taskId).State);
    }

    [Fact]
    public async Task UnassignedActionWithRepeatedCitationsAsksOnce()
    {
        using var fixture = new Fixture();
        var (service, followUps) = await fixture.StartAsync();
        var context = fixture.Line("这周按计划交付。", fixture.Other, 0);
        var quote = fixture.Line("待整理离线验收清单，也待复核打包步骤。", fixture.Other);
        var action = fixture.Action(quote, "整理离线验收清单");
        var wider = action with { LineIds = [context.Id, quote.Id] };
        var meeting = fixture.Meeting(At(20, 9), [context, quote], [wider, action]);

        await service.RefreshAsync();
        var card = Assert.Single(service.ReadPending());
        Assert.Equal(CompanionKind.Question, card.Kind);
        Assert.Equal(quote.UtteranceId, Assert.Single(card.Evidence).UtteranceId);
        Assert.True(await service.AnswerAsync(card.Id, fixture.Self.Id));
        var (reloaded, _) = fixture.Restart();
        await reloaded.RefreshAsync();
        Assert.Empty(reloaded.ReadPending());
        Assert.Equal(FollowUpTaskState.Open, Assert.Single((await followUps.GetCenterAsync()).Tasks).State);

        fixture.Meeting(At(20, 9), [context, quote], [fixture.Action(quote, "复核打包步骤")], meetingId: meeting);
        await reloaded.RefreshAsync();
        var next = Assert.Single(reloaded.ReadPending());
        Assert.Equal("复核打包步骤", Assert.Single(next.Tasks).Title);
        Assert.NotEqual(card.Id, next.Id);
    }

    [Fact]
    public async Task ManualReadAndDeferKeepCardsAvailableWithoutAnotherPopup()
    {
        using var fixture = new Fixture();
        var (service, _) = await fixture.StartAsync();
        foreach (var name in new[] { "电源", "接口" })
        {
            var line = fixture.Line($"我明天提交{name}验证记录。", fixture.Self);
            fixture.Meeting(At(20, 9), [line], [fixture.Action(line, $"提交{name}验证记录", fixture.Self, "明天")]);
        }
        await service.RefreshAsync();
        Assert.Equal(2, service.ReadPending().Count);
        var data = service.ReadPending();
        service.MarkRead(data[0].Id);
        service.Defer(data[1].Id);
        var (reloaded, _) = fixture.Restart();
        await reloaded.RefreshAsync();
        Assert.Equal(2, reloaded.ReadPending().Count);
        Assert.All(reloaded.ReadPending(), card => Assert.NotNull(card.ReadAtUtc));
        Assert.True(reloaded.ReadCard(data[1].Id)!.Deferred);
        Assert.Null(reloaded.TryPresentNext(isRecording: false));
    }

    [Fact]
    public async Task HistoricalQuestionsAreNotBootstrappedAndDisablingPreservesRecentUnansweredQuestions()
    {
        using var fixture = new Fixture();
        var (service, _) = await fixture.StartAsync();
        fixture.Clock.Now = At(18, 12);
        var oldLine = fixture.Line("我会提交电源孤立工况的验证记录。");
        fixture.Meeting(At(18, 9), [oldLine], [fixture.Action(oldLine, "提交电源孤立工况的验证记录")]);
        fixture.Clock.Now = At(20, 12);
        await service.RefreshAsync();
        Assert.Empty(service.ReadPending());

        var recentLine = fixture.Line("我会提交屏幕故障跳变的验证记录。");
        fixture.Meeting(At(20, 9), [recentLine], [fixture.Action(recentLine, "提交屏幕故障跳变的验证记录")]);
        await service.RefreshAsync();
        var question = Assert.Single(service.ReadPending());
        service.UpdateSettings(settings => settings with { Question = settings.Question with { Enabled = false } });
        fixture.Clock.Now = At(22, 12);
        await service.RefreshAsync();
        Assert.Empty(service.ReadPending());
        Assert.Equal(CompanionCardState.Pending, service.ReadCard(question.Id)!.State);
        service.UpdateSettings(settings => settings with { Question = settings.Question with { Enabled = true } });
        var (reloaded, _) = fixture.Restart();
        await reloaded.RefreshAsync();
        Assert.Equal(question.Id, Assert.Single(reloaded.ReadPending()).Id);
        Assert.Equal(recentLine.UtteranceId, Assert.Single(reloaded.TryPresentNext(false)!.Evidence).UtteranceId);
    }

    [Fact]
    public async Task WeekdayWrapUpReadsLocalActivityAndSupportsCompletionAndPostponementUndo()
    {
        using var fixture = new Fixture();
        var (service, followUps) = await fixture.StartAsync();
        service.SaveSettings(new() { AfterMeeting = new(false, 3), Question = new(false, 3), WeeklyReviewEnabled = false });
        var line = fixture.Line("我今天发送完整验证清单。", fixture.Self);
        var meeting = fixture.Meeting(At(20, 9), [line], [fixture.Action(line, "发送完整验证清单", fixture.Self, "今天")]);
        var task = Assert.Single((await followUps.GetCenterAsync()).Tasks);
        await followUps.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, At(20, 17));
        var schedule = await followUps.SaveScheduleAsync(new(Guid.Empty, "验证工作会", At(21, 9), meeting));

        fixture.Clock.Now = At(20, 17, 59);
        await service.RefreshAsync();
        Assert.Null(service.TryPresentNext(isRecording: false));
        Assert.Equal(At(20, 18), service.NextWakeUtc(isRecording: false));
        fixture.Clock.Now = At(20, 18, 1);
        await service.RefreshAsync(includeMeetings: false);
        var card = Assert.IsType<CompanionCard>(service.TryPresentNext(isRecording: false));
        Assert.Equal(CompanionKind.WrapUp, card.Kind);
        Assert.Equal(1, card.WrapUp!.MeetingCount);
        Assert.Equal(1, card.WrapUp.NewTaskCount);
        Assert.Equal(schedule.Id, card.WrapUp.FirstTomorrow!.ScheduleId);
        Assert.Equal(task.Id, Assert.Single(card.Tasks).Id);
        Assert.Equal(meeting, Assert.Single(card.Evidence).MeetingId);
        Assert.True(await service.ApplyWrapUpAsync(card.Id, task.Id, FollowUpUpdateKind.Reschedule));
        Assert.Equal(At(21, 17), Assert.Single((await followUps.GetCenterAsync()).Tasks).DueUtc);
        Assert.True(await service.UndoAsync(card.Id));
        Assert.Equal(At(20, 17), Assert.Single((await followUps.GetCenterAsync()).Tasks).DueUtc);
        Assert.True(await service.ApplyWrapUpAsync(card.Id, task.Id, FollowUpUpdateKind.Complete));
        Assert.Equal(FollowUpTaskState.Completed, Assert.Single((await followUps.GetCenterAsync()).Tasks).State);
        Assert.True(await service.UndoAsync(card.Id));
        Assert.Equal(FollowUpTaskState.Open, Assert.Single((await followUps.GetCenterAsync()).Tasks).State);
        service.MarkProcessed(card.Id);
        var (reloaded, _) = fixture.Restart();
        await reloaded.RefreshAsync();
        Assert.Empty(reloaded.ReadPending());
        Assert.Equal(At(23, 18), reloaded.NextWakeUtc(isRecording: false));
    }

    [Fact]
    public async Task MeetingIntervalDefersQueuedCardsUntilItsEnd()
    {
        using var fixture = new Fixture();
        var (service, _) = await fixture.StartAsync();
        service.SaveSettings(new() { WrapUp = new(false, 1) });
        var line = fixture.Line("我明天发出固件验证记录。", fixture.Self);
        fixture.Meeting(At(20, 9), [line], [fixture.Action(line, "发出固件验证记录", fixture.Self, "明天")]);
        fixture.Meeting(At(20, 11, 55), [], [], hasMinutes: false);
        await service.RefreshAsync();
        Assert.True(service.IsQuiet(isRecording: false));
        Assert.Null(service.TryPresentNext(isRecording: false));
        Assert.Equal(At(20, 12, 25), service.NextWakeUtc(isRecording: false));
        fixture.Clock.Now = At(20, 12, 25);
        Assert.False(service.IsQuiet(isRecording: false));
        Assert.Equal(CompanionKind.AfterMeeting, service.TryPresentNext(isRecording: false)!.Kind);
    }

    [Fact]
    public async Task APreviousDaysWrapUpRemainsAvailableWithItsDateAndDoesNotPopUp()
    {
        using var fixture = new Fixture();
        var (service, _) = await fixture.StartAsync();
        fixture.Clock.Now = At(20, 18);
        await service.RefreshAsync();
        var card = Assert.Single(service.ReadPending());
        Assert.Equal(CompanionKind.WrapUp, card.Kind);
        fixture.Clock.Now = At(21, 8);
        var (reloaded, _) = fixture.Restart();
        await reloaded.RefreshAsync();
        Assert.Null(reloaded.TryPresentNext(false));
        var historical = Assert.Single(reloaded.ReadPending());
        Assert.Equal(card.Id, historical.Id);
        Assert.Equal("11月20日收尾", historical.Title);
    }

    [Fact]
    public async Task LocalHabitProofAndPersonFactsCanBeDeletedThenClearedWithoutReappearing()
    {
        using var fixture = new Fixture();
        var (service, followUps) = await fixture.StartAsync();
        for (var index = 0; index < 3; index++)
        {
            var fromSelf = fixture.Line($"我今天给{fixture.Other.Name}发送第{index + 1}版验证清单。", fixture.Self);
            var fromOther = fixture.Line($"我今天给{fixture.Self.Name}提交第{index + 1}版校对说明，继续聊安全验证接口。", fixture.Other, 3000);
            fixture.Meeting(At(17 + index, 9), [fromSelf, fromOther],
                [fixture.Action(fromSelf, $"发送第{index + 1}版验证清单", fixture.Self, "今天", fixture.Other),
                    fixture.Action(fromOther, $"提交第{index + 1}版校对说明", fixture.Other, "今天", fixture.Self)],
                "安全验证接口", [new("topic", "安全验证接口", [fromOther.Id])]);
        }
        var historical = (await followUps.GetCenterAsync()).Tasks;
        foreach (var task in historical)
        {
            await followUps.AcceptTaskAsync(task.Id, task.Direction!.Value, At(20, 17));
            if (task.Direction != FollowUpDirection.Promised) continue;
            await followUps.SetDueAsync(task.Id, At(25, 17));
            await followUps.SetTaskStateAsync(task.Id, FollowUpTaskState.Completed);
        }

        var patterns = await service.GetHabitsAsync();
        Assert.Contains(patterns, habit => habit.Id == "completion:hours");
        Assert.Contains(patterns, habit => habit.Id == "meeting:hours");
        Assert.All(patterns, habit => Assert.True(habit.Samples.Count >= 3 && habit.Evidence.Count >= 3));
        var delayed = Assert.Single(patterns, habit => habit.Text.Contains("「验证」类跟进", StringComparison.Ordinal));
        var target = historical.First(task => task.Direction == FollowUpDirection.Promised);
        var suggestion = Assert.IsType<CompanionRescheduleSuggestion>(service.GetRescheduleSuggestion(target));
        Assert.Equal(At(25, 17), suggestion.DueUtc);
        Assert.Contains("周三", suggestion.Label);
        Assert.True(suggestion.Evidence.Count >= 3);
        service.DeleteHabit(delayed.Id, neverMention: true);
        var (reloaded, _) = fixture.Restart();
        Assert.DoesNotContain(await reloaded.GetHabitsAsync(), habit => habit.Id == delayed.Id);

        var person = await reloaded.GetPersonMemoryAsync(fixture.Other.Id);
        Assert.Equal(3, person.Meetings.Count);
        Assert.Equal(3, person.FromYou.Count);
        Assert.Equal(3, person.FromThem.Count);
        Assert.All(person.FromYou, item => Assert.Equal(FollowUpTaskState.Completed, item.TaskState));
        Assert.Equal(At(19, 9), person.LastMet!.TimeUtc);
        Assert.Contains(person.Topics, topic => topic.Text.Contains("安全验证接口", StringComparison.Ordinal) && topic.Evidence.Count == 3);
        reloaded.DeletePersonMemoryFact(fixture.Other.Id, person.Meetings[0].Id);
        var (third, _) = fixture.Restart();
        Assert.Equal(2, (await third.GetPersonMemoryAsync(fixture.Other.Id)).Meetings.Count);
        third.DeletePersonMemory(fixture.Other.Id);
        Assert.Empty((await third.GetPersonMemoryAsync(fixture.Other.Id)).Meetings);
        third.ClearMemories();
        var (cleared, _) = fixture.Restart();
        Assert.Empty(await cleared.GetHabitsAsync());
        Assert.Null(cleared.GetRescheduleSuggestion(target));
        Assert.Empty((await cleared.GetPersonMemoryAsync(fixture.Other.Id)).FromYou);
        Assert.Equal(6, (await followUps.GetCenterAsync()).Tasks.Count);
    }

    [Fact]
    public async Task CommitmentTimelinePersistsChangesAndCountsOnlySupportedLaterMentions()
    {
        using var fixture = new Fixture();
        var (companion, followUps) = await fixture.StartAsync();
        await followUps.SaveSettingsAsync(new() { SelfPersonId = fixture.Self.Id, DesktopNotificationsEnabled = true });
        companion.SaveSettings(new() { WrapUp = new(false, 1), WeeklyReviewEnabled = false, HabitsEnabled = false });
        fixture.Clock.Now = At(23, 12);
        var opening = fixture.Line("我会提交安装包校验清单。", fixture.Self);
        var original = fixture.Meeting(At(23, 9), [opening], [fixture.Action(opening, "提交安装包校验清单", fixture.Self, "明天")], "周会");
        var task = Assert.Single((await followUps.GetCenterAsync()).Tasks);
        await followUps.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, At(24, 9));
        fixture.Clock.Now = At(24, 10);
        Assert.Single(await followUps.ClaimDueRemindersAsync());
        await followUps.SetDueAsync(task.Id, At(25, 17));
        fixture.Meeting(At(24, 10), [fixture.Line("提交安装包校验清单。", fixture.Other)], []);
        var repeated = fixture.Line("关于提交安装包校验清单，我下午处理。", fixture.Self);
        var later = fixture.Meeting(At(24, 11), [repeated], [], "交付复核");
        fixture.Clock.Now = At(24, 13);
        await companion.RefreshAsync();
        var mention = Assert.Single(companion.ReadPending(), card => card.Kind == CompanionKind.CommitmentMention);
        Assert.Equal(task.Id, mention.CommitmentId);
        await companion.RefreshAsync();
        Assert.Single(companion.ReadPending(), card => card.Kind == CompanionKind.CommitmentMention);
        await followUps.SetTaskStateAsync(task.Id, FollowUpTaskState.Completed);
        await followUps.SetTaskStateAsync(task.Id, FollowUpTaskState.Archived);

        var timeline = await fixture.Restart().FollowUps.ReadCommitmentTimelineAsync(task.Id);
        Assert.Contains("今天第二次被提到", timeline.SecondMention);
        Assert.Equal(original, Assert.Single(timeline.Events, item => item.Kind == CommitmentEventKind.Origin).Evidence!.MeetingId);
        Assert.Equal(later, Assert.Single(timeline.Events, item => item.Kind == CommitmentEventKind.Mentioned).Evidence!.MeetingId);
        Assert.Equal(At(25, 17), Assert.Single(timeline.Events, item => item.Kind == CommitmentEventKind.Rescheduled).DueUtc);
        foreach (var kind in new[] { CommitmentEventKind.Accepted, CommitmentEventKind.Reminded, CommitmentEventKind.Completed, CommitmentEventKind.Archived })
            Assert.Single(timeline.Events, item => item.Kind == kind);
    }

    [Fact]
    public async Task WeeklyReviewUsesLocalWeekScheduleAndCountsOnlyThisWeeksConfirmedWork()
    {
        using var fixture = new Fixture();
        var (companion, followUps) = await fixture.StartAsync();
        fixture.Clock.Now = At(23, 12);
        fixture.Meeting(At(20, 9), [fixture.Line("确认旧版交付记录。", fixture.Other)], [], "上周验证会议");
        var tasks = new[] { "整理安装包校验清单", "提交便携包发布说明", "完成部署条件复核" };
        var lines = tasks.Select(task => fixture.Line("我会" + task + "。", fixture.Self)).ToArray();
        fixture.Meeting(At(23, 9), [.. lines, fixture.Line("我会核对交付结果。", fixture.Other)],
            lines.Select((line, index) => fixture.Action(line, tasks[index], fixture.Self, "明天")).ToArray(), "本周交付验证");
        var open = (await followUps.GetCenterAsync()).Tasks;
        var zone = MeetingTime.GetTimeZone("Asia/Shanghai");
        var profile = (await followUps.ReadStoredCenterAsync()).Settings;
        foreach (var task in open.Take(2))
            await followUps.AcceptTaskAsync(task.Id, FollowUpDirection.Promised, At(24, 17));
        Assert.Null(followUps.WeeklyPraise(profile, new(), new(2026, 11, 27), zone, At(27, 18)));
        await followUps.AcceptTaskAsync(open[2].Id, FollowUpDirection.Promised, At(24, 17));
        await followUps.SetTaskStateAsync(open[0].Id, FollowUpTaskState.Completed);
        await followUps.SetDueAsync(open[1].Id, At(25, 17));
        await followUps.SetDueAsync(open[1].Id, At(26, 17));
        fixture.Clock.Now = At(27, 17, 29);
        companion.SaveSettings(new() { AfterMeeting = new(false, 1), Question = new(false, 1) });
        await companion.RefreshAsync();
        Assert.Empty(companion.ReadPending());
        Assert.Equal(At(27, 17, 30), companion.NextWakeUtc(false));
        fixture.Clock.Now = At(27, 17, 30);
        await companion.RefreshAsync();
        Assert.Equal(CompanionKind.WeeklyReview, Assert.Single(companion.ReadPending()).Kind);
        var week = await followUps.ReadWeeklyReviewAsync();
        Assert.Equal(new DateOnly(2026, 11, 23), week.Start);
        Assert.Equal(1, week.MeetingCount);
        Assert.Equal(3, week.NewCount);
        Assert.Equal(1, week.CompletedCount);
        Assert.Contains(week.Blocked, item => item.Text.Contains(open[1].Title) && item.Count == 2);
        Assert.Equal(fixture.Other.Name, Assert.Single(week.FrequentPeople).Text);
        Assert.Contains(week.Topics, topic => topic.Text == "本周交付验证");
        Assert.Equal(1, (await followUps.ReadWeeklyReviewAsync(week.Start.AddDays(-7))).MeetingCount);

        fixture.Clock.Now = At(27, 18);
        await companion.RefreshAsync();
        var wrap = Assert.Single(companion.ReadPending(), card => card.Kind == CompanionKind.WrapUp);
        Assert.Equal("这周你答应的 3 件完成了 1 件", wrap.WrapUp!.WeeklyPraise);
        companion.UpdateSettings(settings => settings with { WeeklyPraiseEnabled = false });
        Assert.Null(companion.ReadCard(wrap.Id)!.WrapUp!.WeeklyPraise);
        Assert.Null(followUps.WeeklyPraise(profile, new(), new(2026, 11, 26), zone, fixture.Clock.Now));
    }

    [Fact]
    public async Task MeetingQuestionUsesTrackedTextServiceAndRequiresVerifiedSourceNumbers()
    {
        using var fixture = new Fixture();
        var (_, followUps) = await fixture.StartAsync();
        var line = fixture.Line("安装包校验清单由林同事完成。", fixture.Self);
        var source = fixture.Meeting(At(20, 8), [line], []);
        var mock = new QuestionClient();
        var config = new TextApiConfiguration("https://offline.invalid", "fixture");
        var answer = await followUps.AskWithTextAsync("安装包校验清单？", mock, config);
        Assert.Equal(TextUsagePurpose.MeetingQuestion, mock.Purpose);
        Assert.Equal(source, Assert.Single(Assert.Single(answer.Findings).Evidence).MeetingId);
        Assert.Equal("林同事负责", Assert.Single(answer.Findings).Text);
        mock.Response = """{"findings":[{"text":"无效出处","sources":[99]}]}""";
        answer = await followUps.AskWithTextAsync("安装包校验清单？", mock, config);
        Assert.Equal(line.Text, Assert.Single(answer.Findings).Text);
        mock.Cancel = true;
        using var token = new CancellationTokenSource();
        var pending = followUps.AskWithTextAsync("安装包校验清单？", mock, config, token.Token);
        await mock.CancellationStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        token.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Theory]
    [InlineData("minutes")]
    [InlineData("unavailable")]
    public async Task MeetingQuestionRejectsReplacedMinutesOrUnreadableEvidenceAfterSending(string change)
    {
        using var fixture = new Fixture();
        var (_, followUps) = await fixture.StartAsync();
        var line = fixture.Line("安装包校验清单由林同事完成。", fixture.Self);
        var meeting = fixture.Meeting(At(20, 8), [line], [], "交付会议");
        var mock = new QuestionClient
        {
            AfterSend = () =>
            {
                if (change == "minutes")
                    fixture.Meeting(At(20, 8), [line], [], "交付会议", meetingId: meeting);
                else
                    fixture.BeforeSummaries = () => throw new InvalidOperationException("internal diagnostic");
                followUps.ClearSourceCache();
            }
        };

        var answer = await followUps.AskWithTextAsync("安装包校验清单？", mock, new("https://offline.invalid", "fixture"));
        Assert.Empty(answer.Findings);
        Assert.Contains("已发送，可能计费，不自动重发", answer.Answer);
        Assert.DoesNotContain("diagnostic", answer.Answer);
        Assert.Equal(1, mock.Requests);
    }

    private sealed class QuestionTransport(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        internal int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Count);
            return respond(ct);
        }
        internal static HttpResponseMessage Ok() => new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"finish_reason":"stop","message":{"content":"OK"}}]}""")
        };
    }

    [Theory]
    [InlineData("lookup-key")]
    [InlineData("lookup-history")]
    [InlineData("locked")]
    [InlineData("paused")]
    [InlineData("uncertain")]
    public async Task MeetingQuestionPinsAccountBeforeLookingUpEvidenceAndPreservesUncertainResults(string scenario)
    {
        using var fixture = new Fixture();
        var (_, followUps) = await fixture.StartAsync();
        var line = fixture.Line("安装包校验清单由林同事完成。", fixture.Self);
        fixture.Meeting(At(20, 8), [line], []);
        var settings = new AppSettings { TextApiBaseUrl = "https://offline.invalid", TextApiModel = "fixture" };
        var credentials = new SettingsService(fixture.Paths);
        credentials.SaveTextApiKey("synthetic-key-a", settings.TextApiBaseUrl);
        Assert.NotNull(TextServiceHistory.SavedBinding(credentials, settings.TextApiBaseUrl, create: true));
        var history = Path.Combine(fixture.Paths.DataRoot, "text-service-status.dpapi");
        if (scenario == "paused") TextServiceHistory.For(credentials).Pause(
            TextServiceHistory.SavedScope(credentials, settings.TextApiBaseUrl)!, new(DateTimeOffset.UtcNow, 402, true, ""));
        fixture.BeforeSummaries = () =>
        {
            if (scenario == "lookup-key") credentials.SaveTextApiKey("synthetic-key-b", settings.TextApiBaseUrl);
            if (scenario == "lookup-history") File.WriteAllBytes(history, [1, 2, 3]);
        };
        using var locked = scenario == "locked" ? File.Open(history, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        var handler = new QuestionTransport(_ => throw new HttpRequestException("simulated loss"));
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, credentials, http);
        var query = followUps.AskWithTextAsync("安装包校验清单？", client, TextApiConfiguration.From(settings));
        if (scenario == "uncertain")
        {
            var error = await Assert.ThrowsAsync<GenerationFailureException>(() => query);
            Assert.True(error.Uncertain);
            Assert.False(error.BlockedBeforeSend);
            Assert.Equal(1, handler.Count);
            return;
        }
        Assert.Equal(line.Text, Assert.Single((await query).Findings).Text);
        Assert.Equal(0, handler.Count);
        if (scenario == "lookup-history") Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(history));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("credential")]
    public async Task MeetingQuestionRechecksVisibilityAndAccountAfterTheLimiterReleases(string change)
    {
        using var fixture = new Fixture();
        var (_, followUps) = await fixture.StartAsync();
        var line = fixture.Line("安装包校验清单由林同事完成。", fixture.Self);
        fixture.Meeting(At(20, 8), [line], []);
        var settings = new AppSettings
            { TextApiBaseUrl = "https://offline.invalid", TextApiModel = "fixture", TextConcurrency = 1 };
        var credentials = new SettingsService(fixture.Paths);
        credentials.SaveTextApiKey("synthetic-key-a", settings.TextApiBaseUrl);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new QuestionTransport(async ct =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return QuestionTransport.Ok();
        });
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, credentials, http);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var config = TextApiConfiguration.From(settings);
        var first = client.CompleteAsync(config, "", "", deadline.Token);
        await started.Task.WaitAsync(deadline.Token);
        var query = followUps.AskWithTextAsync("安装包校验清单？", client, config, deadline.Token);
        try
        {
            while (client.StartWorkload().CapacityWaits == 0) await Task.Delay(10, deadline.Token);
            if (change == "source") followUps.ClearSourceCache();
            else credentials.SaveTextApiKey("synthetic-key-b", settings.TextApiBaseUrl);
        }
        finally { release.TrySetResult(); }
        Assert.Equal("OK", await first);
        var answer = await query;
        if (change == "source") Assert.Empty(answer.Findings);
        else Assert.Equal(line.Text, Assert.Single(answer.Findings).Text);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task MeetingQuestionRechecksEvidenceBeforeRetryingAnUnbilledThrottle()
    {
        using var fixture = new Fixture();
        var (_, followUps) = await fixture.StartAsync();
        fixture.Meeting(At(20, 8), [fixture.Line("安装包校验清单由林同事完成。", fixture.Self)], []);
        var settings = new AppSettings { TextApiBaseUrl = "https://offline.invalid", TextApiModel = "fixture" };
        var credentials = new SettingsService(fixture.Paths);
        credentials.SaveTextApiKey("synthetic-key-a", settings.TextApiBaseUrl);
        var handler = new QuestionTransport(_ =>
        {
            followUps.ClearSourceCache();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
                { Content = new StringContent("""{"error":{"message":"requests per minute"}}""") });
        });
        using var http = new HttpClient(handler);
        using var client = new TextCompletionClient(settings, credentials, http);
        var answer = await followUps.AskWithTextAsync("安装包校验清单？", client,
            TextApiConfiguration.From(settings) with { RateLimitRetries = 1 });
        Assert.Empty(answer.Findings);
        Assert.Equal(1, handler.Count);
    }

    private sealed class QuestionClient : ITextCompletionClient
    {
        public TaskCompletionSource CancellationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TextUsagePurpose Purpose { get; private set; }
        public bool Cancel { get; set; }
        public Action? AfterSend { get; init; }
        public int Requests { get; private set; }
        public string Response { get; set; } = """{"findings":[{"text":"林同事负责","sources":[1]}]}""";
        public async Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
            TextUsagePurpose purpose, TextUsageContext? context, CancellationToken ct)
        {
            Purpose = purpose;
            if (context?.BeforeSend is { } beforeSend) await beforeSend(ct);
            Requests++;
            if (Cancel)
            {
                CancellationStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            AfterSend?.Invoke();
            return Response;
        }
        public Task<string> CompleteAsync(TextApiConfiguration configuration, string systemPrompt, string userPrompt,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TextConnectionResult> TestConnectionAsync(TextApiConfiguration configuration, string? unsavedApiKey = null,
            CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ReviewOnlyDoesNotCreateCompanionStore()
    {
        using var fixture = new Fixture();
        var (service, _) = fixture.Restart(reviewOnly: true);
        await service.RefreshAsync();
        Assert.Empty(service.ReadPending());
        Assert.Null(service.TryPresentNext(isRecording: false));
        Assert.Empty(await service.GetHabitsAsync());
        Assert.False(File.Exists(Path.Combine(fixture.Paths.DataRoot, "assistant.db")));
    }

    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 11, day, hour, minute, 0, TimeSpan.FromHours(8));

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("MeetingAudioAgent-companion-tests-");
        private readonly Dictionary<Guid, MeetingDetail> meetings = [];
        private readonly Dictionary<Guid, string> originals = [];
        internal readonly PersonProfile Self = new(Guid.NewGuid(), "林同事", 1, null);
        internal readonly PersonProfile Other = new(Guid.NewGuid(), "周同事", 1, null);
        internal readonly MutableClock Clock = new();
        internal AppPaths Paths => new(directory.FullName);

        internal async Task<(CompanionService, FollowUpService)> StartAsync()
        {
            var (service, followUps) = Restart();
            service.UpdateSettings(settings => settings with { WeeklyReviewEnabled = false });
            await followUps.SaveSettingsAsync(new() { SelfPersonId = Self.Id });
            return (service, followUps);
        }

        internal (CompanionService Service, FollowUpService FollowUps) Restart(bool reviewOnly = false)
        {
            var followUps = new FollowUpService(Paths, new VoiceFixture([Self, Other]), Summaries,
                (id, _) => Task.FromResult(meetings[id]), _ => originals, reviewOnly, Clock);
            return (new CompanionService(Paths, Summaries, followUps, reviewOnly, Clock), followUps);
        }

        internal Action? BeforeSummaries;

        private Task<IReadOnlyList<MeetingSummary>> Summaries(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            BeforeSummaries?.Invoke();
            return Task.FromResult<IReadOnlyList<MeetingSummary>>(meetings.Values.Select(detail => detail.Meeting).ToArray());
        }

        internal MeetingLine Line(string text, PersonProfile? person = null, long start = 1000, string? original = null)
        {
            var id = Guid.NewGuid();
            originals.Add(id, original ?? text);
            return new(id.ToString("N"), id, 0, originals.Count - 1, start, start + 1000, person?.Name ?? "发言人1",
                person is null ? "Unknown" : "Manual", text, true, person is null ? null : FollowUpEvidenceAnalysis.PersonKey(person.Id));
        }

        internal MeetingActionEvidence Action(MeetingLine line, string text, PersonProfile? owner = null, string? due = null,
            PersonProfile? recipient = null) => new(text, owner?.Name, null, recipient?.Name, null, due, null, "firm", "assigned", [line.Id])
        {
            OwnerIdentity = owner is null ? null : FollowUpEvidenceAnalysis.PersonKey(owner.Id),
            RecipientIdentity = recipient is null ? null : FollowUpEvidenceAnalysis.PersonKey(recipient.Id)
        };

        internal Guid Meeting(DateTimeOffset start, MeetingLine[] lines, MeetingActionEvidence[] actions, string? title = null,
            EvidencePoint[]? highlights = null, bool hasMinutes = true, Guid? meetingId = null)
        {
            var id = meetingId ?? Guid.NewGuid();
            title ??= $"合成会议 {meetings.Count + 1}";
            var source = new MeetingTranscript(id, title, start, start.AddMinutes(30), 1800000, "Asia/Shanghai", true, "已转写", id.ToString("N"), lines);
            var artifact = new MinutesArtifact("{}", "", "", new(title, "", highlights ?? [], []) { ActionEvidence = actions });
            var version = hasMinutes ? new MinutesVersion(Guid.NewGuid(), id, Clock.GetUtcNow(), source.InputVersion, "config", "template", artifact) : null;
            var summary = new MeetingSummary(id, title, title, start, source.EndUtc, source.DurationMs, true, source.CoverageMessage,
                hasMinutes ? MinutesJobState.Completed : MinutesJobState.NotRequested, false, hasMinutes, false, null, version?.Id, null, null,
                RecordingState.Completed) { MinutesPresentationVersion = source.InputVersion, MinutesCreatedAtUtc = version?.CreatedAtUtc };
            meetings[id] = new(summary, source, version, version is null ? [] : [version], []);
            return id;
        }

        public void Dispose() => directory.Delete(recursive: true);
    }

    private sealed class MutableClock : TimeProvider
    {
        internal DateTimeOffset Now = At(20, 12);
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }

    private sealed class VoiceFixture(List<PersonProfile> people) : IVoiceService
    {
        public Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PersonProfile>>(people);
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
