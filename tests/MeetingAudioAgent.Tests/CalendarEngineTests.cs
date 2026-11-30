using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Xml.Linq;
using MeetingAudioAgent.Core.Calendar;

namespace MeetingAudioAgent.Tests;

public sealed class CalendarEngineTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 25, 3, 0, 0, TimeSpan.Zero);
    private static readonly CalendarAccount Feishu = new(CalendarProvider.Feishu, "https://caldav.feishu.cn/feishu/", "user", "token");
    private static readonly CalendarAccount Ding = new(CalendarProvider.DingTalk, "https://calendar.dingtalk.com/dav/example/primary/", "user", "token", true);
    private static readonly CalendarAccount WeCom = new(CalendarProvider.WeCom, "https://caldav.wecom.work/calendar/123/", "user", "token", true);

    [Fact]
    public async Task Disabled_or_unconfigured_sync_does_not_contact_a_server()
    {
        using var fixture = new FakeCalDav();
        var prior = new CalendarSnapshot([], [new(CalendarProvider.DingTalk, Now)], []);
        Assert.Same(prior, await fixture.Engine.SyncAsync(new(false, Accounts: [Ding]), prior));
        Assert.Same(prior, await fixture.Engine.SyncAsync(new(true), prior));
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task Three_sources_only_make_requested_private_verified_busy_copies()
    {
        using var fixture = new FakeCalDav();
        fixture.Source(Feishu, "review", "原始会议标题");
        fixture.Source(Ding, "ding-original", "项目周会", "080000", "084500");
        fixture.Source(WeCom, "wecom-original", "交付核对", "090000", "094500");
        var config = new CalendarConfiguration(true, Accounts: [Feishu with { WriteBusy = true }, Ding, WeCom with { WriteBusy = false }]);
        var snapshot = await fixture.Engine.SyncAsync(config, CalendarSnapshot.Empty);
        Assert.Equal(3, snapshot.Events.Length);
        Assert.Equal(2, snapshot.Copies.Length);
        Assert.All(snapshot.Copies, copy => Assert.Equal(CalendarProvider.DingTalk, copy.Target));
        var review = Assert.Single(snapshot.Copies, copy => copy.Source == CalendarProvider.Feishu);
        Assert.False(review.ResourceUrl.EndsWith(".ics", StringComparison.Ordinal));
        var actual = fixture.Resources[new Uri(review.ResourceUrl).AbsoluteUri];
        Assert.Contains("SUMMARY:忙碌 · 飞书", actual);
        Assert.Contains("CLASS:PRIVATE", actual);
        Assert.DoesNotContain("原始会议标题", actual);
        Assert.DoesNotContain("ATTENDEE", actual);
        Assert.DoesNotContain(snapshot.Providers, status => status.Error is not null || status.WriteError is not null);

        var before = fixture.Requests.Count(request => request.Method == "PUT");
        var second = await fixture.Engine.SyncAsync(config, snapshot);
        Assert.Equal(3, second.Events.Length);
        Assert.Equal(2, second.Copies.Length);
        Assert.Equal(before, fixture.Requests.Count(request => request.Method == "PUT"));

        var namedConfig = config with { IncludeOriginalTitle = true };
        var named = await fixture.Engine.SyncAsync(namedConfig, second);
        Assert.Equal(2, named.Copies.Length);
        var namedCopy = Assert.Single(named.Copies, copy => copy.Source == CalendarProvider.Feishu);
        Assert.Equal(review.Uid, namedCopy.Uid);
        Assert.Equal(review.ResourceUrl, namedCopy.ResourceUrl);
        Assert.Contains("SUMMARY:原始会议标题\r\n", fixture.Resources[namedCopy.ResourceUrl]);

        fixture.Source(Feishu, "review", "改期", "070000", "073000");
        var moved = await fixture.Engine.SyncAsync(namedConfig, named);
        var movedCopy = Assert.Single(moved.Copies, copy => copy.Source == CalendarProvider.Feishu);
        Assert.Equal(review.Uid, movedCopy.Uid);
        Assert.Equal(new TimeSpan(7, 0, 0), movedCopy.Start.TimeOfDay);
        Assert.Contains(fixture.Requests, request => request.Method == "PUT" && request.Conditional == "\"v1\"");

        fixture.Resources.TryRemove(Url(Feishu, "review.ics"), out _);
        var cancelled = await fixture.Engine.SyncAsync(namedConfig, moved);
        Assert.DoesNotContain(cancelled.Copies, copy => copy.Source == CalendarProvider.Feishu);
        Assert.Contains(fixture.Requests, request => request.Method == "DELETE" && request.Conditional == "\"v1\"");
    }

    [Fact]
    public async Task DingTalk_retries_readback_after_accepted_put_without_creating_another_resource()
    {
        using var fixture = new FakeCalDav { DelayDingNewCopyReadback = true };
        fixture.Source(Feishu, "review", "项目评审");

        var snapshot = await fixture.Engine.SyncAsync(new(true, Accounts: [Feishu, Ding]), CalendarSnapshot.Empty);

        var copy = Assert.Single(snapshot.Copies);
        Assert.Equal(CalendarProvider.DingTalk, copy.Target);
        Assert.Single(fixture.Requests, request => request.Method == "PUT");
        Assert.True(fixture.Requests.Count(request => request.Method == "GET" && request.Uri.AbsoluteUri == copy.ResourceUrl) >= 3);
        Assert.DoesNotContain(snapshot.Providers, state => state.WriteError is not null);
    }

    [Fact]
    public async Task DingTalk_resource_404_keeps_other_originals_and_outgoing_occupancy()
    {
        using var fixture = new FakeCalDav();
        fixture.Source(Ding, "missing", "无法读取的一条钉钉日程");
        fixture.ReportMissingResources.Add(Url(Ding, "missing.ics"));
        fixture.Source(Ding, "readable", "采购团队评审", "080000", "083000");

        var snapshot = await fixture.Engine.SyncAsync(
            new(true, IncludeOriginalTitle: true, Accounts: [Ding with { WriteBusy = false }, WeCom]), CalendarSnapshot.Empty);

        Assert.Equal("readable", Assert.Single(snapshot.Events).Id);
        var copied = Assert.Single(snapshot.Copies);
        Assert.Equal(CalendarProvider.DingTalk, copied.Source);
        Assert.Equal(CalendarProvider.WeCom, copied.Target);
        Assert.Equal("采购团队评审", copied.Title);
        Assert.Contains("SUMMARY:采购团队评审\r\n", fixture.Resources[copied.ResourceUrl]);
        Assert.NotNull(Assert.Single(snapshot.Providers, state => state.Provider == CalendarProvider.DingTalk).Error);
    }

    [Fact]
    public async Task WeCom_resource_404_preserves_uncertain_copies_and_syncs_other_confirmed_originals()
    {
        using var fixture = new FakeCalDav();
        fixture.Source(WeCom, "old", "企微日程");
        var config = new CalendarConfiguration(true, Accounts: [Feishu, Ding, WeCom with { WriteBusy = false }]);
        var initial = await fixture.Engine.SyncAsync(config, CalendarSnapshot.Empty);
        var oldCopy = Assert.Single(initial.Copies);
        fixture.MissingResource = Url(WeCom, "old.ics");
        fixture.Source(WeCom, "surviving", "企微另一条正常日程", "073000", "080000");
        fixture.Source(Feishu, "new", "新飞书日程", "080000", "084500");
        var cachedOnly = new CalendarEvent(CalendarProvider.WeCom, "cache-only", "未重新读到的旧日程", Now.AddHours(7), Now.AddHours(8));
        var updated = await fixture.Engine.SyncAsync(config, initial with { Events = [.. initial.Events, cachedOnly] });
        Assert.Contains(initial.Events[0], updated.Events);
        Assert.Contains(oldCopy, updated.Copies);
        Assert.Contains(updated.Copies, copy => copy.Source == CalendarProvider.Feishu);
        Assert.Contains(updated.Events, item => item.Title == "企微另一条正常日程");
        Assert.Contains(updated.Copies, copy => copy.Source == CalendarProvider.WeCom && copy.Target == CalendarProvider.DingTalk &&
            copy.SourceId.EndsWith("surviving", StringComparison.Ordinal));
        Assert.DoesNotContain(updated.Copies, copy => copy.SourceId == CalendarSyncEngine.GetSourceId(cachedOnly));
        Assert.DoesNotContain(fixture.Requests, request => request.Method == "DELETE");
        Assert.Equal(3, fixture.Requests.Count(request => request.Method == "REPORT" && request.Uri.Host == new Uri(WeCom.CalendarUrl).Host));
        Assert.Single(fixture.Requests, request => request.Method == "GET" && request.Uri.AbsoluteUri == Url(WeCom, "surviving.ics"));
        var state = Assert.Single(updated.Providers, state => state.Provider == CalendarProvider.WeCom);
        Assert.NotNull(state.Error);
        Assert.Null(state.WriteWindowReadAt);
    }

    [Fact]
    public async Task WeCom_resource_404_rechecks_standalone_originals_omitted_by_the_narrow_report()
    {
        using var fixture = new FakeCalDav();
        fixture.Source(WeCom, "missing", "日程资源已失效");
        fixture.MissingResource = Url(WeCom, "missing.ics");
        fixture.Source(WeCom, "still-readable", "仍可单独读取的会议", "073000", "080000");
        fixture.Source(WeCom, "disappeared", "重新确认时已经失效的会议", "090000", "093000");
        var readable = Url(WeCom, "still-readable.ics");
        var disappeared = Url(WeCom, "disappeared.ics");
        fixture.NarrowExcluded.UnionWith([readable, disappeared]);
        fixture.GetFailureStatus = (url, attempt) => url == disappeared && attempt > 1 ? HttpStatusCode.NotFound : null;

        var snapshot = await fixture.Engine.SyncAsync(new(true, IncludeOriginalTitle: true,
            Accounts: [Ding, WeCom with { WriteBusy = false }]), CalendarSnapshot.Empty);

        Assert.Contains(snapshot.Events, item => item.Id == "still-readable");
        Assert.Contains(snapshot.Events, item => item.Id == "disappeared");
        var copy = Assert.Single(snapshot.Copies);
        Assert.Equal(CalendarProvider.WeCom, copy.Source);
        Assert.Equal(CalendarProvider.DingTalk, copy.Target);
        Assert.Equal("仍可单独读取的会议", copy.Title);
        Assert.Contains("SUMMARY:仍可单独读取的会议\r\n", fixture.Resources[copy.ResourceUrl]);
        Assert.Equal(2, fixture.Requests.Count(request => request.Method == "GET" && request.Uri.AbsoluteUri == readable));
        Assert.Equal(2, fixture.Requests.Count(request => request.Method == "GET" && request.Uri.AbsoluteUri == disappeared));
    }

    [Fact]
    public async Task WeCom_resource_404_followed_by_forbidden_is_not_safe_for_occupancy()
    {
        using var fixture = new FakeCalDav();
        fixture.Source(WeCom, "unstable", "权限结果不确定的日程");
        fixture.Source(WeCom, "readable", "另一条可读日程", "073000", "080000");
        var unstable = Url(WeCom, "unstable.ics");
        fixture.GetFailureStatus = (url, attempt) => url != unstable ? null :
            attempt % 2 == 1 ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden;

        var snapshot = await fixture.Engine.SyncAsync(new(true, Accounts: [Ding, WeCom with { WriteBusy = false }]), CalendarSnapshot.Empty);

        Assert.Equal("readable", Assert.Single(snapshot.Events).Id);
        Assert.NotNull(Assert.Single(snapshot.Providers, state => state.Provider == CalendarProvider.WeCom).Error);
        Assert.Empty(snapshot.Copies);
        Assert.Equal(4, fixture.Requests.Count(request => request.Method == "GET" && request.Uri.AbsoluteUri == unstable));
        Assert.DoesNotContain(fixture.Requests, request => request.Method == "PUT");
    }

    [Theory]
    [InlineData(CalendarProvider.DingTalk)]
    [InlineData(CalendarProvider.WeCom)]
    public async Task Target_resource_404_allows_verified_writes_and_preserves_uncertain_copies(CalendarProvider provider)
    {
        using var fixture = new FakeCalDav();
        var target = provider == CalendarProvider.DingTalk ? Ding : WeCom;
        var config = new CalendarConfiguration(true, IncludeOriginalTitle: true, Accounts: [Feishu, target]);
        fixture.Source(Feishu, "owned", "首次会议名称");
        fixture.Source(Feishu, "cancelled", "上次同步的日程", "070000", "073000");
        var initial = await fixture.Engine.SyncAsync(config, CalendarSnapshot.Empty);
        var owned = Assert.Single(initial.Copies, copy => copy.SourceId.EndsWith("owned", StringComparison.Ordinal));
        var cancelled = Assert.Single(initial.Copies, copy => copy.SourceId.EndsWith("cancelled", StringComparison.Ordinal));

        fixture.Source(Feishu, "owned", "更新后的会议名称");
        fixture.Source(Feishu, "incoming", "新会议占位", "080000", "083000");
        fixture.Source(Feishu, "blocked", "尚无法核实的会议", "100000", "103000");
        fixture.Source(Feishu, "same-invitation", "目标已有这场会", "090000", "093000");
        fixture.Source(target, "same-invitation", "目标已有这场会", "090000", "093000");
        fixture.Resources.TryRemove(Url(Feishu, "cancelled.ics"), out _);
        fixture.Source(target, "missing", "目标列表中返回 404 的日程", "100000", "103000");
        var missing = Url(target, "missing.ics");
        var ownInvitation = Url(target, "same-invitation.ics");
        if (provider == CalendarProvider.DingTalk) fixture.ReportMissingResources.Add(missing);
        else fixture.MissingResource = missing;
        fixture.IncludeInCalendarQuery = (url, start, end) => url != owned.ResourceUrl &&
            (url != missing || start < Now.AddHours(7.5) && end > Now.AddHours(7)) &&
            (url != ownInvitation || end - start < TimeSpan.FromDays(1));
        var earlierRequests = fixture.Requests.Count;

        var snapshot = await fixture.Engine.SyncAsync(config, initial);

        var updated = Assert.Single(snapshot.Copies, copy => copy.SourceId == owned.SourceId);
        Assert.Equal(owned.ResourceUrl, updated.ResourceUrl);
        Assert.Equal(owned.Uid, updated.Uid);
        Assert.Equal("更新后的会议名称", updated.Title);
        Assert.Contains("SUMMARY:更新后的会议名称\r\n", fixture.Resources[updated.ResourceUrl]);
        var incoming = Assert.Single(snapshot.Copies, copy => copy.SourceId.EndsWith("incoming", StringComparison.Ordinal));
        Assert.Equal(provider, incoming.Target);
        Assert.Contains("SUMMARY:新会议占位\r\n", fixture.Resources[incoming.ResourceUrl]);
        Assert.Contains(cancelled, snapshot.Copies);
        Assert.Contains(cancelled.ResourceUrl, fixture.Resources.Keys);
        Assert.DoesNotContain(snapshot.Copies, copy => copy.SourceId.EndsWith("blocked", StringComparison.Ordinal) ||
            copy.SourceId.EndsWith("same-invitation", StringComparison.Ordinal));
        Assert.True(fixture.Resources.ContainsKey(ownInvitation));
        var requests = fixture.Requests.Skip(earlierRequests);
        Assert.Equal(2, requests.Count(request => request.Method == "PUT"));
        Assert.Contains(requests, request => request.Method == "GET" && request.Uri.AbsoluteUri == owned.ResourceUrl);
        Assert.DoesNotContain(requests, request => request.Method == "DELETE");
        Assert.NotNull(Assert.Single(snapshot.Providers, state => state.Provider == provider).Error);
    }

    [Fact]
    public async Task Successful_WeCom_busy_window_can_drive_both_directions_despite_historical_404()
    {
        using var fixture = new FakeCalDav();
        fixture.Source(WeCom, "expired", "历史失效日程", date: "20261124");
        fixture.MissingResource = Url(WeCom, "expired.ics");
        fixture.NarrowExcluded.Add(fixture.MissingResource);
        fixture.Source(WeCom, "older-readable", "仍正常的历史日程", date: "20261124");
        fixture.NarrowExcluded.Add(Url(WeCom, "older-readable.ics"));
        fixture.Source(WeCom, "office", "部门计划会", "120000", "123000");
        fixture.Source(Feishu, "review", "项目评审");
        var stale = new CalendarEvent(CalendarProvider.WeCom, "stale", "缓存已失效的日程", Now.AddHours(2), Now.AddHours(3));
        var last = Now.AddDays(-1);
        var prior = new CalendarSnapshot([stale], [new(CalendarProvider.WeCom, last)], []);

        var snapshot = await fixture.Engine.SyncAsync(new(true, Accounts: [Feishu, Ding, WeCom]), prior);

        Assert.Contains(snapshot.Events, item => item.Id == "office");
        Assert.Contains(snapshot.Events, item => item.Id == "older-readable");
        Assert.DoesNotContain(snapshot.Events, item => item.Id == "stale");
        Assert.Contains(snapshot.Copies, item => item.Source == CalendarProvider.WeCom && item.Target == CalendarProvider.DingTalk);
        Assert.Contains(snapshot.Copies, item => item.Source == CalendarProvider.Feishu && item.Target == CalendarProvider.WeCom);
        var state = Assert.Single(snapshot.Providers, item => item.Provider == CalendarProvider.WeCom);
        Assert.Equal(last, state.LastSuccess);
        Assert.Equal(Now, state.WriteWindowReadAt);
        Assert.NotNull(state.Error);
        Assert.Null(state.WriteError);
        Assert.Single(fixture.Requests, request => request.Method == "GET" && request.Uri.AbsoluteUri == Url(WeCom, "office.ics"));
        Assert.Equal(2, fixture.Requests.Count(request => request.Method == "GET" && request.Uri.AbsoluteUri == fixture.MissingResource));
    }

    [Fact]
    public async Task Inconsistent_WeCom_busy_window_preserves_and_syncs_verified_originals_without_using_absence()
    {
        using var fixture = new FakeCalDav();
        var config = new CalendarConfiguration(true, IncludeOriginalTitle: true, Accounts: [Feishu, Ding, WeCom]);
        fixture.Source(WeCom, "prior", "上次已同步的会议");
        var initial = await fixture.Engine.SyncAsync(config, CalendarSnapshot.Empty);
        var priorCopy = Assert.Single(initial.Copies);

        fixture.Resources.TryRemove(Url(WeCom, "prior.ics"), out _);
        fixture.Source(WeCom, "historical", "无法读取的历史日程", date: "20261124");
        fixture.MissingResource = Url(WeCom, "historical.ics");
        fixture.Source(WeCom, "morning", "上午会议", "110000", "120000");
        fixture.Source(WeCom, "afternoon", "下午会议", "133000", "143000");
        var morningResource = Url(WeCom, "morning.ics");
        fixture.Resources[morningResource] = fixture.Resources[morningResource].Replace(
            "END:VEVENT", "RRULE:FREQ=WEEKLY;COUNT=2\r\nEND:VEVENT", StringComparison.Ordinal);
        fixture.NarrowExcluded.UnionWith([fixture.MissingResource, morningResource, Url(WeCom, "afternoon.ics")]);
        fixture.Source(Feishu, "review", "来自飞书的会议");
        var firstRequest = fixture.Requests.Count;

        var snapshot = await fixture.Engine.SyncAsync(config, initial);

        Assert.Contains(snapshot.Events, item => item.Id == "morning" && item.Start == Now.AddHours(8) && item.RecurrenceId is not null);
        Assert.Contains(snapshot.Events, item => item.Id == "afternoon");
        Assert.DoesNotContain(snapshot.Copies, copy => copy.Title == "上午会议");
        Assert.Contains(snapshot.Copies, copy => copy.Target == CalendarProvider.DingTalk && copy.Title == "下午会议");
        Assert.Contains(priorCopy, snapshot.Copies);
        Assert.DoesNotContain(fixture.Requests.Skip(firstRequest), request => request.Method == "DELETE");
        Assert.DoesNotContain(fixture.Requests.Skip(firstRequest), request =>
            request.Method == "PUT" && request.Uri.Host == new Uri(WeCom.CalendarUrl).Host);
        var state = Assert.Single(snapshot.Providers, item => item.Provider == CalendarProvider.WeCom);
        Assert.NotNull(state.Error);
        Assert.Null(state.WriteWindowReadAt);
    }

    [Fact]
    public async Task WeCom_narrow_cancellation_exception_does_not_hide_other_occurrences()
    {
        using var fixture = new FakeCalDav();
        var config = new CalendarConfiguration(true, Accounts: [Ding, WeCom]);
        fixture.Source(WeCom, "weekly", "每周例会", "110000", "120000");
        var seriesResource = Url(WeCom, "weekly.ics");
        fixture.Resources[seriesResource] = fixture.Resources[seriesResource].Replace(
            "END:VEVENT", "RRULE:FREQ=WEEKLY;COUNT=2\r\nEND:VEVENT", StringComparison.Ordinal);
        var initial = await fixture.Engine.SyncAsync(config, CalendarSnapshot.Empty);
        var todayCopy = Assert.Single(initial.Copies, item => item.Start == Now.AddHours(8));

        fixture.Source(WeCom, "historical", "无法读取的历史日程", date: "20261124");
        fixture.MissingResource = Url(WeCom, "historical.ics");
        fixture.NarrowExcluded.UnionWith([seriesResource, fixture.MissingResource]);
        fixture.Resources[Url(WeCom, "weekly-exception.ics")] =
            "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:weekly\r\nRECURRENCE-ID:20261202T110000Z\r\nSTATUS:CANCELLED\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

        var snapshot = await fixture.Engine.SyncAsync(config, initial);

        Assert.Contains(snapshot.Events, item => item.Id == "weekly" && item.Start == Now.AddHours(8));
        Assert.DoesNotContain(snapshot.Events, item => item.Id == "weekly" && item.Start == Now.AddDays(7).AddHours(8));
        Assert.Contains(todayCopy, snapshot.Copies);
        Assert.Null(Assert.Single(snapshot.Providers, item => item.Provider == CalendarProvider.WeCom).WriteWindowReadAt);
    }

    [Theory]
    [InlineData("W/\"v1\"", "W/\"v1\"", "\"v1\"", 2)]
    [InlineData("\"v2\"", "\"v2\"", "\"v1\"", 2)]
    [InlineData("\"v1\"", "\"v2\"", "\"v2\"", 2)]
    [InlineData("", "", "\"v1\"", 2)]
    public async Task WeCom_never_reuses_unconfirmed_validators(string firstReportTag, string laterReportTag, string laterGetTag, int expectedGets)
    {
        using var fixture = new FakeCalDav();
        fixture.Source(WeCom, "older-missing", "历史失效日程", date: "20261124");
        fixture.MissingResource = Url(WeCom, "older-missing.ics");
        fixture.NarrowExcluded.Add(fixture.MissingResource);
        fixture.Source(WeCom, "office", "部门计划会");
        var url = Url(WeCom, "office.ics");
        fixture.ReportEntityTag = (key, round) => key != url ? "\"v1\"" : round == 1 ? firstReportTag : laterReportTag;
        fixture.GetEntityTag = (key, round) => key == url && round > 1 ? laterGetTag : "\"v1\"";

        var snapshot = await fixture.Engine.SyncAsync(new(true, Accounts: [Ding, WeCom]), CalendarSnapshot.Empty);

        Assert.Equal(expectedGets, fixture.Requests.Count(request => request.Method == "GET" && request.Uri.AbsoluteUri == url));
        Assert.Equal(Now, Assert.Single(snapshot.Providers, state => state.Provider == CalendarProvider.WeCom).WriteWindowReadAt);
        Assert.Contains(snapshot.Copies, copy => copy.Source == CalendarProvider.WeCom && copy.Target == CalendarProvider.DingTalk);
    }

    [Fact]
    public async Task WeCom_retries_only_the_unread_resource_and_completes_if_it_recovers()
    {
        var transient = Url(WeCom, "transient.ics");
        using var fixture = new FakeCalDav { TransientMissingResource = transient };
        fixture.ReportEntityTag = (_, _) => "";
        fixture.Source(WeCom, "transient", "第二次可读");
        fixture.Source(WeCom, "healthy", "第一次已读取");

        var snapshot = await fixture.Engine.SyncAsync(new(true, Accounts: [WeCom with { WriteBusy = false }]), CalendarSnapshot.Empty);

        Assert.Equal(2, snapshot.Events.Length);
        var state = Assert.Single(snapshot.Providers);
        Assert.Equal(Now, state.LastSuccess);
        Assert.Null(state.Error);
        Assert.Single(fixture.Requests, request => request.Method == "REPORT");
        Assert.Single(fixture.Requests, request => request.Method == "GET" && request.Uri.AbsoluteUri == Url(WeCom, "healthy.ics"));
        Assert.Equal(2, fixture.Requests.Count(request => request.Method == "GET" && request.Uri.AbsoluteUri == transient));
    }

    [Fact]
    public async Task WeCom_busy_window_can_recover_after_wide_timeout()
    {
        using var fixture = new FakeCalDav { TimeoutWideWeCom = true };
        fixture.Source(WeCom, "office", "部门计划会");
        var snapshot = await fixture.Engine.SyncAsync(new(true, Accounts: [Ding, WeCom]), CalendarSnapshot.Empty);

        var state = Assert.Single(snapshot.Providers, item => item.Provider == CalendarProvider.WeCom);
        Assert.Contains("超时", state.Error);
        Assert.Equal(Now, state.WriteWindowReadAt);
        Assert.Contains(snapshot.Copies, item => item.Source == CalendarProvider.WeCom && item.Target == CalendarProvider.DingTalk);
    }

    [Fact]
    public async Task Even_a_complete_wide_read_does_not_delete_old_copies_outside_busy_window()
    {
        using var fixture = new FakeCalDav { UtcNow = Now.AddDays(-2) };
        fixture.Source(Feishu, "older", "旧会议", date: "20261123");
        fixture.Source(Feishu, "current", "今天会议");
        var config = new CalendarConfiguration(true, Accounts: [Feishu, Ding]);
        var initial = await fixture.Engine.SyncAsync(config, CalendarSnapshot.Empty);
        var old = Assert.Single(initial.Copies, item => item.SourceId.EndsWith("older", StringComparison.Ordinal));
        var current = Assert.Single(initial.Copies, item => item.SourceId.EndsWith("current", StringComparison.Ordinal));
        fixture.UtcNow = Now;
        fixture.Resources.TryRemove(Url(Feishu, "older.ics"), out _);
        fixture.Resources.TryRemove(Url(Feishu, "current.ics"), out _);

        var updated = await fixture.Engine.SyncAsync(config, initial);

        Assert.Contains(old, updated.Copies);
        Assert.DoesNotContain(current, updated.Copies);
        Assert.Contains(old.ResourceUrl, fixture.Resources.Keys);
        Assert.DoesNotContain(current.ResourceUrl, fixture.Resources.Keys);
    }

    [Fact]
    public async Task WeCom_calendar_gets_use_bounded_concurrency()
    {
        using var fixture = new FakeCalDav { DelayWeComGets = true };
        for (var i = 0; i < 12; i++) fixture.Source(WeCom, $"entry{i}", $"会议 {i}");

        var snapshot = await fixture.Engine.SyncAsync(new(true, Accounts: [WeCom with { WriteBusy = false }]), CalendarSnapshot.Empty);

        Assert.Equal(12, snapshot.Events.Length);
        Assert.InRange(fixture.WeComPeak, 2, 4);
    }

    [Fact]
    public async Task Malformed_WeCom_resource_does_not_hide_other_readable_events()
    {
        using var fixture = new FakeCalDav();
        fixture.Source(WeCom, "surviving", "企微另一条正常日程");
        fixture.Resources[Url(WeCom, "invalid.ics")] = "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:incomplete\r\n";

        var snapshot = await fixture.Engine.SyncAsync(new(true, Accounts: [Ding, WeCom]), CalendarSnapshot.Empty);

        Assert.Equal("surviving", Assert.Single(snapshot.Events).Id);
        var status = Assert.Single(snapshot.Providers, item => item.Provider == CalendarProvider.WeCom);
        Assert.NotNull(status.Error);
        Assert.Null(status.LastSuccess);
        Assert.Empty(snapshot.Copies);
    }

    [Fact]
    public async Task Shared_invitation_reuses_existing_copy_but_title_alone_does_not_merge_sources()
    {
        using var fixture = new FakeCalDav();
        fixture.Source(WeCom, "shared-invitation", "同一邀请");
        var config = new CalendarConfiguration(true, Accounts: [Feishu, Ding, WeCom with { WriteBusy = false }]);
        var initial = await fixture.Engine.SyncAsync(config, CalendarSnapshot.Empty);
        var wecomCopy = Assert.Single(initial.Copies);

        fixture.Source(Feishu, "shared-invitation", "飞书版本的标题");
        fixture.Source(Feishu, "distinct-meeting", "同一邀请");
        var updated = await fixture.Engine.SyncAsync(config, initial);
        Assert.Equal(3, updated.Events.Length);
        Assert.Equal(2, updated.Copies.Length);
        Assert.Contains(wecomCopy, updated.Copies);
        Assert.DoesNotContain(updated.Copies, copy => copy.Source == CalendarProvider.Feishu &&
            copy.SourceId.Contains("shared-invitation", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Report_cannot_redirect_credentials_to_another_origin_or_calendar()
    {
        using var fixture = new FakeCalDav { ForeignHref = "https://example.invalid/foreign/event.ics" };
        var snapshot = await fixture.Engine.SyncAsync(new(true, Accounts: [Ding]), CalendarSnapshot.Empty);
        Assert.NotNull(Assert.Single(snapshot.Providers).Error);
        Assert.Equal(new Uri(Ding.CalendarUrl).Host, Assert.Single(fixture.Requests).Uri.Host);
    }

    [Fact]
    public async Task Recurrence_keeps_identity_across_exceptions_and_honors_dates_while_copying()
    {
        using var fixture = new FakeCalDav();
        fixture.Resources[Url(Feishu, "series.ics")] = """
            BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VEVENT
            UID:series
            DTSTART;VALUE=DATE:20261125
            DTEND;VALUE=DATE:20261126
            RRULE:FREQ=DAILY;COUNT=4
            EXDATE;VALUE=DATE:20261126
            SUMMARY:全天安排
            END:VEVENT
            BEGIN:VEVENT
            UID:series
            RECURRENCE-ID;VALUE=DATE:20261127
            DTSTART;VALUE=DATE:20261129
            DTEND;VALUE=DATE:20261130
            SUMMARY:改期
            END:VEVENT
            END:VCALENDAR
            """;
        var snapshot = await fixture.Engine.SyncAsync(new(true, Accounts: [Feishu, WeCom]), CalendarSnapshot.Empty);
        Assert.Equal([25, 28, 29], snapshot.Events.Select(item => item.Start.Day).ToArray());
        var moved = Assert.Single(snapshot.Events, item => item.Title == "改期");
        Assert.Equal("20261127", moved.RecurrenceId);
        Assert.True(moved.AllDay);
        var copy = Assert.Single(snapshot.Copies, item => item.SourceId == CalendarSyncEngine.GetSourceId(moved));
        Assert.Contains("DTSTART;VALUE=DATE:20261129", fixture.Resources[copy.ResourceUrl]);
        Assert.Contains("DTEND;VALUE=DATE:20261130", fixture.Resources[copy.ResourceUrl]);
    }

    private static string Url(CalendarAccount account, string resource) => new Uri(new Uri(account.CalendarUrl), resource).AbsoluteUri;

    private sealed class FakeCalDav : HttpMessageHandler
    {
        internal readonly ConcurrentDictionary<string, string> Resources = new();
        internal readonly ConcurrentQueue<(string Method, Uri Uri, string? Conditional)> Requests = new();
        internal string? MissingResource { get; set; }
        internal string? TransientMissingResource { get; init; }
        internal string? ForeignHref { get; init; }
        internal bool TimeoutWideWeCom { get; init; }
        internal bool DelayWeComGets { get; init; }
        internal bool DelayDingNewCopyReadback { get; init; }
        internal Func<string, int, string>? ReportEntityTag { get; set; }
        internal Func<string, int, string>? GetEntityTag { get; set; }
        internal Func<string, int, HttpStatusCode?>? GetFailureStatus { get; set; }
        internal Func<string, DateTimeOffset, DateTimeOffset, bool>? IncludeInCalendarQuery { get; set; }
        internal DateTimeOffset UtcNow { get; set; } = Now;
        internal readonly HashSet<string> NarrowExcluded = new(StringComparer.Ordinal);
        internal readonly HashSet<string> ReportMissingResources = new(StringComparer.Ordinal);
        internal int WeComPeak => weComPeak;
        internal CalendarSyncEngine Engine { get; }
        private readonly HttpClient http;
        private static readonly XNamespace Dav = "DAV:";
        private static readonly XNamespace CalDav = "urn:ietf:params:xml:ns:caldav";
        private int weComInFlight;
        private int weComPeak;
        private int weComReports;
        private int seenTransientResource;
        private readonly object countGate = new();
        private readonly ConcurrentDictionary<string, byte> delayedDingCopies = new();
        private readonly ConcurrentDictionary<string, int> getAttempts = new(StringComparer.Ordinal);

        internal FakeCalDav()
        {
            http = new HttpClient(this, disposeHandler: false);
            Engine = new CalendarSyncEngine(http, new FixedTime(() => UtcNow));
        }

        internal void Source(CalendarAccount account, string uid, string title, string start = "060000", string end = "063000",
            string date = "20261125") => Resources[Url(account, uid + ".ics")] =
            $"BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:{uid}\r\nDTSTART:{date}T{start}Z\r\nDTEND:{date}T{end}Z\r\nSUMMARY:{title}\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Requests.Enqueue((request.Method.Method, uri, request.Headers.IfMatch.FirstOrDefault()?.Tag));
            var path = uri.AbsoluteUri;
            switch (request.Method.Method)
            {
                case "REPORT":
                    var round = uri.Host == "caldav.wecom.work" ? Interlocked.Increment(ref weComReports) : 0;
                    var body = await request.Content!.ReadAsStringAsync(ct);
                    Assert.Contains("xmlns:D=\"DAV:\"", body);
                    Assert.Contains("xmlns:C=\"urn:ietf:params:xml:ns:caldav\"", body);
                    Assert.Contains("<D:getetag", body);
                    Assert.Contains("<C:calendar-", body);
                    var xml = XElement.Parse(body);
                    var range = xml.Descendants(CalDav + "time-range").SingleOrDefault();
                    var narrow = (string?)range?.Attribute("start") == "20261125T010000Z";
                    if (TimeoutWideWeCom && !narrow && uri.Host == "caldav.wecom.work") throw new TaskCanceledException("Simulated HTTP timeout");
                    var keys = xml.Name == CalDav + "calendar-multiget"
                        ? xml.Elements(Dav + "href").Select(href => new Uri(uri, href.Value).AbsoluteUri)
                        : ForeignHref is not null ? [ForeignHref] : Resources.Keys.Where(key => key.StartsWith(path, StringComparison.Ordinal) &&
                            (!narrow || !NarrowExcluded.Contains(key)));
                    if (range is not null && IncludeInCalendarQuery is { } include)
                    {
                        var start = ParseReportTime((string)range.Attribute("start")!);
                        var end = ParseReportTime((string)range.Attribute("end")!);
                        keys = keys.Where(key => include(key, start, end));
                    }
                    var entries = keys.Select(key => new XElement(Dav + "response", new XElement(Dav + "href", key),
                        ReportMissingResources.Contains(key)
                            ? new XElement(Dav + "status", "HTTP/1.1 404 Not Found")
                            : new XElement(Dav + "propstat", new XElement(Dav + "prop", new XElement(Dav + "getetag", ReportEntityTag?.Invoke(key, round) ?? "\"v1\""),
                                xml.Descendants(CalDav + "calendar-data").Any() && Resources.TryGetValue(key, out var data)
                                    ? new XElement(CalDav + "calendar-data", data) : null), new XElement(Dav + "status", "HTTP/1.1 200 OK"))));
                    return Response(HttpStatusCode.MultiStatus, new XElement(Dav + "multistatus", entries).ToString(), "application/xml");
                case "GET":
                    if (DelayWeComGets && uri.Host == "caldav.wecom.work")
                    {
                        lock (countGate) weComPeak = Math.Max(weComPeak, ++weComInFlight);
                        try { await Task.Delay(50, ct); }
                        finally { lock (countGate) weComInFlight--; }
                    }
                    if (GetFailureStatus is { } failure &&
                        failure(path, getAttempts.AddOrUpdate(path, 1, static (_, attempts) => attempts + 1)) is { } statusCode)
                        return Response(statusCode);
                    if (path == MissingResource || ReportMissingResources.Contains(path) ||
                        (path == TransientMissingResource && Interlocked.Exchange(ref seenTransientResource, 1) == 0) ||
                        delayedDingCopies.TryRemove(path, out _) || !Resources.TryGetValue(path, out var text))
                        return Response(HttpStatusCode.NotFound);
                    var downloaded = Response(HttpStatusCode.OK, text);
                    if (GetEntityTag is not null) downloaded.Headers.ETag = new(GetEntityTag(path, Volatile.Read(ref weComReports)));
                    return downloaded;
                case "PUT":
                    var canonical = uri.Host == "calendar.dingtalk.com" && path.EndsWith(".ics", StringComparison.Ordinal)
                        ? path[..^4] : path;
                    var status = Resources.ContainsKey(canonical) ? HttpStatusCode.NoContent : HttpStatusCode.Created;
                    Resources[canonical] = await request.Content!.ReadAsStringAsync(ct);
                    if (DelayDingNewCopyReadback && uri.Host == "calendar.dingtalk.com" && status == HttpStatusCode.Created)
                        delayedDingCopies.TryAdd(canonical, 1);
                    return Response(status);
                case "DELETE":
                    return Response(Resources.TryRemove(path, out _) ? HttpStatusCode.NoContent : HttpStatusCode.NotFound);
                default: throw new InvalidOperationException(request.Method.Method);
            }
        }

        private static DateTimeOffset ParseReportTime(string value) => DateTimeOffset.ParseExact(value, "yyyyMMdd'T'HHmmss'Z'",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

        private static HttpResponseMessage Response(HttpStatusCode status, string text = "", string type = "text/calendar")
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, type) };
            response.Headers.ETag = new("\"v1\"");
            return response;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) http.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class FixedTime(Func<DateTimeOffset> now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now();
    }
}
