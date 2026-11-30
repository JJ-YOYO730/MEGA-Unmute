using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Tests;

public sealed class ProfileTests
{
    [Fact]
    public async Task PermissionsDefaultOffAndOnlyInvokeAuthorizedSources()
    {
        using var fixture = new Fixture();
        Assert.Equal(ProfileSources.None, (await fixture.Service.GetAsync()).Sources);
        Assert.Equal((0, 0, 0), fixture.SourceReads);

        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Minutes);
        Assert.Equal(ProfileSources.Minutes, (await fixture.Reopen().GetAsync()).Sources);
        Assert.Equal((1, 0, 0), fixture.SourceReads);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.AddManualAsync(fixture.Self, ProfileSection.Work, "我的文字"));

        fixture.Selected = fixture.Other;
        Assert.Equal(ProfileSources.None, (await fixture.Reopen().GetAsync()).Sources);
        Assert.Equal((1, 0, 0), fixture.SourceReads);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Calendar));
    }

    [Fact]
    public async Task RevokedAuthorizationDoesNotReturnAnInFlightRead()
    {
        using var fixture = new Fixture();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.OnReadMinutes = async () => { started.SetResult(); await finish.Task; };
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Minutes | ProfileSources.Transcript | ProfileSources.Calendar);
        var reading = fixture.Service.GetAsync();
        await started.Task;
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.None);
        finish.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reading);
        Assert.Empty((await fixture.Service.GetAsync()).Entries);
        Assert.Equal((1, 0, 0), fixture.SourceReads);
    }

    [Fact]
    public async Task SameNameOrMentionInMinutesDoesNotAttributeAnActionToTheUser()
    {
        using var fixture = new Fixture();
        var meeting = Guid.NewGuid();
        fixture.Minutes.Add(new(meeting, "接口讨论", At(1),
        [
            Action("整理接口表", "person:" + fixture.Self.ToString("N")),
            Action("提交其他方案", "person:" + fixture.Other.ToString("N")),
            Action("只是提到同名的人", null)
        ]));
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Minutes);

        var entry = Assert.Single((await fixture.Service.GetAsync()).Entries);
        Assert.Equal("整理接口表", entry.Text);
        Assert.Equal(ProfileEntryStatus.RecordedAction, entry.Status);
        var proof = Assert.Single(entry.Evidence);
        Assert.Equal(meeting, proof.MeetingId);
        Assert.Equal(At(1), proof.TimeUtc);

        static MeetingActionEvidence Action(string text, string? subject) => new(text, "张三", null, null, null, null, null,
            "unspecified", "assigned", [Guid.NewGuid().ToString("N")]) { OwnerIdentity = subject };
    }

    [Fact]
    public async Task WhoDescribesAProjectCanDifferFromWhoOwnsIt()
    {
        using var fixture = new Fixture();
        var meeting = Guid.NewGuid();
        fixture.Transcripts.Add(new(meeting, "接口讨论", At(1),
        [
            Line(meeting, fixture.Self, "我负责底盘诊断项目。", 1),
            Line(meeting, fixture.Self, "李四负责座舱通信项目。", 2),
            Line(meeting, fixture.Other, "我负责座舱通信项目。", 3),
            Line(meeting, fixture.Other, "张三目前负责车身网关项目。", 4),
            Line(meeting, fixture.Self, "我可能负责转向联调项目。", 5),
            Line(meeting, fixture.Self, "我和李四一起联调诊断接口。", 6),
            Line(meeting, fixture.Self, "如果我负责刹车系统项目，就要重排。", 7),
            Line(meeting, fixture.Self, "我正在推进驾驶座项目。", 8) with { IdentitySource = IdentitySource.Suggested },
            Line(meeting, fixture.Self, "我已经提交网关升级项目的接口表。", 9)
        ]));
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Transcript);

        var result = (await fixture.Service.GetAsync()).Entries;
        Assert.Equal(3, result.Count(entry => entry.Section == ProfileSection.Project));
        Assert.Contains(result, entry => entry.Text.Contains("底盘诊断项目"));
        Assert.Contains(result, entry => entry.Text.Contains("车身网关项目"));
        Assert.Contains(result, entry => entry.Text.Contains("已经提交") && entry.Status == ProfileEntryStatus.Statement);
        var relationship = Assert.Single(result, entry => entry.Section == ProfileSection.Collaboration);
        Assert.Contains("李四", relationship.Text);
        Assert.Equal(At(1).AddSeconds(6), Assert.Single(relationship.Evidence).TimeUtc);
    }

    [Fact]
    public async Task HabitNeedsEvidenceFromTwoDifferentDatedMeetings()
    {
        using var fixture = new Fixture();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        const string repeated = "我通常会后当天发纪要。";
        fixture.Transcripts.Add(new(first, "接口讨论", At(1),
        [Line(first, fixture.Self, repeated, 1), Line(first, fixture.Self, repeated, 2),
            Line(first, fixture.Other, "我通常先提交方案再排期。", 3), Line(first, fixture.Self, "李四通常先提交方案再排期。", 4)]));
        fixture.Transcripts.Add(new(second, "同一天补录", At(1).AddHours(2), [Line(second, fixture.Self, repeated, 2)]));
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Transcript);
        Assert.Empty((await fixture.Service.GetAsync()).Entries);

        fixture.Transcripts.Add(new(third, "诊断讨论", At(3), [Line(third, fixture.Self, "我习惯会后当天发纪要。", 3)]));
        var habit = Assert.Single((await fixture.Service.GetAsync()).Entries);
        Assert.Equal(ProfileSection.Habit, habit.Section);
        Assert.Equal(3, habit.Evidence.Select(proof => proof.MeetingId).Distinct().Count());
    }

    [Fact]
    public async Task ManualCorrectionsWinAndDeletedPlansStaySuppressedAcrossRefreshAndSourceChanges()
    {
        using var fixture = new Fixture();
        fixture.Schedules.Add(new("plan1", "完成网关项目", At(2), null, "日程计划"));
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Calendar | ProfileSources.Manual);
        await fixture.Service.AddManualAsync(fixture.Self, ProfileSection.Project, "本人确认网关项目仍在联调");
        var view = await fixture.Service.GetAsync();
        var plan = Assert.Single(view.Entries, entry => entry.Status == ProfileEntryStatus.Planned);
        Assert.Equal(ProfileSection.Schedule, plan.Section);
        Assert.Equal(ProfileEntryStatus.UserProvided, Assert.Single(view.Entries, entry => entry.Section == ProfileSection.Project).Status);

        await fixture.Service.EditAsync(fixture.Self, plan.Id, "核对网关进度的安排");
        plan = Assert.Single((await fixture.Reopen().GetAsync()).Entries, entry => entry.Section == ProfileSection.Schedule);
        Assert.Equal("核对网关进度的安排", plan.Text);
        Assert.Equal(ProfileEntryStatus.Planned, plan.Status);
        Assert.Contains(plan.Evidence, source => source.Type == ProfileEvidenceType.Manual);
        Assert.Contains(plan.Evidence, source => source.Type == ProfileEvidenceType.Calendar && source.TimeUtc == At(2));

        await fixture.Service.DeleteAsync(fixture.Self, plan.Id);
        fixture.Schedules[0] = fixture.Schedules[0] with { Title = "改期的同一场会议", StartsUtc = At(4) };
        Assert.DoesNotContain((await fixture.Reopen().GetAsync()).Entries, entry => entry.Section == ProfileSection.Schedule);
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.None);
        Assert.Empty((await fixture.Service.GetAsync()).Entries);
    }

    [Fact]
    public async Task RemovingTranscriptPermissionKeepsOnlyAnAuthorizedManualCorrectionAndItsTimestamp()
    {
        using var fixture = new Fixture();
        var meeting = Guid.NewGuid();
        fixture.Transcripts.Add(new(meeting, "诊断接口会议", At(1), [Line(meeting, fixture.Self, "我正在负责网关诊断项目。", 2)]));
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Transcript | ProfileSources.Manual);
        var inferred = Assert.Single((await fixture.Service.GetAsync()).Entries);
        await fixture.Service.EditAsync(fixture.Self, inferred.Id, "我已移交该项目");
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Manual);

        var manual = Assert.Single((await fixture.Reopen().GetAsync()).Entries);
        Assert.Equal("我已移交该项目", manual.Text);
        var proof = Assert.Single(manual.Evidence);
        Assert.Equal(ProfileEvidenceType.Manual, proof.Type);
        Assert.NotNull(proof.TimeUtc);
        Assert.Null(proof.MeetingId);

        await fixture.Service.DeleteAsync(fixture.Self, manual.Id);
        var source = fixture.Transcripts[0];
        fixture.Transcripts[0] = source with { Lines = [source.Lines[0] with { EditedText = "我在推进整车网关诊断项目。" }] };
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Transcript);
        Assert.Empty((await fixture.Service.GetAsync()).Entries);
    }

    [Fact]
    public async Task ImportReadsOnlyLocalAuthorizedOneOffEventsAndDeletionSurvivesReimport()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Paths.DataRoot, "plans.ics");
        await File.WriteAllTextAsync(path, """
            BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VEVENT
            UID:one
            DTSTART;TZID=Asia/Shanghai:20261121T093000
            SUMMARY:本地议题\, 一号
            DESCRIPTION:should not enter the profile
            END:VEVENT
            BEGIN:VEVENT
            UID:all-day
            DTSTART;VALUE=DATE:20261122
            SUMMARY:全天评审
            END:VEVENT
            BEGIN:VEVENT
            UID:recurring
            DTSTART:20261122T090000Z
            RRULE:FREQ=DAILY
            SUMMARY:不展开重复计划
            END:VEVENT
            END:VCALENDAR
            """);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ImportCalendarAsync(fixture.Self, path));
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Calendar);
        Assert.Equal((2, 1), await fixture.Service.ImportCalendarAsync(fixture.Self, path));
        var entries = (await fixture.Service.GetAsync()).Entries;
        var timed = Assert.Single(entries, entry => entry.Text == "本地议题, 一号");
        var fullDay = Assert.Single(entries, entry => entry.Text == "全天评审");
        Assert.Equal(new DateTimeOffset(2026, 11, 21, 1, 30, 0, TimeSpan.Zero), Assert.Single(timed.Evidence).TimeUtc);
        Assert.Equal(new DateOnly(2026, 11, 22), Assert.Single(fullDay.Evidence).AllDay);
        Assert.All(entries, entry => Assert.Equal(ProfileEntryStatus.Planned, entry.Status));
        await fixture.Service.DeleteAsync(fixture.Self, timed.Id);
        Assert.Equal((1, 2), await fixture.Reopen().ImportCalendarAsync(fixture.Self, path));
        Assert.Equal(fullDay.Id, Assert.Single((await fixture.Reopen().GetAsync()).Entries).Id);
    }

    [Fact]
    public async Task Minutes_focus_uses_only_the_current_profile_scope_and_never_reads_calendar()
    {
        using var fixture = new Fixture();
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Manual | ProfileSources.Calendar);
        var subject = "负责 QX87 项目的功能安全需求";
        await fixture.Service.AddManualAsync(fixture.Self, ProfileSection.Work, subject);

        var focus = await fixture.Service.GetMinutesFocusAsync();
        Assert.True(focus.MatchesWork("补充 qx87 的验证方案"));
        Assert.False(focus.MatchesWork("讨论 AQX87 或 QX871 的验证方案"));
        Assert.Equal((0, 0, 0), fixture.SourceReads);

        var entry = Assert.Single((await fixture.Service.GetAsync()).Entries);
        await fixture.Service.EditAsync(fixture.Self, entry.Id, "负责 PK43 平台");
        var edited = await fixture.Service.GetMinutesFocusAsync();
        Assert.False(edited.MatchesWork("QX87 会议"));
        Assert.True(edited.MatchesWork("PK43 接口评审"));

        fixture.Selected = fixture.Other;
        Assert.False((await fixture.Service.GetMinutesFocusAsync()).MatchesWork("PK43 接口评审"));
        fixture.Selected = fixture.Self;
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Calendar);
        Assert.False((await fixture.Service.GetMinutesFocusAsync()).MatchesWork("PK43 接口评审"));
    }

    [Fact]
    public async Task Personal_minutes_keep_confirmed_assignments_and_do_not_promote_the_colleagues_as_self()
    {
        using var fixture = new Fixture();
        var id = Guid.NewGuid();
        var selfLine = new MeetingLine("one", Guid.NewGuid(), 0, 0, 0, 1000, "张三", "Manual",
            "我周五前更新功能安全需求", true, "person:" + fixture.Self.ToString("N"));
        var otherLine = selfLine with { Id = "two", Speaker = "李四", SpeakerIdentity = "person:" + fixture.Other.ToString("N") };
        var guessedSelf = selfLine with { Id = "three", Identity = "Auto" };
        var selfAction = new MeetingActionEvidence("更新功能安全需求", "张三", null, null, null, "周五", null, "stated",
            "assigned", ["one"]) { OwnerIdentity = selfLine.SpeakerIdentity };
        var otherAction = selfAction with { Action = "核对接口规格", Owner = "张三", OwnerIdentity = otherLine.SpeakerIdentity, LineIds = ["two"] };
        var unproven = selfAction with { Action = "评审测试用例", LineIds = ["missing"] };
        var points = new[] { new EvidencePoint("1", "确认需求范围", ["one"]), new EvidencePoint("2", "选择备选接口", ["three"]) };
        var auxiliary = new MeetingAuxiliary("评审", "", points, []) { ActionEvidence = [selfAction, otherAction, unproven] };
        var source = new MeetingTranscript(id, "评审", At(18), null, null, "Asia/Shanghai", true, "", "current", [selfLine, otherLine, guessedSelf]);
        var version = new MinutesVersion(Guid.NewGuid(), id, At(18), "current", "config", "template", new("{}", "", "", auxiliary));
        var summary = new MeetingSummary(id, "评审", "评审", At(18), null, null, true, "", MinutesJobState.Completed,
            false, true, false, null, version.Id, null, null);
        var detail = new MeetingDetail(summary, source, version, [version], []);

        Assert.Empty((await fixture.Service.GetMinutesFocusAsync()).ForMeeting(detail));
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Minutes);
        Assert.Equal("我负责", Assert.Single((await fixture.Service.GetMinutesFocusAsync()).ForMeeting(detail)).Label);
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Transcript);
        Assert.Equal("我参与的讨论", Assert.Single((await fixture.Service.GetMinutesFocusAsync()).ForMeeting(detail)).Label);
        await fixture.Service.SaveSourcesAsync(fixture.Self, ProfileSources.Minutes | ProfileSources.Transcript);
        var focus = await fixture.Service.GetMinutesFocusAsync();
        Assert.Collection(focus.ForMeeting(detail),
            own => Assert.Equal(new("我负责", "更新功能安全需求", "one", "周五"), own),
            own => Assert.Equal(new("我参与的讨论", "确认需求范围", "one"), own));
        Assert.Empty(focus.ForMeeting(detail with { Source = source with { SpeakerExclusionVersion = "filtered" } }));
        Assert.Empty(focus.ForMeeting(detail with { Source = source with { InputVersion = "edited" } }));
        Assert.Equal((2, 2, 0), fixture.SourceReads);
    }

    private static DateTimeOffset At(int day) => new(2026, 11, day, 1, 0, 0, TimeSpan.Zero);
    private static Utterance Line(Guid meeting, Guid speaker, string text, int offset) => new(Guid.NewGuid(), meeting, Guid.NewGuid(), offset,
        text, null, "1", offset * 1000L, offset * 1000L + 500, offset * 1000L, offset * 1000L + 500,
        ManualPersonId: speaker, IdentitySource: IdentitySource.Manual);

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("MeetingAudioAgent-profile-tests-");
        private int minutesRead;
        private int transcriptRead;
        private int calendarRead;
        public Guid Self { get; } = Guid.NewGuid();
        public Guid Other { get; } = Guid.NewGuid();
        public Guid Selected { get; set; }
        public List<ProfileMinutes> Minutes { get; } = [];
        public List<ProfileTranscript> Transcripts { get; } = [];
        public List<ProfileCalendarEvent> Schedules { get; } = [];
        public (int, int, int) SourceReads => (minutesRead, transcriptRead, calendarRead);
        public Func<Task> OnReadMinutes { get; set; } = () => Task.CompletedTask;
        public AppPaths Paths => new(directory.FullName);
        public ProfileService Service { get; }

        internal Fixture() { Selected = Self; Service = Reopen(); }

        internal ProfileService Reopen() => new(Paths,
            _ => Task.FromResult<ProfileIdentity?>(new(Selected, Selected == Self ? "张三" : "李四", "Asia/Shanghai",
                new Dictionary<Guid, string> { [Self] = "张三", [Other] = "李四" })),
            async _ => { minutesRead++; await OnReadMinutes(); return Minutes; },
            (_, _) => { transcriptRead++; return Task.FromResult<IReadOnlyList<ProfileTranscript>>(Transcripts); },
            _ => { calendarRead++; return Schedules; });

        public void Dispose() => directory.Delete(recursive: true);
    }
}
