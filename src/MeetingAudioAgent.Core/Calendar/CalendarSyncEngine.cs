using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace MeetingAudioAgent.Core.Calendar;

public sealed class CalendarSyncEngine(HttpClient client, TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    public static string GetSourceId(CalendarEvent item) => item.RecurrenceId is { } recurrence
        ? $"{item.Id.Length}:{item.Id}{recurrence}" : $"{item.Id.Length}:{item.Id}";

    public async Task<CalendarSnapshot> SyncAsync(CalendarConfiguration config, CalendarSnapshot previous, CancellationToken ct = default)
    {
        var accounts = config.Accounts?.Where(account => !string.IsNullOrWhiteSpace(account.CalendarUrl) &&
            !string.IsNullOrWhiteSpace(account.UserName) && !string.IsNullOrWhiteSpace(account.Password))
            .DistinctBy(account => account.Provider).ToArray() ?? [];
        if (!config.Enabled || accounts.Length == 0) return previous;

        var now = time.GetUtcNow();
        var windowStart = now.AddDays(-14);
        var windowEnd = now.AddDays(45);
        var hasWriter = accounts.Any(account => account.WriteBusy && account.Provider is CalendarProvider.DingTalk or CalendarProvider.WeCom);
        var reads = await Task.WhenAll(accounts.Select(account => ReadAsync(account, previous, now, windowStart, windowEnd,
            hasWriter && account.Provider == CalendarProvider.WeCom, ct))).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var events = reads.SelectMany(result => result.Events).OrderBy(item => item.Start).ThenBy(item => item.Provider).ToArray();
        var copies = previous.Copies.DistinctBy(CopyKey).Where(copy => copy.End >= windowStart).ToDictionary(CopyKey);
        var updated = reads.ToDictionary(result => result.Account.Provider, result => result.State);

        var writable = reads.Where(result => result.Authority is { CanCheckTarget: true } && result.Account.WriteBusy &&
            result.Account.Provider is CalendarProvider.DingTalk or CalendarProvider.WeCom).ToArray();
        foreach (var target in writable)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            try
            {
                var error = await SyncTargetAsync(target, reads, copies, config.IncludeOriginalTitle, now, deadline.Token).ConfigureAwait(false);
                if (error is not null) updated[target.Account.Provider] = target.State with { WriteError = error };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                updated[target.Account.Provider] = target.State with { WriteError = "更新占位超时，下次会继续同步。" };
            }
        }
        ct.ThrowIfCancellationRequested();
        return new(events, accounts.Select(account => updated[account.Provider]).ToArray(), copies.Values.ToArray());
    }

    private async Task<ReadResult> ReadAsync(CalendarAccount account, CalendarSnapshot previous, DateTimeOffset now,
        DateTimeOffset start, DateTimeOffset end, bool allowNarrowRead, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(55));
        var old = previous.Events.Where(item => item.Provider == account.Provider).ToArray();
        var lastSuccess = previous.Providers.FirstOrDefault(item => item.Provider == account.Provider)?.LastSuccess;
        CalDavCalendarClient? transport = null;
        CalendarEvent[] wideOriginals = [];
        CalendarEvent[] visible = old;
        WriteAuthority? partial = null;
        string failure;
        try
        {
            var collection = await CalDavDiscovery.ResolveAsync(client, account, deadline.Token).ConfigureAwait(false);
            transport = new CalDavCalendarClient(client, collection);
            var calendar = await transport.ReadCalendarAsync(start, end, deadline.Token).ConfigureAwait(false);
            var (originals, complete) = ReadOriginals(account.Provider, calendar, start, end, ct);
            if (complete && calendar.Complete) return new(account, originals, new(account.Provider, now), new(transport, calendar, originals, false));

            wideOriginals = originals;
            visible = originals.Concat(old).Where(item => item.Start < end && item.End >= start).DistinctBy(GetSourceId).ToArray();
            if (complete && calendar.OnlyMissingResources)
                partial = AvailableOriginals(transport, calendar, originals, narrow: false);
            failure = DescribePartialRead(account.Provider, calendar, deadline.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            failure = "读取日历超时，下次会继续同步。";
        }
        catch (Exception error) when (IsCalendarError(error))
        {
            failure = ErrorMessage(error);
        }

        if (!allowNarrowRead || transport is null) return new(account, visible, new(account.Provider, lastSuccess, failure), partial);
        var widePartial = partial;
        partial = null;

        // A wide-range problem cannot be used as evidence of absence. A fully verified narrow report can drive writes in its own window.
        using var narrowDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        narrowDeadline.CancelAfter(TimeSpan.FromSeconds(25));
        var narrowStart = BusyStart(now);
        var narrowEnd = BusyEnd(now);
        try
        {
            var narrow = await transport.ReadCalendarAsync(narrowStart, narrowEnd, narrowDeadline.Token).ConfigureAwait(false);
            var (confirmed, complete) = ReadOriginals(account.Provider, narrow, narrowStart, narrowEnd, ct);
            if (narrow.Complete && complete)
            {
                // A narrow series master defines the series. An exception by itself only defines its own occurrence.
                var narrowIdentities = narrow.Documents.SelectMany(document => document.Calendar.DeclaredIdentities()).ToHashSet();
                bool Covered(CalendarEvent item) => narrowIdentities.Contains((item.Id, null)) || narrowIdentities.Contains((item.Id, item.RecurrenceId));
                var omitted = wideOriginals.Where(item => StartsInBusyWindow(item.Start, now) && !Covered(item)).ToArray();
                if (omitted.Length > 0)
                {
                    visible = confirmed.Concat(visible.Where(item => !StartsInBusyWindow(item.Start, now) || !Covered(item)))
                        .DistinctBy(GetSourceId).ToArray();
                    // A standalone VEVENT was directly verified. A broad recurring instance may still lack an exception.
                    var positiveOnly = confirmed.Concat(omitted.Where(item => item.RecurrenceId is null)).ToArray();
                    return new(account, visible,
                        new(account.Provider, lastSuccess, "企业微信返回的两个日程范围不一致，已保留可读日程。",
                            "本轮暂停写入企业微信，以及按缺席清理企业微信会议的占位。"),
                        new(transport, narrow, positiveOnly, Narrow: true, ConfirmsAbsence: false));
                }

                visible = confirmed.Concat(visible.Where(item => !StartsInBusyWindow(item.Start, now))).DistinctBy(GetSourceId).ToArray();
                return new(account, visible, new(account.Provider, lastSuccess, failure, WriteWindowReadAt: now),
                    new(transport, narrow, confirmed, true));
            }
            if (complete && narrow.OnlyMissingResources)
            {
                var rechecked = await ReadOmittedStandaloneEventsAsync(widePartial, narrow, account.Provider, narrowStart, narrowEnd,
                    narrowDeadline.Token).ConfigureAwait(false);
                var current = confirmed.Concat(rechecked).DistinctBy(GetSourceId).ToArray();
                visible = current.Concat(visible).DistinctBy(GetSourceId).ToArray();
                partial = AvailableOriginals(transport, narrow, current, narrow: true);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception error) when (IsCalendarError(error)) { }
        return new(account, visible, new(account.Provider, lastSuccess, failure), partial);
    }

    // An unread resource could contain a recurring exception. Only standalone events are safe to copy from a partial read.
    private static WriteAuthority AvailableOriginals(CalDavCalendarClient transport, CalDavCalendar calendar,
        CalendarEvent[] originals, bool narrow) => new(transport, calendar,
            originals.Where(item => item.RecurrenceId is null).ToArray(), narrow, ConfirmsAbsence: false);

    private static async Task<CalendarEvent[]> ReadOmittedStandaloneEventsAsync(WriteAuthority? wide, CalDavCalendar narrow,
        CalendarProvider provider, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        if (wide is null) return [];
        // A newer declaration, including a cancellation, takes precedence over the earlier report.
        var reported = narrow.Documents.SelectMany(doc => doc.Calendar.Events.Select(item => item.Uid)).ToHashSet(StringComparer.Ordinal);
        var omitted = wide.Events.Where(item => item.Start >= start && item.Start < end && !reported.Contains(item.Id))
            .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var addresses = wide.Calendar.Documents.Where(doc => doc.Calendar.Events.Any(item => omitted.Contains(item.Uid)))
            .Select(doc => doc.Resource.Uri).Distinct().ToArray();
        var reads = new CalendarEvent[addresses.Length][];
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, addresses.Length),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (index, token) =>
                {
                    try
                    {
                        var resource = await wide.Transport.GetAsync(addresses[index], token).ConfigureAwait(false);
                        if (resource is null) return;
                        var (events, complete) = IcsCalendar.Expand(provider, [IcsCalendar.Parse(resource.Data!)], start, end, token);
                        if (complete)
                            reads[index] = events.Where(item => item.RecurrenceId is null && omitted.Contains(item.Id) &&
                                item.Start >= start && item.Start < end).ToArray();
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                    catch (Exception error) when (IsCalendarError(error)) { }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        return reads.OfType<CalendarEvent[]>().SelectMany(items => items).ToArray();
    }

    private static (CalendarEvent[] Originals, bool Complete) ReadOriginals(CalendarProvider provider, CalDavCalendar calendar,
        DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (events, complete) = IcsCalendar.Expand(provider, calendar.Documents.Select(x => x.Calendar), start, end, ct);
        return (events.Where(item => !IsManagedUid(item.Id) && !IsLegacyUid(item.Id)).ToArray(), complete);
    }

    private static string DescribePartialRead(CalendarProvider provider, CalDavCalendar calendar, bool timedOut)
    {
        if (calendar.OnlyMissingResources ||
            provider == CalendarProvider.WeCom && calendar.UnreadResourceCount > 0 && calendar.Documents.Length > 0)
            return $"{Name(provider)}有 {calendar.UnreadResourceCount} 个日程资源暂时无法读取。";
        if (timedOut) return "读取日历超时，下次会继续同步。";
        return calendar.Complete ? "部分重复日程规则或时区未能解析，已保留上次的日程。"
            : "有些日程暂时无法读取，已保留上次的日程。";
    }

    private static async Task<string?> SyncTargetAsync(ReadResult target, ReadResult[] sources,
        Dictionary<(CalendarProvider Source, string Id, CalendarProvider Target), CalendarBusyCopy> copies,
        bool includeOriginalTitle, DateTimeOffset now, CancellationToken ct)
    {
        var targetId = target.Account.Provider;
        var authority = target.Authority!;
        var transport = authority.Transport;
        var partialTarget = !authority.ConfirmsAbsence;
        var rawCopies = ReadBusyCopies(authority.Calendar);
        var targetOriginals = partialTarget ? target.Events : authority.Events;
        var ready = sources.Where(source => source.Authority is not null && source.Account.Provider != targetId).ToArray();
        var narrowSourceIds = ready.Where(source => source.Authority!.Narrow).Select(source => source.Account.Provider).ToHashSet();
        var conflictingSources = ready.Where(source => !source.Authority!.ConfirmsAbsence).Select(source => source.Account.Provider).ToHashSet();
        var retainedCopies = copies.Values.Where(copy => copy.Target == targetId && conflictingSources.Contains(copy.Source) &&
                (partialTarget || rawCopies[copy.Uid].Any(entry => entry.Calendar.SingleEvent(targetId, copy.Uid) is { } observed &&
                    observed.IsBusy && observed.Start == copy.Start && observed.End == copy.End && observed.AllDay == copy.AllDay)))
            .ToLookup(copy => (copy.SourceId, copy.Start, copy.End, copy.AllDay));
        var occupiedByUnavailableSource = sources.SelectMany(UnconfirmedOriginals)
            .Where(item => copies.TryGetValue((item.Provider, GetSourceId(item), targetId), out var copy) &&
                copy.Start == item.Start && copy.End == item.End && (partialTarget || rawCopies.Contains(copy.Uid)))
            .Select(InvitationKey).ToHashSet();
        var wanted = ready.SelectMany(source => source.Authority!.Events)
            .Where(item => IsInBusyWindow(item, now) &&
                (!(authority.Narrow || narrowSourceIds.Contains(item.Provider)) || StartsInBusyWindow(item.Start, now)))
            .GroupBy(InvitationKey)
            .Where(group => !occupiedByUnavailableSource.Contains(group.Key) && !group.Any(item =>
                targetOriginals.Any(existing => IsSameOriginal(existing, item)) || HasLegacyCopy(rawCopies, targetId, item)))
            .Select(group => group.OrderByDescending(item => rawCopies.Contains(ManagedUid(item.Provider, GetSourceId(item), targetId)))
                .ThenByDescending(item => copies.ContainsKey((item.Provider, GetSourceId(item), targetId)))
                .ThenBy(item => item.Provider).ToArray())
            .Where(group =>
            {
                var item = group[0];
                return !retainedCopies[(GetSourceId(item), item.Start, item.End, item.AllDay)].Any(copy => copy.Source != item.Provider);
            })
            .ToDictionary(group => (group[0].Provider, GetSourceId(group[0]), targetId));

        string? error = null;
        foreach (var (key, invitations) in wanted)
        {
            ct.ThrowIfCancellationRequested();
            var item = invitations[0];
            try
            {
                var previous = copies.GetValueOrDefault(key);
                var uid = ManagedUid(key.Provider, key.Item2, key.targetId);
                var observed = rawCopies[uid].FirstOrDefault().Resource;
                var title = includeOriginalTitle ? item.Title : $"忙碌 · {Name(item.Provider)}";
                var resource = observed;
                if (resource is null || !Matches(resource, targetId, uid, item, title))
                {
                    var uri = observed?.Uri;
                    if (uri is null && previous is not null && IsManagedUid(previous.Uid)) uri = transport.Resolve(previous.ResourceUrl);
                    var existing = await ReadCopyAsync(transport, targetId, uri, uid, null, ct).ConfigureAwait(false);
                    if (partialTarget)
                    {
                        var check = await CheckPartialTargetAsync(transport, targetId, invitations, uid, existing, ct).ConfigureAwait(false);
                        error ??= check.Error;
                        if (!check.CanWrite) continue;
                        existing = check.Existing;
                    }
                    resource = await PutIfNeededAsync(transport, targetId, existing, uid, item, title, now,
                        authority.Narrow || narrowSourceIds.Contains(item.Provider), ct).ConfigureAwait(false);
                }
                copies[key] = new(item.Provider, key.Item2, targetId, uid, resource.Uri.AbsoluteUri, item.Start, item.End, item.AllDay, title);
            }
            catch (Exception e) when (IsCalendarError(e)) { error ??= ErrorMessage(e); }
        }

        if (partialTarget) return error;
        var validSourceIds = ready.Where(result => result.Authority!.ConfirmsAbsence).Select(result => result.Account.Provider).ToHashSet();
        var obsolete = copies.Where(entry => entry.Key.Target == targetId && validSourceIds.Contains(entry.Key.Source) &&
            !wanted.ContainsKey(entry.Key) && StartsInBusyWindow(entry.Value.Start, now)).ToArray();
        foreach (var (key, copy) in obsolete)
        {
            ct.ThrowIfCancellationRequested();
            // Legacy copies and objects outside the configured collection are left with their original owner.
            if (copy.Uid != ManagedUid(copy.Source, copy.SourceId, targetId)) continue;
            try
            {
                var url = rawCopies[copy.Uid].FirstOrDefault().Resource?.Uri ?? transport.Resolve(copy.ResourceUrl);
                var resource = await ReadCopyAsync(transport, targetId, url, copy.Uid, null, ct).ConfigureAwait(false);
                if (resource is null && rawCopies.Contains(copy.Uid)) continue;
                if (resource is not null)
                {
                    if (!Owned(resource, copy.Uid)) throw new CalDavException("已保留归属不明确的占位。");
                    if (IcsCalendar.Parse(resource.Data!).SingleEvent(targetId, copy.Uid) is not { } actual || !StartsInBusyWindow(actual.Start, now))
                        continue;
                    await transport.DeleteAsync(resource, ct).ConfigureAwait(false);
                }
                copies.Remove(key);
            }
            catch (Exception e) when (IsCalendarError(e)) { error ??= ErrorMessage(e); }
        }
        return error;
    }

    private static ILookup<string, (string Uid, CalDavResource Resource, IcsCalendar Calendar)> ReadBusyCopies(CalDavCalendar calendar) =>
        calendar.Documents.SelectMany(document => document.Calendar.Events.Where(item => IsManagedUid(item.Uid) || IsLegacyUid(item.Uid))
            .Select(item => (item.Uid, document.Resource, document.Calendar))).ToLookup(item => item.Uid, StringComparer.Ordinal);

    private static async Task<(bool CanWrite, CalDavResource? Existing, string? Error)> CheckPartialTargetAsync(
        CalDavCalendarClient transport, CalendarProvider target, CalendarEvent[] invitations, string uid,
        CalDavResource? existing, CancellationToken ct)
    {
        var item = invitations[0];
        // Direct readback can verify an existing managed copy even if a broken listing omits it.
        if (existing is not null && IcsCalendar.Parse(existing.Data!).SingleEvent(target, uid) is { } prior && SameSlot(prior, item))
            return (true, existing, null);

        const string unconfirmed = "部分占位时段暂时无法核实，下次同步会再检查。";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            // A new or moved copy needs its own complete target interval to exclude native and legacy duplicates.
            var calendar = await transport.ReadCalendarAsync(item.Start, item.End, deadline.Token).ConfigureAwait(false);
            if (!calendar.Complete) return (false, null, unconfirmed);
            var (originals, complete) = ReadOriginals(target, calendar, item.Start, item.End, deadline.Token);
            if (!complete) return (false, null, unconfirmed);
            var copies = ReadBusyCopies(calendar);
            if (invitations.Any(candidate => originals.Any(original => IsSameOriginal(original, candidate)) || HasLegacyCopy(copies, target, candidate)) ||
                invitations.Skip(1).Any(candidate => copies.Contains(ManagedUid(candidate.Provider, GetSourceId(candidate), target))))
                return (false, null, null);
            if (existing is null && copies[uid].FirstOrDefault().Resource is { } reported)
            {
                existing = await transport.GetAsync(reported.Uri, deadline.Token).ConfigureAwait(false);
                if (existing is null) return (false, null, unconfirmed);
            }
            return (true, existing, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (false, null, unconfirmed); }
    }

    private static async Task<CalDavResource> PutIfNeededAsync(CalDavCalendarClient transport, CalendarProvider target,
        CalDavResource? existing, string uid, CalendarEvent expected, string title, DateTimeOffset now, bool narrow, CancellationToken ct)
    {
        if (existing is not null)
        {
            if (!Owned(existing, uid)) throw new CalDavException("日历资源与现有会议冲突，未改动已有会议。");
            if (Matches(existing, target, uid, expected, title)) return existing;
            if (narrow && (IcsCalendar.Parse(existing.Data!).SingleEvent(target, uid) is not { } actual || !StartsInBusyWindow(actual.Start, now)))
                throw new CalDavException("已保留占位同步范围外的现有日程。");
        }

        var destination = existing?.Uri ?? transport.DefaultCopyUri(uid);
        var (location, created) = await transport.PutAsync(destination,
            IcsCalendar.SerializeBusy(expected, target, uid, title, now), existing, ct).ConfigureAwait(false);
        var verified = await ReadAfterPutAsync(transport, target, location ?? destination, destination, uid, expected, title, ct)
            .ConfigureAwait(false);
        if (verified is not null && Matches(verified, target, uid, expected, title)) return verified;
        if (created && verified is not null && Owned(verified, uid))
            await transport.DeleteAsync(verified, ct).ConfigureAwait(false);
        throw new CalDavException("未能确认占位的标题和时间，请检查目标日历。");
    }

    private static async Task<CalDavResource?> ReadAfterPutAsync(CalDavCalendarClient transport, CalendarProvider target,
        Uri location, Uri destination, string uid, CalendarEvent expected, string title, CancellationToken ct)
    {
        var found = await ReadCopyAsync(transport, target, location, uid, destination, ct).ConfigureAwait(false);
        if (target != CalendarProvider.DingTalk || found is not null && Matches(found, target, uid, expected, title)) return found;

        // DingTalk can accept a PUT before the new resource or new version is visible. Never issue another PUT here.
        foreach (var wait in new[] { 500, 1250, 2500 })
        {
            await Task.Delay(wait, ct).ConfigureAwait(false);
            var retry = await ReadCopyAsync(transport, target, location, uid, destination, ct).ConfigureAwait(false);
            if (retry is null) continue;
            if (Matches(retry, target, uid, expected, title)) return retry;
            found = retry;
        }

        // Prefer the actual server-reported href if the URL chosen at write time has been canonicalized.
        var report = await transport.ReadCalendarAsync(expected.Start, expected.End, ct).ConfigureAwait(false);
        foreach (var (resource, calendar) in report.Documents.Where(document => document.Calendar.Events.Any(item => item.Uid == uid)))
        {
            var canonical = await transport.GetAsync(resource.Uri, ct).ConfigureAwait(false);
            if (canonical is not null && Matches(canonical, target, uid, expected, title)) return canonical;
        }
        return found;
    }

    private static async Task<CalDavResource?> ReadCopyAsync(CalDavCalendarClient transport, CalendarProvider target,
        Uri? known, string uid, Uri? fallback, CancellationToken ct)
    {
        IEnumerable<Uri?> addresses = [known, fallback, transport.DefaultCopyUri(uid),
            target == CalendarProvider.DingTalk ? transport.CanonicalCopyUri(uid) : null];
        foreach (var address in addresses.OfType<Uri>().Distinct())
        {
            var resource = await transport.GetAsync(address, ct).ConfigureAwait(false);
            if (resource is not null) return resource;
        }
        return null;
    }

    private static bool Owned(CalDavResource resource, string uid) => IsManagedUid(uid) &&
        IcsCalendar.Parse(resource.Data!).Events is [var single] && single.Uid == uid;

    private static bool Matches(CalDavResource resource, CalendarProvider target, string uid, CalendarEvent expected, string title) =>
        IcsCalendar.Parse(resource.Data!).SingleEvent(target, uid) is { } actual && actual.Title == title && actual.IsBusy && SameSlot(actual, expected);

    public static bool IsInBusyWindow(CalendarEvent item, DateTimeOffset now) => item.IsBusy && item.End > item.Start &&
        (item.Start >= BusyStart(now) || item.End > now) && item.Start < BusyEnd(now);

    private static DateTimeOffset BusyStart(DateTimeOffset now) => now.AddHours(-2);
    private static DateTimeOffset BusyEnd(DateTimeOffset now) => now.AddDays(14);
    private static bool StartsInBusyWindow(DateTimeOffset start, DateTimeOffset now) => start >= BusyStart(now) && start < BusyEnd(now);

    public static bool IsSameOriginal(CalendarEvent existing, CalendarEvent source) => existing.IsBusy &&
        SameSlot(existing, source) &&
        (existing.Id == source.Id || EquivalentTitle(existing.Title, source.Title));

    private static bool SameSlot(CalendarEvent left, CalendarEvent right) =>
        left.Start == right.Start && left.End == right.End && left.AllDay == right.AllDay;

    private static bool HasLegacyCopy(ILookup<string, (string Uid, CalDavResource Resource, IcsCalendar Calendar)> raw,
        CalendarProvider target, CalendarEvent item) => raw.Where(group => IsLegacyUid(group.Key)).SelectMany(group => group)
        .Any(entry => entry.Calendar.SingleEvent(target, entry.Uid) is { } candidate && candidate.IsBusy &&
            candidate.Start == item.Start && candidate.End == item.End && candidate.AllDay == item.AllDay &&
            EquivalentTitle(candidate.Title, $"[{Name(item.Provider)}] {item.Title}"));

    private static bool EquivalentTitle(string left, string right) => string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static (string Id, DateTimeOffset Start, DateTimeOffset End, bool AllDay) InvitationKey(CalendarEvent item) =>
        (item.Id, item.Start, item.End, item.AllDay);

    private static (CalendarProvider Source, string Id, CalendarProvider Target) CopyKey(CalendarBusyCopy copy) => (copy.Source, copy.SourceId, copy.Target);

    private static string ManagedUid(CalendarProvider source, string id, CalendarProvider target) => "unmute-busy-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{source}:{target}:{id}"))).ToLowerInvariant() + "@unmute.calendar";

    private static bool IsManagedUid(string uid) => uid.StartsWith("unmute-busy-", StringComparison.OrdinalIgnoreCase) &&
        uid.EndsWith("@unmute.calendar", StringComparison.OrdinalIgnoreCase);

    private static bool IsLegacyUid(string uid) => uid.EndsWith("@calendar-hub.local", StringComparison.OrdinalIgnoreCase);

    private static string Name(CalendarProvider source) => source switch
    { CalendarProvider.Feishu => "飞书", CalendarProvider.DingTalk => "钉钉", CalendarProvider.WeCom => "企业微信", _ => "日历" };

    private static bool IsCalendarError(Exception error) => error is CalDavException or HttpRequestException or IOException or InvalidDataException or XmlException
        or FormatException or ArgumentException or OverflowException;

    private static string ErrorMessage(Exception error) => error is CalDavException or InvalidDataException ? error.Message : error is HttpRequestException or IOException
        ? "日历连接失败，请检查网络或授权。" : "日历服务器返回了无法识别的数据。";

    private static IEnumerable<CalendarEvent> UnconfirmedOriginals(ReadResult source) => source.Authority switch
    {
        null => source.Events,
        { ConfirmsAbsence: false } authority => source.Events.ExceptBy(authority.Events.Select(GetSourceId), GetSourceId),
        _ => []
    };

    private sealed record WriteAuthority(CalDavCalendarClient Transport, CalDavCalendar Calendar, CalendarEvent[] Events, bool Narrow,
        bool ConfirmsAbsence = true)
    {
        internal bool CanCheckTarget => ConfirmsAbsence || Calendar.OnlyMissingResources;
    }
    private sealed record ReadResult(CalendarAccount Account, CalendarEvent[] Events, CalendarProviderState State, WriteAuthority? Authority = null);
}
