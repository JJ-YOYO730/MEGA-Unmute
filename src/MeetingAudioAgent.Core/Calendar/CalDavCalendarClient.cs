using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace MeetingAudioAgent.Core.Calendar;

internal sealed class CalDavCalendarClient(HttpClient client, CalendarAccount account)
{
    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace CalDav = "urn:ietf:params:xml:ns:caldav";
    private static readonly HttpMethod Report = new("REPORT");
    private const int MaxResponseBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan WeComResourceTimeout = TimeSpan.FromSeconds(10);
    private readonly Uri collection = Collection(account.CalendarUrl);
    private readonly bool canIsolateMissingResources = account.Provider is CalendarProvider.DingTalk or CalendarProvider.WeCom;
    // The transport lives for one account sync. A fresh REPORT must confirm the same strong validator before reuse.
    private readonly ConcurrentDictionary<string, VerifiedResource> verifiedWeComResources = new(StringComparer.Ordinal);

    internal async Task<CalDavCalendar> ReadCalendarAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        // Retry a failed listing or a provider that needs a fresh listing. WeCom retries
        // only failed resource GETs inside each listing because it rarely supplies validators.
        CalDavCalendar? first;
        try { first = await ReadCalendarOnceAsync(start, end, ct).ConfigureAwait(false); }
        catch (CalDavException e) when (e.MissingResource) { first = null; }
        if (ct.IsCancellationRequested && first is not null) return first with { OnlyMissingResources = false };
        if (first is { Retry: false }) return first;
        try
        {
            var retry = await ReadCalendarOnceAsync(start, end, ct).ConfigureAwait(false);
            // A retry can show that an earlier resource has disappeared. Earlier documents can only be reused for display.
            if (retry.Complete || retry.OnlyMissingResources || first is null) return retry;
            return retry with { Documents = retry.Documents.Concat(first.Documents).DistinctBy(x => ResourceKey(x.Resource.Uri)).ToArray() };
        }
        catch (OperationCanceledException) when (first is not null && ct.IsCancellationRequested) { return first with { OnlyMissingResources = false }; }
        catch (CalDavException) when (first is not null) { return first with { OnlyMissingResources = false }; }
    }

    private async Task<CalDavCalendar> ReadCalendarOnceAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var filter = new XElement(CalDav + "filter", new XElement(CalDav + "comp-filter", new XAttribute("name", "VCALENDAR"),
            new XElement(CalDav + "comp-filter", new XAttribute("name", "VEVENT"),
                new XElement(CalDav + "time-range", new XAttribute("start", UtcDate(start)), new XAttribute("end", UtcDate(end))))));
        var properties = new XElement(Dav + "prop", new XElement(Dav + "getetag"));
        // 钉钉 returns embedded data. 飞书 works with multiget and 企业微信 with individual GET.
        if (account.Provider == CalendarProvider.DingTalk) properties.Add(new XElement(CalDav + "calendar-data"));
        var (listings, missingRows) = await QueryAsync(new XElement(CalDav + "calendar-query", properties, filter), ct).ConfigureAwait(false);
        var resources = new List<CalDavResource>();
        var incompleteReport = false;
        if (account.Provider == CalendarProvider.Feishu)
        {
            foreach (var batch in listings.Chunk(20))
            {
                var (entries, _) = await QueryAsync(new XElement(CalDav + "calendar-multiget",
                    new XElement(Dav + "prop", new XElement(Dav + "getetag"), new XElement(CalDav + "calendar-data")),
                    batch.Select(item => new XElement(Dav + "href", item.OriginalHref))), ct).ConfigureAwait(false);
                var expected = batch.Select(x => ResourceKey(x.Uri)).ToHashSet(StringComparer.Ordinal);
                if (!expected.SetEquals(entries.Select(x => ResourceKey(x.Uri))))
                    incompleteReport = true;
                resources.AddRange(entries.Where(x => expected.Contains(ResourceKey(x.Uri))));
            }
        }
        else resources.AddRange(listings);

        // WeCom requires one GET per href. Bound concurrency to prevent a serial timeout on larger collections.
        var decoded = new (CalDavResource? Resource, IcsCalendar? Calendar, bool Missing)[resources.Count];
        try
        {
            if (account.Provider == CalendarProvider.WeCom)
            {
                var indexes = Enumerable.Range(0, resources.Count);
                var parallel = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };
                await Parallel.ForEachAsync(indexes, parallel, FetchAsync).ConfigureAwait(false);
                await Parallel.ForEachAsync(indexes.Where(index => decoded[index].Calendar is null), parallel, FetchAsync).ConfigureAwait(false);
            }
            else
                for (var index = 0; index < resources.Count; index++) await FetchAsync(index, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        var documents = decoded.Where(x => x.Resource is not null && x.Calendar is not null)
            .Select(x => (x.Resource!, x.Calendar!)).ToArray();
        var resourceCount = listings.Length + missingRows;
        var unreadCount = Math.Max(0, resourceCount - documents.Length);
        var missingCount = missingRows + decoded.Count(x => x.Missing);
        var completeReport = !incompleteReport && !ct.IsCancellationRequested;
        var complete = completeReport && missingRows == 0 && documents.Length == resources.Count;
        var retry = account.Provider != CalendarProvider.WeCom && (incompleteReport || missingCount > 0);
        var onlyMissingResources = canIsolateMissingResources && completeReport && missingCount > 0 && missingCount == unreadCount;
        return new(documents, complete, retry, resourceCount, unreadCount, onlyMissingResources);

        async ValueTask FetchAsync(int index, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var item = resources[index];
            var cacheKey = item.Uri.AbsoluteUri;
            var reportTag = account.Provider == CalendarProvider.WeCom && item.Data is null ? StrongTagOrNull(item.ETag) : null;
            if (reportTag is not null && verifiedWeComResources.TryGetValue(cacheKey, out var cached) && cached.Tag == reportTag)
            {
                decoded[index] = (cached.Resource, cached.Calendar, false);
                return;
            }
            decoded[index] = default;
            if (account.Provider == CalendarProvider.WeCom) verifiedWeComResources.TryRemove(cacheKey, out _);
            try
            {
                var resource = item.Data is null ? await GetListedResourceAsync(item.Uri, token).ConfigureAwait(false) : item;
                if (resource is null) { decoded[index] = (null, null, true); return; }
                var calendar = IcsCalendar.Parse(resource.Data!);
                decoded[index] = (resource, calendar, false);
                if (reportTag is not null && StrongTagOrNull(resource.ETag) == reportTag)
                    verifiedWeComResources[cacheKey] = new(reportTag, resource, calendar);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (Exception error) when (error is CalDavException or HttpRequestException or IOException) { }
        }
    }

    private async Task<CalDavResource?> GetListedResourceAsync(Uri uri, CancellationToken ct)
    {
        if (account.Provider != CalendarProvider.WeCom) return await GetAsync(uri, ct).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(WeComResourceTimeout);
        return await GetAsync(uri, deadline.Token).ConfigureAwait(false);
    }

    private async Task<(CalDavResource[] Resources, int MissingCount)> QueryAsync(XElement request, CancellationToken ct)
    {
        // Use explicit namespaces on the wire. Some servers echo property prefixes from the request in the multistatus response.
        request.Add(new XAttribute(XNamespace.Xmlns + "D", Dav.NamespaceName), new XAttribute(XNamespace.Xmlns + "C", CalDav.NamespaceName));
        var body = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" + request.ToString(SaveOptions.DisableFormatting);
        using var response = await SendAsync(Report, collection, ct, body, "application/xml",
            ("Depth", "1")).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.MultiStatus) throw OnStatus(response.StatusCode, "读取日历");
        var raw = await ReadDataAsync(response.Content, ct).ConfigureAwait(false);
        using var reader = XmlReader.Create(new StringReader(raw), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxResponseBytes
        });
        var root = XDocument.Load(reader).Root;
        if (root?.Name != Dav + "multistatus") throw new CalDavException("日历服务器返回了无法识别的列表。");
        var result = new Dictionary<string, CalDavResource>(StringComparer.Ordinal);
        var missing = new HashSet<string>(StringComparer.Ordinal);
        var collectionKey = ResourceKey(collection);
        foreach (var entry in root.Elements(Dav + "response"))
        {
            var href = (string?)entry.Element(Dav + "href");
            if (string.IsNullOrWhiteSpace(href)) throw new CalDavException("日历资源缺少地址。");
            var uri = Resolve(href);
            var key = ResourceKey(uri);
            var isCollection = uri == collection || key == collectionKey;
            var status = Status((string?)entry.Element(Dav + "status"));
            if (canIsolateMissingResources && !isCollection && status is (HttpStatusCode.NotFound or HttpStatusCode.Gone))
            {
                missing.Add(key);
                continue;
            }
            if (status is not null && status != HttpStatusCode.OK) throw OnStatus(status.Value, "读取日程");
            if (isCollection) continue;
            var props = entry.Elements(Dav + "propstat")
                .Where(p => Status((string?)p.Element(Dav + "status")) == HttpStatusCode.OK)
                .Select(p => p.Element(Dav + "prop")).OfType<XElement>().ToArray();
            if (props.Length == 0 && status is null)
                throw new CalDavException("日历资源列表不完整。", missingResource: true);
            var data = props.Select(prop => (string?)prop.Element(CalDav + "calendar-data"))
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            var etag = props.Select(prop => (string?)prop.Element(Dav + "getetag")).FirstOrDefault(value => value is not null);
            result.TryAdd(key, new(uri, href, data, etag));
        }
        return (result.Values.ToArray(), missing.Count(key => !result.ContainsKey(key)));
    }

    internal async Task<CalDavResource?> GetAsync(Uri uri, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, uri, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
        if (response.StatusCode != HttpStatusCode.OK) throw OnStatus(response.StatusCode, "读取日程");
        return new(uri, uri.AbsolutePath, await ReadDataAsync(response.Content, ct).ConfigureAwait(false), response.Headers.ETag?.ToString());
    }

    internal async Task<(Uri? Location, bool Created)> PutAsync(Uri uri, string content, CalDavResource? existing, CancellationToken ct)
    {
        var condition = existing is null ? ("If-None-Match", "*") : ("If-Match", StrongTag(existing));
        using var response = await SendAsync(HttpMethod.Put, uri, ct, content, "text/calendar", condition).ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent or HttpStatusCode.PreconditionFailed))
            throw OnStatus(response.StatusCode, "写入忙碌占位");
        return (response.Headers.Location is { } location ? Resolve(location.OriginalString) : null, response.StatusCode == HttpStatusCode.Created);
    }

    internal async Task DeleteAsync(CalDavResource existing, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Delete, existing.Uri, ct, headers: [("If-Match", StrongTag(existing))]).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode && response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Gone))
            throw OnStatus(response.StatusCode, "移除忙碌占位");
    }

    internal Uri Resolve(string href)
    {
        if (!Uri.TryCreate(collection, href, out var uri) || uri.Scheme != collection.Scheme || uri.IdnHost != collection.IdnHost ||
            uri.Port != collection.Port || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0)
            throw new CalDavException("日历服务器返回了其他站点的地址。");

        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        var basePath = Uri.UnescapeDataString(collection.AbsolutePath);
        if (!path.StartsWith(basePath, StringComparison.Ordinal) || path.Contains('\\') ||
            path.Split('/').Any(segment => segment is "." or ".."))
            throw new CalDavException("日历服务器返回了其他日历的地址。");
        return uri;
    }

    internal Uri DefaultCopyUri(string uid) => Resolve(Uri.EscapeDataString(uid) + ".ics");
    internal Uri CanonicalCopyUri(string uid) => Resolve(Uri.EscapeDataString(uid));

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri uri, CancellationToken ct, string? body = null,
        string? contentType = null, params (string Name, string Value)[] headers)
    {
        Resolve(uri.AbsoluteUri);
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{account.UserName}:{account.Password}")));
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, contentType!);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    private static string StrongTag(CalDavResource resource) => StrongTagOrNull(resource.ETag) ??
        throw new CalDavException("日历服务器未返回可校验的版本，已保留现有占位。");

    private static string? StrongTagOrNull(string? value) => EntityTagHeaderValue.TryParse(value, out var etag) &&
        !etag.IsWeak && etag.Tag != "*" ? etag.Tag : null;

    private static async Task<string> ReadDataAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > MaxResponseBytes) throw new CalDavException("日历服务器返回的数据过大。");
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + read > MaxResponseBytes) throw new CalDavException("日历服务器返回的数据过大。");
            bytes.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length).TrimStart('\uFEFF');
    }

    private static Uri Collection(string raw)
    {
        if (!Uri.TryCreate(raw?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new CalDavException("请输入有效的 HTTPS 日历地址。");
        return uri.AbsolutePath.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + "/");
    }

    private static HttpStatusCode? Status(string? value) => int.TryParse(value?.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1),
        NumberStyles.None, CultureInfo.InvariantCulture, out var code) ? (HttpStatusCode)code : null;

    private static string ResourceKey(Uri uri) => Uri.UnescapeDataString(uri.AbsolutePath);
    private static string UtcDate(DateTimeOffset value) => value.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    private static CalDavException OnStatus(HttpStatusCode status, string operation) => status switch
    {
        HttpStatusCode.Unauthorized => new($"{operation}失败，请检查账号和授权密码（401）。"),
        HttpStatusCode.Forbidden => new($"{operation}失败，请检查日历授权范围（403）。"),
        HttpStatusCode.NotFound or HttpStatusCode.Gone => new($"{operation}失败，请检查日历地址（{(int)status}）。", missingResource: true),
        _ => new($"{operation}失败（{(int)status}）。")
    };

    private sealed record VerifiedResource(string Tag, CalDavResource Resource, IcsCalendar Calendar);
}

internal sealed record CalDavResource(Uri Uri, string OriginalHref, string? Data, string? ETag);
internal sealed record CalDavCalendar((CalDavResource Resource, IcsCalendar Calendar)[] Documents, bool Complete, bool Retry,
    int ResourceCount, int UnreadResourceCount, bool OnlyMissingResources);
internal sealed class CalDavException(string message, bool missingResource = false) : Exception(message)
{
    internal bool MissingResource { get; } = missingResource;
}
